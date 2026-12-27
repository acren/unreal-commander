using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using LocalAutomation.Core;
using Microsoft.Extensions.Logging;

namespace LocalAutomation.Runtime;

internal enum TaskStartState
{
    Ready,
    AwaitingDependency = 1,
    WaitingForDependencies = AwaitingDependency,
    AwaitingLock,
    WaitingForExecutionLock = AwaitingLock,
    Running,
    NoStartableWork
}

internal sealed class TaskStartResult
{
    /// <summary>
    /// Carries one task that has already been started so callers can await the running task directly.
    /// </summary>
    public TaskStartResult(ExecutionTask task, Task<OperationResult> runningTask)
    {
        Task = task ?? throw new ArgumentNullException(nameof(task));
        RunningTask = runningTask ?? throw new ArgumentNullException(nameof(runningTask));
    }

    public ExecutionTask Task { get; }

    /// <summary>
    /// Gets the already-started task.
    /// </summary>
    public Task<OperationResult> RunningTask { get; }
}

internal delegate Task<OperationResult> TaskExecutionRunner(
    ExecutionTask task,
    Func<Task<OperationResult>> executeAsync);

/// <summary>
/// Immutable authored specification for one execution task. Captures identity, behavior, and graph structure as
/// authored during plan building. Runtime lifecycle state (execution progress, timing, outcome) is not included.
/// The record's <c>with</c> syntax provides type-safe selective overrides for cloning and child-plan import without
/// manually enumerating every property.
/// </summary>
internal record TaskSpec(
    ExecutionTaskId Id,
    string Title,
    Operation Operation,
    string Description,
    ExecutionTaskId? ParentId,
    IReadOnlyList<ExecutionTaskId> Dependencies,
    bool LocallyEnabled,
    string LocalDisabledReason,
    bool Enabled,
    string DisabledReason,
    IReadOnlyList<Type> DeclaredOptionTypes,
    Func<IOperationParameterContext, IReadOnlyList<ExecutionLock>>? ResolveExecutionLocks,
    Func<IOperationParameterContext, OperationParameters>? ResolveOperationParameters,
    Func<ExecutionTaskContext, Task<OperationResult>>? ExecuteAsync,
    ExecutionRetryPolicy? RetryPolicy,
    bool IsOperationRoot,
    bool IsHiddenInGraph,
    bool IsShownAsColumn);

/// <summary>
/// Represents one execution-graph node. Authored plans and live sessions share this type, but runtime sessions own their
/// own cloned task instances so all per-task runtime data — lifecycle state, subtree log metrics, graph links, and
/// task-scoped logs — stays on the task itself instead of being mirrored onto the session.
/// </summary>
public class ExecutionTask : INotifyPropertyChanged
{
    /* Authored specification bundled into one record so cloning uses `with` syntax instead of manual property
       enumeration. Builder setters update this field via `_spec = _spec with { ... }`. */
    private TaskSpec _spec;

    /* Runtime-mutable fields that are not part of the authored specification. These track live execution progress and
       task-owned subtree log metrics, and are reset independently when sessions clone tasks or reinitialize for a new
       run. Sessions coordinate updates under the graph lock, but the per-task data itself lives here on the task. */
    private ExecutionTask? _parent;
    private ExecutionTaskState _state;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _finishedAt;
    private ExecutionTaskOutcome? _outcome;
    private int _subtreeWarningCount;
    private int _subtreeErrorCount;
    private readonly object _activeExecutionSyncRoot = new();
    private Task<OperationResult>? _activeExecutionTask;
    // Stores the task-body phase that execution-lock compatibility uses as its authoritative lifecycle source.
    private int _bodyStatus;
    private readonly Dictionary<Type, object> _dataByType = new();
    /* Operation parameters are resolved lazily once per operation root so every task in that operation subtree observes
       one coherent target, option, and output-path bag during the live run. */
    private readonly object _operationParametersSyncRoot = new();
    private OperationParameters? _resolvedOperationParameters;
    private bool _operationParametersResolved;
    /* Guards the atomic "subscribe then inspect current state" path used by task-local state waiters so they can rely
       directly on the task's actual transition event without a second waiter registry. */
    private readonly object _stateChangeSyncRoot = new();

    /// <summary>
    /// Creates one execution task from an authored specification record. Sessions later clone these tasks into live
    /// nodes and initialize their mutable runtime state independently.
    /// </summary>
    internal ExecutionTask(TaskSpec spec)
    {
        if (string.IsNullOrWhiteSpace(spec.Title))
        {
            throw new ArgumentException("Execution task title is required.", nameof(spec));
        }

        _ = spec.Operation ?? throw new ArgumentNullException(nameof(spec));
        _spec = spec;
        _children = new List<ExecutionTask>();
        _observedDependencies = new List<ExecutionTask>();
        LogStream = new BufferedLogStream();

        /* Runtime lifecycle and semantic outcome are tracked separately. Disabled tasks start in a completed lifecycle
           state because no scheduler work remains for them, while their semantic outcome still reports Disabled. */
        _state = spec.Enabled ? ExecutionTaskState.Planned : ExecutionTaskState.Completed;
        _outcome = spec.Enabled ? null : ExecutionTaskOutcome.Disabled;
        SetBodyStatus(GetInitialBodyStatus(), notifyLockWaiters: false);
        ResetSubtreeMetrics();
    }

    private readonly List<ExecutionTask> _children;
    /* Runtime dependency observation stays on the task itself so dependency-driven readiness updates can flow directly to
       the affected task instead of requiring a session-wide sweep to rediscover which pending nodes changed. */
    private readonly List<ExecutionTask> _observedDependencies;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Raised only when this task's lifecycle state or semantic outcome actually changes.
    /// </summary>
    public event Action<ExecutionTask, ExecutionTaskState, ExecutionTaskOutcome?>? StateChanged;

    /// <summary>
    /// Exposes the authored specification so builders and clone operations can read and override individual properties
    /// via <c>with</c> syntax without manually enumerating every field.
    /// </summary>
    internal TaskSpec Spec => _spec;

    public ExecutionTaskId Id => _spec.Id;

    public string Title => _spec.Title;

    public Operation Operation => _spec.Operation;

    public string Description => _spec.Description;

    public ExecutionTaskId? ParentId
    {
        get => _parent?.Id ?? _spec.ParentId;
        internal set
        {
            if (Equals(_spec.ParentId, value))
            {
                return;
            }

            _spec = _spec with { ParentId = value };
            RaisePropertyChanged();
        }
    }

    /// <summary>
    /// Gets the direct parent task in the execution tree. Null for the root task.
    /// </summary>
    public ExecutionTask? Parent => _parent;

    /// <summary>
    /// Gets the IDs of direct dependency tasks that must complete before this task can start.
    /// </summary>
    public IReadOnlyList<ExecutionTaskId> Dependencies => _spec.Dependencies;

    /// <summary>
    /// Gets the IDs of direct child tasks.
    /// </summary>
    public IReadOnlyList<ExecutionTaskId> ChildTaskIds => _children.Select(child => child.Id).ToList().AsReadOnly();

    /// <summary>
    /// Gets the direct child tasks in the execution tree. Populated during session initialization and runtime child
    /// merging via <see cref="AddChild"/>.
    /// </summary>
    public IReadOnlyList<ExecutionTask> Children => _children.AsReadOnly();

    public bool Enabled => _spec.Enabled;

    public string DisabledReason => _spec.DisabledReason;

    // Stores the task's own authored condition before any disabled ancestor folds into the effective subtree state.
    internal bool LocallyEnabled => _spec.LocallyEnabled;

    // Carries the task's own authored disabled reason so ancestor condition changes can recompute the effective reason.
    internal string LocalDisabledReason => _spec.LocalDisabledReason;

    public IReadOnlyList<Type> DeclaredOptionTypes => _spec.DeclaredOptionTypes;

    /// <summary>
    /// Gets the optional retry policy authored for this task body.
    /// </summary>
    internal ExecutionRetryPolicy? RetryPolicy => _spec.RetryPolicy;

    /// <summary>
    /// Gets the current execution lifecycle status for this task scope.
    /// </summary>
    public ExecutionTaskState State
    {
        get => _state;
        internal set => SetProperty(ref _state, value);
    }

    /// <summary>
    /// Gets the timestamp when this visible task lifecycle first reached executable running work.
    /// </summary>
    public DateTimeOffset? StartedAt
    {
        get => _startedAt;
        internal set => SetProperty(ref _startedAt, value);
    }

    /// <summary>
    /// Gets the timestamp when this visible task lifecycle reached its terminal state.
    /// </summary>
    public DateTimeOffset? FinishedAt
    {
        get => _finishedAt;
        internal set => SetProperty(ref _finishedAt, value);
    }

    /// <summary>
    /// Gets the semantic outcome for this task scope once known. A task may still be running while this result is already
    /// determined, such as when a child failure has doomed the scope but cleanup is still unwinding.
    /// </summary>
    public ExecutionTaskOutcome? Outcome
    {
        get => _outcome;
        internal set => SetProperty(ref _outcome, value);
    }

    /// <summary>
    /// Gets the live execution task currently owned by this task, if any. This is separate from lifecycle state so the
    /// scheduler can await and identify active body executions without keeping a parallel ownership registry.
    /// </summary>
    internal Task<OperationResult>? ActiveExecutionTask
    {
        get
        {
            lock (_activeExecutionSyncRoot)
            {
                return _activeExecutionTask;
            }
        }
    }

    /// <summary>
    /// Returns whether this task currently owns a live execution task handle.
    /// </summary>
    internal bool HasActiveExecution
    {
        get
        {
            lock (_activeExecutionSyncRoot)
            {
                return _activeExecutionTask != null;
            }
        }
    }

    /// <summary>
    /// Gets the task-owned body phase that determines whether declared locks act as active ownership or reservation behavior.
    /// </summary>
    internal ExecutionTaskBodyStatus BodyStatus => (ExecutionTaskBodyStatus)Volatile.Read(ref _bodyStatus);

    /// <summary>
    /// Returns whether this task or any descendant currently owns a live execution handle. Scope-level execution locks use
    /// this to stay held while cancellation or failure cleanup is still unwinding active descendant bodies.
    /// </summary>
    internal bool HasActiveExecutionInSubtree => HasActiveExecution || _children.Any(child => child.HasActiveExecutionInSubtree);

    /// <summary>
    /// Gets whether this task is the root container for one operation subtree. Operation-scoped context walks upward to
    /// the nearest task with this marker so nested child operations keep independent state scopes.
    /// </summary>
    public bool IsOperationRoot => _spec.IsOperationRoot;

    /// <summary>
    /// Gets whether this task should be collapsed out of the graph projection unless the UI is configured to reveal
    /// hidden tasks.
    /// </summary>
    public bool IsHiddenInGraph => _spec.IsHiddenInGraph;

    /// <summary>
    /// Gets whether this task is a branch that a task table should compare with its marked siblings as columns.
    /// </summary>
    public bool IsShownAsColumn => _spec.IsShownAsColumn;

    /// <summary>
    /// Returns whether this authored task already owns a directly attached Run(...) body.
    /// Builder-time validation uses this to keep one task from mixing a static authored subtree with direct body work.
    /// </summary>
    internal bool HasAuthoredBody => _spec.ExecuteAsync != null;

    /// <summary>
    /// Gets the buffered direct log stream owned by this task body.
    /// </summary>
    public BufferedLogStream LogStream { get; }

    /// <summary>
    /// Resets the task-owned subtree log metric basis for a fresh runtime session.
    /// </summary>
    internal void ResetSubtreeMetrics()
    {
        _subtreeWarningCount = 0;
        _subtreeErrorCount = 0;
    }

    /// <summary>
    /// Applies one warning/error delta to this task's cached subtree counts.
    /// </summary>
    internal void ApplySubtreeLogDelta(int warningDelta, int errorDelta)
    {
        _subtreeWarningCount += warningDelta;
        _subtreeErrorCount += errorDelta;
        if (_subtreeWarningCount < 0 || _subtreeErrorCount < 0)
        {
            throw new InvalidOperationException($"Task '{Id}' subtree log counts cannot become negative.");
        }
    }

    /// <summary>
    /// Clears the cached subtree warning/error counts for this task.
    /// </summary>
    internal void ResetSubtreeLogCounts()
    {
        _subtreeWarningCount = 0;
        _subtreeErrorCount = 0;
    }

    /// <summary>
    /// Returns the task metrics snapshot for this visible task. Duration is derived from this task's lifecycle
    /// timestamps, while warning/error counts remain cached for the task subtree because log entries can grow without
    /// bound during long runs.
    /// </summary>
    internal ExecutionTaskMetrics GetMetrics(DateTimeOffset? now = null)
    {
        return new ExecutionTaskMetrics(GetDuration(now), _subtreeWarningCount, _subtreeErrorCount);
    }

    /// <summary>
    /// Returns this task's lifecycle duration. Completed tasks use their recorded finish time, while active tasks use the
    /// supplied clock so their displayed duration can advance until the lifecycle reaches a terminal state.
    /// </summary>
    internal TimeSpan? GetDuration(DateTimeOffset? now = null)
    {
        if (StartedAt == null)
        {
            return null;
        }

        DateTimeOffset resolvedEnd = FinishedAt ?? now ?? DateTimeOffset.Now;
        TimeSpan duration = resolvedEnd - StartedAt.Value;
        return duration < TimeSpan.Zero ? TimeSpan.Zero : duration;
    }

    /// <summary>
    /// Waits until this task is currently in the requested runtime state or transitions into it later during the current
    /// session lifetime.
    /// </summary>
    public Task WaitForStateAsync(ExecutionTaskState targetState, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        TaskCompletionSource<bool> completionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration cancellationRegistration = default;
        Action<ExecutionTask, ExecutionTaskState, ExecutionTaskOutcome?>? handler = null;

        void Cleanup()
        {
            lock (_stateChangeSyncRoot)
            {
                if (handler != null)
                {
                    StateChanged -= handler;
                }
            }

            cancellationRegistration.Dispose();
        }

        void CompleteSuccess()
        {
            Cleanup();
            completionSource.TrySetResult(true);
        }

        void CompleteFailure(ExecutionTaskState? target)
        {
            Cleanup();
            completionSource.TrySetException(CreateUnreachableStateException(target));
        }

        handler = (task, state, _) =>
        {
            if (!ReferenceEquals(task, this))
            {
                return;
            }

            if (state == targetState)
            {
                CompleteSuccess();
                return;
            }

            if (state == ExecutionTaskState.Completed)
            {
                CompleteFailure(targetState);
            }
        };

        lock (_stateChangeSyncRoot)
        {
            if (_state == targetState)
            {
                return Task.CompletedTask;
            }

            if (_state == ExecutionTaskState.Completed)
            {
                return Task.FromException(CreateUnreachableStateException(targetState));
            }

            StateChanged += handler;
            if (cancellationToken.CanBeCanceled)
            {
                cancellationRegistration = cancellationToken.Register(() =>
                {
                    Cleanup();
                    completionSource.TrySetCanceled(cancellationToken);
                });
            }
        }

        return completionSource.Task;
    }

    /// <summary>
    /// Waits until this task starts executing.
    /// </summary>
    public Task WaitForStartAsync(CancellationToken cancellationToken = default)
    {
        return WaitForStateAsync(ExecutionTaskState.Running, cancellationToken);
    }

    /// <summary>
    /// Waits until this task reaches a completed runtime state.
    /// </summary>
    public Task WaitForCompletionAsync(CancellationToken cancellationToken = default)
    {
        return WaitForStateAsync(ExecutionTaskState.Completed, cancellationToken);
    }

    /// <summary>
    /// Clones this task for a live session by preserving the full authored specification, including dependency IDs.
    /// </summary>
    internal ExecutionTask CloneForSession()
    {
        return CloneWith(_spec);
    }

    /// <summary>
    /// Creates one task clone from a (potentially overridden) specification. Callers use <c>with</c> syntax on
    /// <see cref="Spec"/> to override individual properties:
    /// <c>task.CloneWith(task.Spec with { ParentId = newParent, Title = newTitle })</c>.
    /// </summary>
    internal ExecutionTask CloneWith(TaskSpec spec)
    {
        return new ExecutionTask(spec);
    }

    /// <summary>
    /// Computes the current scheduler frontier for this task subtree while intentionally ignoring ancestor gating above
    /// this task. Callers that need effective readiness apply scope-open checks at the point where they traverse toward
    /// concrete runnable work.
    /// </summary>
    internal TaskStartState GetTaskStartState()
    {
        ValidateDisabledSubtreeInvariant();
        if (!Enabled)
        {
            return TaskStartState.NoStartableWork;
        }

        TaskStartState subtreeStartState = GetOwnWorkStartStateIgnoringAncestors();
        foreach (ExecutionTask child in _children)
        {
            subtreeStartState = CombineSubtreeStartStates(subtreeStartState, child.GetTaskStartState());
        }

        return subtreeStartState;
    }

    /// <summary>
    /// Returns the scheduler-ready branch roots beneath this task. A task with ready descendants contributes those
    /// descendant branch roots directly instead of surfacing only itself, which keeps independently ready sibling
    /// branches startable even when another sibling subtree has already inserted deeper ready work.
    /// </summary>
    internal IReadOnlyList<ExecutionTask> GetSchedulerReadyBranchRoots()
    {
        ValidateDisabledSubtreeInvariant();
        if (!Enabled || State == ExecutionTaskState.Completed)
        {
            return Array.Empty<ExecutionTask>();
        }

        /* Descendant work is only scheduler-ready when this scope itself is open for descendant execution. Child frontier
           queries stay ancestor-independent, so this method applies the current scope gate directly instead of
           synthesizing a separate effective start-state enum value. */
        List<ExecutionTask> readyChildBranches = IsScopeOpenForDescendantWork()
            ? _children
                .Where(child => IsSchedulerStartCandidate(child.GetTaskStartState()))
                .SelectMany(child => child.GetSchedulerReadyBranchRoots())
                .ToList()
            : new List<ExecutionTask>();

        if (CanStartOwnWork())
        {
            if (_children.Count == 0)
            {
                return new[] { this };
            }

            /* A task that can start its own body while also containing ready descendants still represents one scheduler
               branch root. Starting the task body may itself produce more ready work, but that should not suppress the
               descendant branch roots of sibling subtrees. */
            readyChildBranches.Insert(0, this);
            return readyChildBranches;
        }

        return readyChildBranches;
    }

    /// <summary>
    /// Resolves the concrete task that would enter Running next for this ready branch by following the same child-first
    /// traversal the scheduler uses to start work.
    /// </summary>
    internal ExecutionTask? TryGetNextStartableTask()
    {
        /* Child-first traversal should only walk into descendants when this scope is currently open for descendant
           execution. Locally ready descendants beneath a closed scope stay pending until the ancestor gate opens. */
        if (IsScopeOpenForDescendantWork())
        {
            foreach (ExecutionTask child in _children)
            {
                if (IsSchedulerStartCandidate(child.GetTaskStartState()))
                {
                    return child.TryGetNextStartableTask();
                }
            }
        }

        return CanStartOwnWork() ? this : null;
    }

    /// <summary>
    /// Returns the concrete task that would enter Running next for this ready branch.
    /// </summary>
    internal ExecutionTask GetNextStartableTask()
    {
        return TryGetNextStartableTask()
            ?? throw new InvalidOperationException($"Task '{Id}' does not have any work ready to start.");
    }

    /// <summary>
    /// Returns the locks declared for this task's current execution scope. Task-authored locks follow this task's body
    /// status, while operation-declared locks apply only to executable task bodies.
    /// </summary>
    internal IReadOnlyList<ExecutionLock> GetExecutionScopeLocks(IOperationParameterContext context)
    {
        // Task-authored locks use one resolver path whether they were declared statically or from live task data.
        IReadOnlyList<ExecutionLock> taskLocks = _spec.ResolveExecutionLocks?.Invoke(context)
            ?? Array.Empty<ExecutionLock>();
        if (!HasAuthoredBody)
        {
            return taskLocks;
        }

        /* Executable task bodies must satisfy both caller-authored locks and operation-declared locks. This lets a task
           protect its caller-specific resource while the underlying operation enforces its own active-use rules. */
        return NormalizeExecutionLocks(
            taskLocks.Concat(Operation.GetDeclaredExecutionLocks(CreateValidatedOperationParameters(context))));
    }

    /// <summary>
    /// Resolves the concrete next startable task in this subtree. Task-local selection stays here with the task, while
    /// the session still owns runtime-context construction and state transitions, and the scheduler still owns when
    /// execution actually begins.
    /// </summary>
    internal ExecutionTask ResolveTaskToStart()
    {
        return GetNextStartableTask();
    }

    /// <summary>
    /// Adds one child task to this task and wires the parent-child object references so the tree can be navigated
    /// directly without external lookup. Deduplicates by task identity.
    /// </summary>
    internal void AddChild(ExecutionTask child)
    {
        if (child == null)
        {
            throw new ArgumentNullException(nameof(child));
        }

        if (_children.Any(existing => existing.Id == child.Id))
        {
            return;
        }

        if (!Enabled && child.Enabled)
        {
            throw CreateEnabledDescendantUnderDisabledParentException(child);
        }

        _children.Add(child);
        child._parent = this;
        // Parents observe child state transitions so child lifecycle changes roll up immediately.
        child.StateChanged += HandleObservedTaskChanged;
        RaisePropertyChanged(nameof(Children));
        RaisePropertyChanged(nameof(ChildTaskIds));
    }

    /// <summary>
    /// Wires one runtime dependency observation edge so this task recomputes itself whenever that dependency changes.
    /// Authored dependency IDs stay on the spec; this runtime link only drives observation.
    /// </summary>
    internal void ObserveDependency(ExecutionTask dependency)
    {
        if (dependency == null)
        {
            throw new ArgumentNullException(nameof(dependency));
        }

        if (dependency.Id == Id)
        {
            throw new InvalidOperationException($"Task '{Id}' cannot observe itself as a dependency.");
        }

        if (_observedDependencies.Any(existing => existing.Id == dependency.Id))
        {
            return;
        }

        _observedDependencies.Add(dependency);
        // Dependency state transitions can change this task's visible blocker state.
        dependency.StateChanged += HandleObservedTaskChanged;
    }

    /// <summary>
    /// Recomputes this task's derived graph state after one observed child or dependency changed. Visible lifecycle and
    /// semantic outcome still come from this task's own projection logic, and no-op status projections still publish so
    /// observers that derive scheduler readiness from the live graph can refresh.
    /// </summary>
    internal void RefreshDerivedStateFromObservations()
    {
        ValidateDisabledSubtreeInvariant();
        (ExecutionTaskState state, ExecutionTaskOutcome? outcome) = ComputeRolledUpStateFromChildren();
        TransitionStatus(state, outcome);
    }

    /// <summary>
    /// Handles one observed child or dependency change by refreshing this task's own derived graph state.
    /// </summary>
    private void HandleObservedTaskChanged(ExecutionTask observedTask, ExecutionTaskState _, ExecutionTaskOutcome? __)
    {
        if (observedTask == null)
        {
            throw new ArgumentNullException(nameof(observedTask));
        }

        RefreshDerivedStateFromObservations();
    }

    internal void InitializeRuntimeState()
    {
        /* Live session tasks always begin in queued runtime state once the session clones and attaches them. Semantic
           outcome stays separate so disabled tasks can still render as Disabled while the scheduler treats them as
           already finished. */
        ExecutionTaskState initialState = Enabled ? ExecutionTaskState.Queued : ExecutionTaskState.Completed;
        State = initialState;
        Outcome = Enabled ? null : ExecutionTaskOutcome.Disabled;
        StartedAt = null;
        FinishedAt = null;
        ResetSubtreeMetrics();
        SetBodyStatus(GetInitialBodyStatus(), notifyLockWaiters: false);
        lock (_activeExecutionSyncRoot)
        {
            _activeExecutionTask = null;
        }
    }

    /// <summary>
    /// Attaches one live execution handle to this task. Tasks own their active execution handles directly so the
    /// scheduler can scan the graph for in-flight work instead of maintaining a duplicated running-task registry.
    /// </summary>
    internal void AttachActiveExecution(Task<OperationResult> executionTask)
    {
        if (executionTask == null)
        {
            throw new ArgumentNullException(nameof(executionTask));
        }

        lock (_activeExecutionSyncRoot)
        {
            if (_activeExecutionTask != null)
            {
                throw new InvalidOperationException($"Task '{Id}' already has an active execution handle.");
            }

            _activeExecutionTask = executionTask;
        }
    }

    /// <summary>
    /// Clears the active execution handle from this task after the scheduler has observed completion. The completed task
    /// must match the attached handle exactly so ownership cannot drift between overlapping executions.
    /// </summary>
    internal void ClearActiveExecution(Task<OperationResult> executionTask)
    {
        if (executionTask == null)
        {
            throw new ArgumentNullException(nameof(executionTask));
        }

        lock (_activeExecutionSyncRoot)
        {
            if (!ReferenceEquals(_activeExecutionTask, executionTask))
            {
                throw new InvalidOperationException($"Task '{Id}' cannot clear a non-owned execution handle.");
            }

            _activeExecutionTask = null;
        }
    }

    /// <summary>
    /// Runs the supplied authored body inside this task's active body-execution lifecycle boundary.
    /// </summary>
    internal async Task<OperationResult> RunBodyAsync(Func<Task<OperationResult>> executeAsync)
    {
        _ = executeAsync ?? throw new ArgumentNullException(nameof(executeAsync));
        EnterBodyExecution();
        try
        {
            return await executeAsync().ConfigureAwait(false);
        }
        finally
        {
            CompleteBodyExecution();
        }
    }

    /// <summary>
    /// Marks this authored task body as actively executing its own code after scheduler lock admission succeeds.
    /// </summary>
    private void EnterBodyExecution()
    {
        if (!HasAuthoredBody)
        {
            throw new InvalidOperationException($"Task '{Id}' cannot enter body execution because it has no authored body.");
        }

        ExecutionTaskBodyStatus currentStatus = BodyStatus;
        if (currentStatus != ExecutionTaskBodyStatus.NotExecuting)
        {
            throw new InvalidOperationException($"Task '{Id}' cannot enter body execution from status '{currentStatus}'.");
        }

        SetBodyStatus(ExecutionTaskBodyStatus.Executing);
    }

    /// <summary>
    /// Runs one inserted-child wait inside this task's child-wait lifecycle boundary. The supplied delegate must invoke
    /// the provided callback exactly once before inserted child work becomes visible to the scheduler.
    /// </summary>
    internal async Task<OperationResult> RunInsertedChildWaitAsync(Func<Action, Task<OperationResult>> waitAsync)
    {
        _ = waitAsync ?? throw new ArgumentNullException(nameof(waitAsync));
        bool enteredInsertedChildWait = false;
        try
        {
            OperationResult result = await waitAsync(
                () =>
                {
                    if (enteredInsertedChildWait)
                    {
                        throw new InvalidOperationException($"Task '{Id}' entered child-wait lifecycle more than once during one wait boundary.");
                    }

                    EnterInsertedChildWait();
                    enteredInsertedChildWait = true;
                }).ConfigureAwait(false);
            if (!enteredInsertedChildWait)
            {
                throw new InvalidOperationException($"Task '{Id}' did not enter child-wait lifecycle before inserted child work became visible.");
            }

            return result;
        }
        finally
        {
            if (enteredInsertedChildWait)
            {
                ResumeBodyExecutionAfterChildWait();
            }
        }
    }

    /// <summary>
    /// Marks this running body as suspended before inserted child-operation work becomes visible to the scheduler.
    /// </summary>
    private void EnterInsertedChildWait()
    {
        ExecutionTaskBodyStatus currentStatus = BodyStatus;
        if (currentStatus != ExecutionTaskBodyStatus.Executing)
        {
            throw new InvalidOperationException($"Task '{Id}' cannot wait for inserted child work from body status '{currentStatus}'.");
        }

        SetBodyStatus(ExecutionTaskBodyStatus.WaitingForChild);
    }

    /// <summary>
    /// Marks this child-waiting body as actively executing its own code again after inserted child work completes.
    /// </summary>
    private void ResumeBodyExecutionAfterChildWait()
    {
        ExecutionTaskBodyStatus currentStatus = BodyStatus;
        if (currentStatus != ExecutionTaskBodyStatus.WaitingForChild)
        {
            throw new InvalidOperationException($"Task '{Id}' cannot resume body execution from status '{currentStatus}'.");
        }

        SetBodyStatus(ExecutionTaskBodyStatus.Executing);
    }

    /// <summary>
    /// Marks this task body inactive after its authored execution delegate has finished.
    /// </summary>
    private void CompleteBodyExecution()
    {
        if (!HasAuthoredBody)
        {
            return;
        }

        SetBodyStatus(ExecutionTaskBodyStatus.NotExecuting);
    }

    /// <summary>
    /// Returns the inactive body status that matches the current authored task shape.
    /// </summary>
    private ExecutionTaskBodyStatus GetInitialBodyStatus()
    {
        return HasAuthoredBody ? ExecutionTaskBodyStatus.NotExecuting : ExecutionTaskBodyStatus.None;
    }

    /// <summary>
    /// Publishes one body status value and wakes lock waiters for live lifecycle changes that affect compatibility.
    /// </summary>
    private void SetBodyStatus(ExecutionTaskBodyStatus status, bool notifyLockWaiters = true)
    {
        ExecutionTaskBodyStatus previousStatus = (ExecutionTaskBodyStatus)Interlocked.Exchange(ref _bodyStatus, (int)status);
        if (notifyLockWaiters && previousStatus != status)
        {
            ExecutionLocks.NotifyOwnerBodyStatusChanged();
        }
    }

    /// <summary>
    /// Adds one dependency on another task that must complete before this task can start. Deduplicates by task identity.
    /// Called during plan authoring when the builder wires sequencing frontiers.
    /// </summary>
    internal void AddDependency(ExecutionTaskId dependencyId)
    {
        if (Dependencies.Contains(dependencyId))
        {
            return;
        }

        List<ExecutionTaskId> dependencies = Dependencies.ToList();
        dependencies.Add(dependencyId);
        _spec = _spec with { Dependencies = dependencies.AsReadOnly() };
        RaisePropertyChanged(nameof(Dependencies));
    }

    /// <summary>
    /// Updates builder-owned presentation metadata before the task graph becomes a live runtime session.
    /// </summary>
    internal void SetDescription(string description)
    {
        _spec = _spec with { Description = description ?? string.Empty };
    }

    /// <summary>
    /// Updates this task's own authored condition without yet folding in any disabled ancestor state.
    /// </summary>
    internal void SetLocalCondition(bool enabled, string? disabledReason)
    {
        string normalizedDisabledReason = enabled ? string.Empty : (disabledReason ?? string.Empty);
        _spec = _spec with
        {
            LocallyEnabled = enabled,
            LocalDisabledReason = normalizedDisabledReason
        };
    }

    /// <summary>
    /// Applies the effective authored participation state after local and ancestor conditions have been combined.
    /// </summary>
    internal void ApplyEffectiveCondition(bool enabled, string? disabledReason)
    {
        string normalizedDisabledReason = enabled ? string.Empty : (disabledReason ?? string.Empty);
        _spec = _spec with
        {
            Enabled = enabled,
            DisabledReason = normalizedDisabledReason
        };
    }

    /// <summary>
    /// Assigns the operation-root parameter resolver that all tasks inside this operation subtree use during execution.
    /// </summary>
    internal void SetOperationParameterResolver(Func<IOperationParameterContext, OperationParameters> resolveOperationParameters)
    {
        _spec = _spec with { ResolveOperationParameters = resolveOperationParameters ?? throw new ArgumentNullException(nameof(resolveOperationParameters)) };
    }

    /// <summary>
    /// Resolves the single operation parameter bag for this task's nearest operation root.
    /// </summary>
    internal OperationParameters ResolveOperationParameters(IOperationParameterContext context)
    {
        return GetOperationRoot().GetOrCreateOperationParameters(context);
    }

    /// <summary>
    /// Finds the nearest operation-root ancestor so runtime child-operation parameters stay scoped to the operation that
    /// declared them and never leak into nested child operations with their own parameter identity.
    /// </summary>
    private ExecutionTask GetOperationRoot()
    {
        for (ExecutionTask? currentTask = this; currentTask != null; currentTask = currentTask.Parent)
        {
            if (currentTask.IsOperationRoot)
            {
                return currentTask;
            }
        }

        throw new InvalidOperationException($"Task '{Id}' is not contained within any operation root.");
    }

    /// <summary>
    /// Lazily creates and caches the operation parameter bag for one operation root so parameter resolution has one
    /// runtime path for normal operations and imported child operations alike.
    /// </summary>
    private OperationParameters GetOrCreateOperationParameters(IOperationParameterContext context)
    {
        lock (_operationParametersSyncRoot)
        {
            if (_operationParametersResolved)
            {
                return _resolvedOperationParameters
                    ?? throw new InvalidOperationException($"Operation parameters for task '{Id}' were resolved as null.");
            }

            Func<IOperationParameterContext, OperationParameters> resolveOperationParameters = _spec.ResolveOperationParameters
                ?? throw new InvalidOperationException($"Operation root task '{Id}' does not define an operation parameter resolver.");
            _resolvedOperationParameters = resolveOperationParameters(context)
                ?? throw new InvalidOperationException($"Operation root task '{Id}' resolved null operation parameters.");
            _operationParametersResolved = true;
            return _resolvedOperationParameters;
        }
    }

    /// <summary>
    /// Assigns execution locks directly to this authored task so the runtime can apply active ownership or reservation
    /// behavior from the task's live execution lifecycle.
    /// </summary>
    internal void SetExecutionLocks(IReadOnlyList<ExecutionLock> executionLocks)
    {
        _ = executionLocks ?? throw new ArgumentNullException(nameof(executionLocks));
        // Static lock declarations are stored as a context-independent resolver so all task-authored locks use one path.
        IReadOnlyList<ExecutionLock> normalizedLocks = NormalizeExecutionLocks(executionLocks);
        _spec = _spec with
        {
            ResolveExecutionLocks = _ => normalizedLocks
        };
    }

    /// <summary>
    /// Assigns execution locks that are resolved from the live runtime parameter context before this task starts or opens
    /// descendant work under reservation behavior.
    /// </summary>
    internal void SetExecutionLocks(Func<IOperationParameterContext, IEnumerable<ExecutionLock>> resolveExecutionLocks)
    {
        _ = resolveExecutionLocks ?? throw new ArgumentNullException(nameof(resolveExecutionLocks));
        _spec = _spec with
        {
            ResolveExecutionLocks = context => NormalizeExecutionLocks(resolveExecutionLocks(context))
        };
    }

    /// <summary>
    /// Removes null entries and duplicate lock keys so every lock owner exposes one stable lock list to the scheduler.
    /// </summary>
    private static IReadOnlyList<ExecutionLock> NormalizeExecutionLocks(IEnumerable<ExecutionLock> executionLocks)
    {
        _ = executionLocks ?? throw new ArgumentNullException(nameof(executionLocks));
        return executionLocks
            .Where(executionLock => executionLock != null)
            .Distinct()
            .ToList();
    }

    /// <summary>
    /// Attaches one executable body directly to this authored task during plan building.
    /// </summary>
    internal void SetExecuteAsync(Func<ExecutionTaskContext, Task<OperationResult>> executeAsync)
    {
        _spec = _spec with { ExecuteAsync = executeAsync ?? throw new ArgumentNullException(nameof(executeAsync)) };
        SetBodyStatus(ExecutionTaskBodyStatus.NotExecuting, notifyLockWaiters: false);
    }

    /// <summary>
    /// Assigns the opt-in retry policy that wraps this task body during session execution.
    /// </summary>
    internal void SetRetryPolicy(ExecutionRetryPolicy retryPolicy)
    {
        _spec = _spec with { RetryPolicy = retryPolicy ?? throw new ArgumentNullException(nameof(retryPolicy)) };
    }

    /// <summary>
    /// Builds the validated parameter view that operation-declared locks use for this task's resolved operation parameter
    /// bag.
    /// </summary>
    private ValidatedOperationParameters CreateValidatedOperationParameters(IOperationParameterContext context)
    {
        return new ValidatedOperationParameters(Title, ResolveOperationParameters(context), DeclaredOptionTypes);
    }

    /// <summary>
    /// Controls whether this authored task is hidden in the graph projection until debugging reveals internal nodes.
    /// </summary>
    internal void SetHiddenInGraph(bool isHiddenInGraph)
    {
        _spec = _spec with { IsHiddenInGraph = isHiddenInGraph };
    }

    /// <summary>
    /// Marks this authored task as a comparable branch for task tables.
    /// </summary>
    internal void SetShownAsColumn()
    {
        _spec = _spec with { IsShownAsColumn = true };
    }

    /// <summary>
    /// Stores optional task-local extension data for operation/runtime helpers. Core per-task runtime data such as
    /// lifecycle, subtree metrics, and logs live on dedicated task fields instead of in this extensibility bag.
    /// </summary>
    internal void SetData<T>(T value) where T : class
    {
        _dataByType[typeof(T)] = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// Reads optional task-local extension data previously attached through <see cref="SetData{T}(T)"/>.
    /// </summary>
    internal bool TryGetLocalData<T>(out T? value) where T : class
    {
        if (_dataByType.TryGetValue(typeof(T), out object? rawValue) && rawValue is T typedValue)
        {
            value = typedValue;
            return true;
        }

        value = null;
        return false;
    }

    /// <summary>
    /// Applies one complete runtime status update and raises property notifications only after the full state is
    /// internally consistent. This prevents observers from seeing torn combinations such as Running plus Result=Completed.
    /// </summary>
    internal void ApplyRuntimeState(ExecutionTaskState state, ExecutionTaskOutcome? outcome, DateTimeOffset? startedAt, DateTimeOffset? finishedAt)
    {
        bool stateChanged = !Equals(_state, state);
        bool outcomeChanged = !Equals(_outcome, outcome);
        bool startedAtChanged = !Equals(_startedAt, startedAt);
        bool finishedAtChanged = !Equals(_finishedAt, finishedAt);

        _state = state;
        _outcome = outcome;
        _startedAt = startedAt;
        _finishedAt = finishedAt;

        /* Task-local observers should see a self-consistent task status before the task-level state-changed event fires. */

        if (stateChanged)
        {
            RaisePropertyChanged(nameof(State));
        }

        if (outcomeChanged)
        {
            RaisePropertyChanged(nameof(Outcome));
        }

        if (startedAtChanged)
        {
            RaisePropertyChanged(nameof(StartedAt));
        }

        if (finishedAtChanged)
        {
            RaisePropertyChanged(nameof(FinishedAt));
        }

        if (stateChanged || outcomeChanged)
        {
            RaiseStateChanged();
        }
    }

    /// <summary>
    /// Raises the actual transition event while preserving the existing subscribe/inspect synchronization used by local
    /// waiters. The payload snapshots the current visible task state at raise time so subscribers can use it directly.
    /// </summary>
    private void RaiseStateChanged()
    {
        Action<ExecutionTask, ExecutionTaskState, ExecutionTaskOutcome?>? stateChanged;
        lock (_stateChangeSyncRoot)
        {
            stateChanged = StateChanged;
        }

        stateChanged?.Invoke(this, State, Outcome);
    }

    protected void RaisePropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private void SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (Equals(field, value))
        {
            return;
        }

        field = value;
        RaisePropertyChanged(propertyName);
    }

    /// <summary>
    /// Creates a consistent exception when a caller waits for a state the task can no longer reach.
    /// </summary>
    private InvalidOperationException CreateUnreachableStateException(ExecutionTaskState? targetState)
    {
        return targetState == null
            ? new InvalidOperationException($"Task '{Title}' ({Id}) completed before one or more awaited states were reached.")
            : new InvalidOperationException($"Task '{Title}' ({Id}) completed before reaching awaited state '{targetState}'.");
    }

    /// <summary>
    /// Returns whether all direct dependencies for this task are satisfied strongly enough for downstream work to start.
    /// Resolves dependency IDs by walking the tree from the root. The O(n) walk per dependency is acceptable for trees
    /// of 10-100 nodes and keeps dependency storage in authored task specs instead of maintaining cached object
    /// references.
    /// </summary>
    internal bool AreDependenciesSatisfied()
    {
        if (Dependencies.Count == 0)
        {
            return true;
        }

        ExecutionTask root = GetTreeRoot();
        return Dependencies.All(id => IsDependencySatisfied(root, id));
    }

    /// <summary>
    /// Returns whether one dependency task is satisfied strongly enough for downstream work to start. Disabled
    /// dependencies are treated as satisfied when their own transitive dependencies are also satisfied.
    /// </summary>
    private static bool IsDependencySatisfied(ExecutionTask root, ExecutionTaskId dependencyId)
    {
        ExecutionTask dependencyTask = root.FindTask(dependencyId)
            ?? throw new InvalidOperationException($"Dependency task '{dependencyId}' not found in the execution tree.");

        if (dependencyTask.Outcome == ExecutionTaskOutcome.Completed)
        {
            return true;
        }

        if (dependencyTask.Outcome != ExecutionTaskOutcome.Disabled)
        {
            return false;
        }

        /* Disabled dependencies pass through to their own dependencies so the scheduler treats a chain of disabled
           tasks as satisfied only when the entire transitive chain has completed or is disabled-through. */
        return dependencyTask.Dependencies.All(id => IsDependencySatisfied(root, id));
    }

    /// <summary>
    /// Returns whether this task's directly attached runnable work can start immediately.
    /// </summary>
    internal bool CanStartOwnWork()
    {
        return IsSchedulerStartCandidate(GetOwnWorkStartStateIgnoringAncestors()) && AreAncestorsOpen();
    }

    /// <summary>
    /// Returns whether a task-local frontier should be offered to the scheduler for lock acquisition or body start.
    /// </summary>
    private static bool IsSchedulerStartCandidate(TaskStartState state)
    {
        return state is TaskStartState.Ready or TaskStartState.AwaitingLock;
    }

    /// <summary>
    /// Returns the current local own-work scheduler state for this task body while intentionally ignoring ancestor
    /// gating above this task.
    /// </summary>
    private TaskStartState GetOwnWorkStartStateIgnoringAncestors()
    {
        if (!Enabled || _spec.ExecuteAsync == null || State == ExecutionTaskState.Completed)
        {
            return TaskStartState.NoStartableWork;
        }

        if (State == ExecutionTaskState.AwaitingLock && StartedAt == null)
        {
            return TaskStartState.AwaitingLock;
        }

        if (State == ExecutionTaskState.Queued && AreDependenciesSatisfied())
        {
            return TaskStartState.Ready;
        }

        if (State == ExecutionTaskState.Running && StartedAt != null && FinishedAt == null)
        {
            return TaskStartState.Running;
        }

        return State == ExecutionTaskState.Queued && !AreDependenciesSatisfied()
            ? TaskStartState.AwaitingDependency
            : TaskStartState.NoStartableWork;
    }

    /// <summary>
    /// Returns this task subtree's scheduler frontier only when this task's own dependency gate is open. Descendant-local
    /// readiness is not reachable while the container itself is still blocked by dependencies.
    /// </summary>
    private TaskStartState GetReachableTaskStartStateForParentRollup()
    {
        if (!Enabled || State == ExecutionTaskState.Completed || Outcome != null)
        {
            return TaskStartState.NoStartableWork;
        }

        if (!AreDependenciesSatisfied())
        {
            return TaskStartState.AwaitingDependency;
        }

        return GetTaskStartState();
    }

    /// <summary>
    /// Returns whether this task's own executable body is the task currently waiting on an execution lock. Direct task
    /// lock wait happens before the task has ever reached Running, so StartedAt remains unset. Rolled-up descendant lock
    /// wait can also use the AwaitingLock state, but those parents already have StartedAt once their own body
    /// began executing.
    /// </summary>
    internal bool IsOwnWorkWaitingForExecutionLock()
    {
        return GetOwnWorkStartStateIgnoringAncestors() == TaskStartState.AwaitingLock;
    }

    /// <summary>
    /// Returns whether descendant work beneath this task may start once ancestor gating above this task is ignored.
    /// Descendants are blocked when this scope itself is completed, doomed, or still waiting on its own dependencies.
    /// </summary>
    private bool IsScopeOpenForDescendantWork()
    {
        return Enabled
            && State != ExecutionTaskState.Completed
            && Outcome == null
            && AreDependenciesSatisfied()
            && AreAncestorsOpen();
    }

    /// <summary>
    /// Combines two ancestor-independent subtree start states using the same priority order the scheduler relies on when
    /// deciding which scheduler frontier a subtree currently presents.
    /// </summary>
    private static TaskStartState CombineSubtreeStartStates(TaskStartState currentState, TaskStartState candidateState)
    {
        return GetSubtreeStartStatePriority(candidateState) > GetSubtreeStartStatePriority(currentState)
            ? candidateState
            : currentState;
    }

    /// <summary>
    /// Returns the fixed priority for one ancestor-independent subtree start state.
    /// </summary>
    private static int GetSubtreeStartStatePriority(TaskStartState state)
    {
        return state switch
        {
            TaskStartState.AwaitingLock => 4,
            TaskStartState.Ready => 3,
            TaskStartState.Running => 2,
            TaskStartState.AwaitingDependency => 1,
            _ => 0
        };
    }

    /// <summary>
    /// Returns whether every ancestor container for this task is structurally open, meaning none have completed or been
    /// assigned a doomed outcome, and all ancestor dependencies are satisfied.
    /// </summary>
    internal bool AreAncestorsOpen()
    {
        ExecutionTask? currentTask = _parent;
        while (currentTask != null)
        {
            if (currentTask.State == ExecutionTaskState.Completed || currentTask.Outcome != null)
            {
                return false;
            }

            if (!currentTask.AreDependenciesSatisfied())
            {
                return false;
            }

            currentTask = currentTask._parent;
        }

        return true;
    }

    /// <summary>
    /// Computes the rolled-up lifecycle state and semantic outcome for this task from its current local task facts, each
    /// direct child's already-rolled-up runtime snapshot, and each direct child's current scheduler frontier. This is the
    /// single state-projection path for both direct task refresh and ancestor-container rollup.
    /// </summary>
    internal (ExecutionTaskState state, ExecutionTaskOutcome? outcome) ComputeRolledUpStateFromChildren()
    {
        ValidateDisabledSubtreeInvariant();
        if (!Enabled)
        {
            /* Disabled tasks keep one terminal semantic projection regardless of observed child or dependency changes.
               Rollup must pin both lifecycle and outcome here so observer refresh cannot reinterpret disabled work as an
               ordinary successful completion. */
            return (ExecutionTaskState.Completed, ExecutionTaskOutcome.Disabled);
        }

        TaskStartState ownStartState = GetOwnWorkStartStateIgnoringAncestors();
        TaskStartState subtreeStartState = ownStartState;
        bool ownTaskIsWaitingForExecutionLock = ownStartState == TaskStartState.AwaitingLock;
        /* Fold the direct-child contribution into one contiguous block here so parent rollup logic can read all child
           facts in one place without needing a separate helper type that merely transports these locals elsewhere. */
        bool childHasStartedWork = false;
        bool hasReadyChild = false;
        bool hasRunningChild = false;
        bool hasWaitingForExecutionLockChild = false;
        bool hasExternalDependencyWaitChild = false;
        bool hasQueuedChild = false;
        bool hasNonTerminalChild = false;
        ExecutionTask? failedChildTask = null;
        ExecutionTask? cancelledChildTask = null;
        ExecutionTask? interruptedChildTask = null;
        ExecutionTask? skippedChildTask = null;
        bool allChildrenDisabled = _children.Count > 0;
        foreach (ExecutionTask childTask in _children)
        {
            TaskStartState childStartState = childTask.GetReachableTaskStartStateForParentRollup();
            subtreeStartState = CombineSubtreeStartStates(subtreeStartState, childStartState);
            /* Each child's observed state and outcome already roll up its whole subtree, so the parent can infer whether
               work started anywhere below that child from the direct-child snapshot. A child whose runtime lifecycle is
               Running must count as running even when its scheduler frontier is dominated by deeper lock-wait work,
               because lifecycle rollup and scheduler frontier priority answer different questions. */
            childHasStartedWork |= childTask.HasStarted;
            hasReadyChild |= childStartState == TaskStartState.Ready;
            hasRunningChild |= childTask.State == ExecutionTaskState.Running || childStartState == TaskStartState.Running;
            hasWaitingForExecutionLockChild |= childStartState == TaskStartState.AwaitingLock;
            hasExternalDependencyWaitChild |= childStartState == TaskStartState.AwaitingDependency
                && childTask.HasExternalDependencyWaitInSubtree(this);
            hasQueuedChild |= childTask.State is ExecutionTaskState.Queued or ExecutionTaskState.Planned;
            hasNonTerminalChild |= childTask.State != ExecutionTaskState.Completed;
            failedChildTask ??= childTask.Outcome == ExecutionTaskOutcome.Failed ? childTask : null;
            cancelledChildTask ??= childTask.Outcome == ExecutionTaskOutcome.Cancelled ? childTask : null;
            interruptedChildTask ??= childTask.Outcome == ExecutionTaskOutcome.Interrupted ? childTask : null;
            skippedChildTask ??= childTask.Outcome == ExecutionTaskOutcome.Skipped ? childTask : null;
            allChildrenDisabled &= childTask.Outcome == ExecutionTaskOutcome.Disabled;
        }

        bool subtreeHasStarted = HasStarted || childHasStartedWork;
        /* The scheduler frontier for this subtree includes descendant work, not only the task's own local body. That keeps
           parent lock-wait and dependency-wait rollups tied to the next reachable frontier when descendant work dominates
           while the task itself is still running or queued. */
        bool ownTaskIsRunning = State == ExecutionTaskState.Running && subtreeStartState == TaskStartState.Running;
        bool ownTaskIsQueued = State == ExecutionTaskState.Queued && subtreeStartState is TaskStartState.Ready or TaskStartState.AwaitingDependency;
        bool subtreeIsPureDependencyWait = subtreeHasStarted
            && !ownTaskIsRunning
            && !ownTaskIsWaitingForExecutionLock
            && hasExternalDependencyWaitChild
            && !hasRunningChild
            && !hasWaitingForExecutionLockChild
            && !hasReadyChild;

        ExecutionTaskState parentState;
        if (Outcome is ExecutionTaskOutcome.Failed or ExecutionTaskOutcome.Cancelled or ExecutionTaskOutcome.Interrupted or ExecutionTaskOutcome.Skipped)
        {
            parentState = ExecutionTaskState.Completed;
        }
        /* Active work remains the strongest non-terminal signal. If no direct child is actually running, a reachable
           execution-lock waiter should surface as the parent state even when other descendants are dependency-blocked. */
        else if (ownTaskIsRunning || hasRunningChild)
        {
            parentState = ExecutionTaskState.Running;
        }
        else if (ownTaskIsWaitingForExecutionLock || hasWaitingForExecutionLockChild)
        {
            parentState = ExecutionTaskState.AwaitingLock;
        }
        else if (subtreeIsPureDependencyWait)
        {
            parentState = ExecutionTaskState.AwaitingDependency;
        }
        else if (ownTaskIsQueued || hasQueuedChild || hasExternalDependencyWaitChild || hasNonTerminalChild)
        {
            parentState = subtreeHasStarted || Outcome != null
                ? ExecutionTaskState.Running
                : ExecutionTaskState.Queued;
        }
        else
        {
            parentState = ExecutionTaskState.Completed;
        }

        ExecutionTaskOutcome? parentOutcome = Outcome is ExecutionTaskOutcome.Failed or ExecutionTaskOutcome.Cancelled or ExecutionTaskOutcome.Interrupted or ExecutionTaskOutcome.Skipped
            ? Outcome
            : ownTaskIsRunning || ownTaskIsWaitingForExecutionLock || ownTaskIsQueued || subtreeIsPureDependencyWait || hasQueuedChild || hasRunningChild || hasWaitingForExecutionLockChild || hasExternalDependencyWaitChild || hasNonTerminalChild
                ? null
                : failedChildTask != null
                    ? ExecutionTaskOutcome.Failed
                    : cancelledChildTask != null
                        ? ExecutionTaskOutcome.Cancelled
                        : interruptedChildTask != null
                            ? ExecutionTaskOutcome.Interrupted
                            : allChildrenDisabled
                                ? ExecutionTaskOutcome.Disabled
                                : skippedChildTask != null
                                    ? ExecutionTaskOutcome.Skipped
                                    : ExecutionTaskOutcome.Completed;
        if (parentOutcome == ExecutionTaskOutcome.Completed && hasNonTerminalChild)
        {
            throw new InvalidOperationException($"Task '{Id}' cannot roll up to completed while child work is still non-terminal.");
        }

        return (parentState, parentOutcome);
    }

    /// <summary>
    /// Returns whether this subtree currently contributes a dependency-wait frontier whose blocking dependency lives
    /// outside the supplied ancestor scope. Queued descendants blocked only by unfinished work inside that scope are
    /// downstream of the frontier and therefore should not change the ancestor's rolled-up blocker state on their own.
    /// </summary>
    internal bool HasExternalDependencyWaitInSubtree(ExecutionTask scopeRoot)
    {
        if (scopeRoot == null)
        {
            throw new ArgumentNullException(nameof(scopeRoot));
        }

        if (!AreDependenciesSatisfied())
        {
            return HasUnsatisfiedDependenciesOutsideScope(scopeRoot);
        }

        if (GetTaskStartState() != TaskStartState.AwaitingDependency)
        {
            return false;
        }

        if (GetOwnWorkStartStateIgnoringAncestors() == TaskStartState.AwaitingDependency
            && HasUnsatisfiedDependenciesOutsideScope(scopeRoot))
        {
            return true;
        }

        foreach (ExecutionTask child in _children)
        {
            if (child.HasExternalDependencyWaitInSubtree(scopeRoot))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns whether this task has reached a terminal runtime state.
    /// </summary>
    internal bool IsTerminal => State == ExecutionTaskState.Completed;

    /// <summary>
    /// Walks up the parent chain to find the root of the execution tree. Used by dependency resolution to locate
    /// sibling and cousin tasks by ID without needing an external session reference.
    /// </summary>
    private ExecutionTask GetTreeRoot()
    {
        ExecutionTask current = this;
        while (current._parent != null)
        {
            current = current._parent;
        }

        return current;
    }

    /// <summary>
    /// Returns whether this task has at least one currently unsatisfied dependency whose blocking task lies outside the
    /// supplied ancestor scope. Disabled dependencies delegate to their own dependencies so disabled-through chains only
    /// count as external blockers when the first unfinished real blocker lies outside that scope.
    /// </summary>
    private bool HasUnsatisfiedDependenciesOutsideScope(ExecutionTask scopeRoot)
    {
        ExecutionTask root = GetTreeRoot();
        return Dependencies.Any(dependencyId => HasUnsatisfiedDependencyOutsideScope(root, scopeRoot, dependencyId));
    }

    /// <summary>
    /// Follows one dependency chain until it reaches the first still-unsatisfied blocker and reports whether that real
    /// blocker lies outside the supplied ancestor scope.
    /// </summary>
    private static bool HasUnsatisfiedDependencyOutsideScope(ExecutionTask root, ExecutionTask scopeRoot, ExecutionTaskId dependencyId)
    {
        ExecutionTask dependencyTask = root.FindTask(dependencyId)
            ?? throw new InvalidOperationException($"Dependency task '{dependencyId}' not found in the execution tree.");

        if (dependencyTask.Outcome == ExecutionTaskOutcome.Completed)
        {
            return false;
        }

        if (dependencyTask.Outcome == ExecutionTaskOutcome.Disabled)
        {
            return dependencyTask.Dependencies.Any(nextDependencyId => HasUnsatisfiedDependencyOutsideScope(root, scopeRoot, nextDependencyId));
        }

        return scopeRoot.FindTask(dependencyId) == null;
    }

    /// <summary>
    /// Searches this task and its entire subtree for a task with the given id. Returns null when no match exists beneath
    /// this node. Used by session-level GetTask as the tree-walk replacement for the former dictionary lookup.
    /// </summary>
    internal ExecutionTask? FindTask(ExecutionTaskId taskId)
    {
        if (Id == taskId)
        {
            return this;
        }

        foreach (ExecutionTask child in _children)
        {
            ExecutionTask? found = child.FindTask(taskId);
            if (found != null)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// Collects this task and all descendants into a flat list by walking the tree recursively. The order is pre-order
    /// depth-first so parents appear before their children.
    /// </summary>
    internal IReadOnlyList<ExecutionTask> GetAllTasks()
    {
        List<ExecutionTask> allTasks = new();
        CollectAllTasks(allTasks);
        return allTasks;
    }

    /// <summary>
    /// Recursively collects this task and all descendants into the provided list.
    /// </summary>
    private void CollectAllTasks(List<ExecutionTask> destination)
    {
        destination.Add(this);
        foreach (ExecutionTask child in _children)
        {
            child.CollectAllTasks(destination);
        }
    }

    /// <summary>
    /// Returns this task's id plus every descendant id beneath it in the execution tree.
    /// </summary>
    internal IReadOnlyList<ExecutionTaskId> GetSubtreeIds()
    {
        List<ExecutionTaskId> subtreeIds = new() { Id };
        CollectDescendantIds(subtreeIds);
        return subtreeIds;
    }

    /// <summary>
    /// Recursively collects all descendant task ids beneath this task into the provided collection.
    /// </summary>
    private void CollectDescendantIds(ICollection<ExecutionTaskId> descendantTaskIds)
    {
        foreach (ExecutionTask child in _children)
        {
            descendantTaskIds.Add(child.Id);
            child.CollectDescendantIds(descendantTaskIds);
        }
    }

    /// <summary>
    /// Builds a human-readable task path from the current live parent chain so logs can identify this task by its visible
    /// location in the execution tree instead of only by its generated id.
    /// </summary>
    public string GetDisplayPath()
    {
        List<string> segments = new();
        ExecutionTask? currentTask = this;
        while (currentTask != null)
        {
            segments.Add(currentTask.Title);
            currentTask = currentTask._parent;
        }

        segments.Reverse();
        return string.Join(" > ", segments);
    }

    /// <summary>
    /// Returns whether this task is currently in one of the non-terminal in-progress runtime states.
    /// Enum ordering intentionally keeps every such state strictly between Queued and Completed so callers can classify
    /// in-progress work without learning each individual state name.
    /// </summary>
    public bool IsInProgress => State > ExecutionTaskState.Queued && State < ExecutionTaskState.Completed;

    /// <summary>
    /// Returns whether this task's observed runtime status shows that work has started somewhere in the represented
    /// task subtree. Non-terminal started work uses in-progress lifecycle states, while terminal started work is carried
    /// by completed, failed, cancelled, or interrupted outcomes.
    /// </summary>
    internal bool HasStarted =>
        IsInProgress
        || Outcome is ExecutionTaskOutcome.Completed or ExecutionTaskOutcome.Cancelled or ExecutionTaskOutcome.Interrupted or ExecutionTaskOutcome.Failed;

    /// <summary>
    /// Resolves the timing timestamps that correspond to a lifecycle state transition on this task. Only actual Running
    /// work captures a start time, while completion records only the finish boundary for work that has already started.
    /// Tasks that wait on execution locks or complete without ever running therefore keep a null StartedAt so UI timing
    /// stays at its untouched placeholder until real execution begins.
    /// </summary>
    internal (DateTimeOffset? startedAt, DateTimeOffset? finishedAt) ResolveTaskTiming(ExecutionTaskState state)
    {
        DateTimeOffset? startedAt = StartedAt;
        DateTimeOffset? finishedAt = FinishedAt;
        DateTimeOffset timestamp = DateTimeOffset.Now;

        if (state == ExecutionTaskState.Running && StartedAt == null)
        {
            startedAt = timestamp;
            finishedAt = null;
            return (startedAt, finishedAt);
        }

        if (state == ExecutionTaskState.Completed)
        {
            finishedAt = timestamp;
        }

        return (startedAt, finishedAt);
    }

    /// <summary>
    /// Guards lifecycle transitions so execution state stays monotonic once a task or container subtree has started.
    /// </summary>
    internal void ValidateStateTransition(ExecutionTaskState nextState)
    {
        if (State == ExecutionTaskState.Completed && nextState != ExecutionTaskState.Completed)
        {
            throw new InvalidOperationException($"Task '{Id}' cannot transition from completed execution state back to '{nextState}'.");
        }

        if (IsInProgress && nextState <= ExecutionTaskState.Queued)
        {
            /* Once a task or any descendant in its subtree has started, queued states are no longer legal. Container
               scopes must remain in an active non-queued state until they complete or fail, even if later descendant
               work is only waiting on dependencies, parent readiness, or execution locks. */
            throw new InvalidOperationException($"Task '{Id}' cannot transition from running back to queued state '{nextState}'.");
        }
    }

    /// <summary>
    /// Returns whether this task or any direct child status reports that work has already started in the represented
    /// subtree. Child statuses already roll up their own descendants, so direct-child inspection is sufficient here.
    /// </summary>
    private bool HasStartedSubtree => HasStarted || _children.Any(child => child.HasStarted);

    /// <summary>
    /// Rejects any live graph shape where a disabled parent scope still carries enabled descendant work.
    /// </summary>
    internal void ValidateDisabledSubtreeInvariant()
    {
        if (Enabled)
        {
            return;
        }

        ExecutionTask? enabledChild = _children.FirstOrDefault(child => child.Enabled);
        if (enabledChild != null)
        {
            throw CreateEnabledDescendantUnderDisabledParentException(enabledChild);
        }
    }

    /// <summary>
    /// Creates the invariant violation used when a disabled parent scope is asked to contain enabled descendant work.
    /// </summary>
    private InvalidOperationException CreateEnabledDescendantUnderDisabledParentException(ExecutionTask enabledChild)
    {
        return new InvalidOperationException($"Disabled task '{Title}' cannot contain enabled descendant '{enabledChild.Title}'.");
    }

    /// <summary>
    /// Guards combined observable state so lifecycle and semantic outcome never describe contradictory execution states.
    /// </summary>
    internal void ValidateObservedState(ExecutionTaskState state, ExecutionTaskOutcome? outcome)
    {
        if (!Enabled)
        {
            ValidateDisabledSubtreeInvariant();
            if (state != ExecutionTaskState.Completed || outcome != ExecutionTaskOutcome.Disabled)
            {
                throw new InvalidOperationException($"Disabled task '{Title}' must remain completed with disabled outcome.");
            }
        }

        if (state > ExecutionTaskState.Queued
            && state < ExecutionTaskState.Completed
            && outcome is (ExecutionTaskOutcome.Completed or ExecutionTaskOutcome.Skipped or ExecutionTaskOutcome.Disabled))
        {
            throw new InvalidOperationException($"Task '{Id}' cannot remain in progress while reporting semantic outcome '{outcome}'.");
        }

        if (state <= ExecutionTaskState.Queued && outcome != null)
        {
            throw new InvalidOperationException($"Task '{Id}' cannot remain queued while reporting semantic outcome '{outcome}'.");
        }

        if (state == ExecutionTaskState.Completed && outcome == null)
        {
            throw new InvalidOperationException($"Task '{Id}' cannot complete its execution state without a semantic outcome.");
        }
    }

    /// <summary>
    /// Guards semantic result transitions so only stricter outcomes can replace a previously assigned result.
    /// </summary>
    internal void ValidateOutcomeTransition(ExecutionTaskOutcome? nextOutcome)
    {
        if (Outcome == null || nextOutcome == null || Outcome == nextOutcome)
        {
            return;
        }

        if (CanUpgradeTaskOutcome(Outcome.Value, nextOutcome.Value))
        {
            return;
        }

        throw new InvalidOperationException($"Task '{Id}' cannot change outcome from '{Outcome}' to '{nextOutcome}'.");
    }

    /// <summary>
    /// Defines the small set of semantic result upgrades that remain legal after a task has already been marked with a
    /// weaker doomed outcome.
    /// </summary>
    internal static bool CanUpgradeTaskOutcome(ExecutionTaskOutcome currentOutcome, ExecutionTaskOutcome nextOutcome)
    {
        return (currentOutcome, nextOutcome) switch
        {
            (ExecutionTaskOutcome.Interrupted, ExecutionTaskOutcome.Failed) => true,
            (ExecutionTaskOutcome.Cancelled, ExecutionTaskOutcome.Failed) => true,
            _ => false
        };
    }

    /// <summary>
    /// Guards terminal assignments so untouched-only outcomes cannot be applied after a task or subtree has started real
    /// execution.
    /// </summary>
    internal void ValidateTerminalAssignment(ExecutionTaskOutcome outcome)
    {
        if (outcome == ExecutionTaskOutcome.Completed && HasNonTerminalDescendants())
        {
            throw new InvalidOperationException($"Task '{Title}' ({Id}) cannot complete successfully while it still has non-terminal descendants.");
        }

        if (outcome == ExecutionTaskOutcome.Skipped && HasStartedSubtree)
        {
            throw new InvalidOperationException($"Task '{Title}' ({Id}) cannot be marked skipped after execution has started in its subtree.");
        }

        if (outcome == ExecutionTaskOutcome.Interrupted && !HasStartedSubtree)
        {
            throw new InvalidOperationException($"Task '{Title}' ({Id}) cannot be marked interrupted before execution has started in its subtree.");
        }
    }

    /// <summary>
    /// Returns whether any descendant beneath this task is still pending or running.
    /// </summary>
    internal bool HasNonTerminalDescendants()
    {
        return _children.Any(child => !child.IsTerminal || child.HasNonTerminalDescendants());
    }

    /// <summary>
    /// Skips every unfinished task in this subtree without disturbing tasks that already reached terminal states. Each
    /// skipped task validates its terminal assignment, transitions to completed, propagates to its own descendants, and
    /// raises the task-owned state-changed event so notifications come from the authoritative event surface.
    /// </summary>
    internal void SkipUnfinishedSubtree(ExecutionTaskOutcome skippedOutcome = ExecutionTaskOutcome.Skipped)
    {
        if (State is ExecutionTaskState.Planned or ExecutionTaskState.Queued)
        {
            CompleteWithOutcome(skippedOutcome);
        }

        foreach (ExecutionTask child in _children)
        {
            child.SkipUnfinishedSubtree(skippedOutcome);
        }
    }

    /// <summary>
    /// Skips every unfinished descendant beneath this task by walking each direct child subtree.
    /// </summary>
    internal void SkipUnfinishedDescendants(ExecutionTaskOutcome skippedOutcome = ExecutionTaskOutcome.Skipped)
    {
        foreach (ExecutionTask child in _children)
        {
            child.SkipUnfinishedSubtree(skippedOutcome);
        }
    }

    /// <summary>
    /// Marks one started subtree as interrupted after sibling failure. Started nodes keep their current lifecycle so any
    /// active descendant work can finish unwinding, while untouched nodes become skipped because they never ran.
    /// </summary>
    internal void MarkSubtreeInterrupted()
    {
        if (State != ExecutionTaskState.Completed)
        {
            if (HasStarted)
            {
                /* Started tasks receive an interrupted outcome without forcing lifecycle completion so any active
                   descendant work can finish unwinding naturally. */
                TransitionOutcome(ExecutionTaskOutcome.Interrupted);
            }
            else
            {
                CompleteWithOutcome(ExecutionTaskOutcome.Skipped);
            }
        }

        foreach (ExecutionTask child in _children)
        {
            child.MarkSubtreeInterrupted();
        }
    }

    /// <summary>
    /// Interrupts one sibling subtree after a different sibling has failed. Subtrees that already started work surface as
    /// Interrupted, while untouched subtrees remain Skipped.
    /// </summary>
    internal void InterruptSiblingSubtree(ExecutionTaskId failedSiblingRootId)
    {
        if (HasStartedSubtree)
        {
            MarkSubtreeInterrupted();
            return;
        }

        SkipUnfinishedSubtree(ExecutionTaskOutcome.Skipped);
    }

    /// <summary>
    /// Propagates a terminal outcome to untouched descendants so tasks that never started inherit a completed lifecycle
    /// plus the semantic outcome that explains why they will never run.
    /// </summary>
    internal void PropagateTerminalOutcomeToUntouchedDescendants(ExecutionTaskOutcome outcome)
    {
        /* Descendants that never started inherit a completed lifecycle plus the semantic outcome that explains why they
           will never run. */
        ExecutionTaskOutcome descendantOutcome = outcome switch
        {
            ExecutionTaskOutcome.Skipped => ExecutionTaskOutcome.Skipped,
            ExecutionTaskOutcome.Cancelled => ExecutionTaskOutcome.Skipped,
            ExecutionTaskOutcome.Interrupted => ExecutionTaskOutcome.Skipped,
            ExecutionTaskOutcome.Failed => ExecutionTaskOutcome.Skipped,
            _ => default
        };

        if (descendantOutcome == default)
        {
            return;
        }

        SkipUnfinishedDescendants(descendantOutcome);
    }

    /// <summary>
    /// Completes this task's lifecycle and assigns its semantic outcome, then propagates to untouched descendants.
    /// Ancestor refresh is handled by the session-level caller since it requires cross-branch coordination.
    /// </summary>
    internal void CompleteWithOutcome(ExecutionTaskOutcome outcome)
    {
        ValidateTerminalAssignment(outcome);
        TransitionStatus(ExecutionTaskState.Completed, outcome);
        PropagateTerminalOutcomeToUntouchedDescendants(outcome);
    }

    /// <summary>
    /// Completes this task's lifecycle while preserving any previously assigned doomed outcome (failed, cancelled, or
    /// interrupted) that was recorded while descendant work was still unwinding. When no doomed outcome exists, the
    /// provided success outcome is used instead.
    /// </summary>
    internal void CompleteLifecycle(ExecutionTaskOutcome successOutcome = ExecutionTaskOutcome.Completed)
    {
        ExecutionTaskOutcome finalOutcome = Outcome is ExecutionTaskOutcome.Failed or ExecutionTaskOutcome.Cancelled or ExecutionTaskOutcome.Interrupted
            ? Outcome.Value
            : successOutcome;
        CompleteWithOutcome(finalOutcome);
    }

    /// <summary>
    /// Marks this task as semantically interrupted without forcing lifecycle completion, so any active descendant work
    /// can finish unwinding naturally. Ancestor refresh is handled by the session-level caller.
    /// </summary>
    internal void Interrupt()
    {
        if (State == ExecutionTaskState.Completed)
        {
            throw new InvalidOperationException($"Task '{Id}' cannot be interrupted after it already completed.");
        }

        if (!HasStarted)
        {
            throw new InvalidOperationException($"Task '{Id}' cannot be interrupted before execution has started.");
        }

        TransitionOutcome(ExecutionTaskOutcome.Interrupted);
    }

    /// <summary>
    /// Validates and applies a lifecycle state transition on this task. Returns false when the transition is a no-op
    /// because the task already has the requested state.
    /// </summary>
    internal bool TransitionState(ExecutionTaskState state)
    {
        if (State == state)
        {
            return false;
        }

        ValidateStateTransition(state);
        ValidateObservedState(state, Outcome);
        (DateTimeOffset? startedAt, DateTimeOffset? finishedAt) = ResolveTaskTiming(state);
        ApplyRuntimeState(state, Outcome, startedAt, finishedAt);
        return true;
    }

    /// <summary>
    /// Validates and applies a semantic outcome transition on this task. Returns false when the transition is a no-op.
    /// </summary>
    internal bool TransitionOutcome(ExecutionTaskOutcome? outcome)
    {
        if (Outcome == outcome)
        {
            return false;
        }

        ValidateOutcomeTransition(outcome);
        ValidateObservedState(State, outcome);
        ApplyRuntimeState(State, outcome, StartedAt, FinishedAt);
        return true;
    }

    /// <summary>
    /// Validates and applies a combined lifecycle state and semantic outcome transition as a single atomic status update so
    /// observers never see torn state between lifecycle and outcome fields. Returns false when the transition is a no-op.
    /// </summary>
    internal bool TransitionStatus(ExecutionTaskState state, ExecutionTaskOutcome? outcome)
    {
        if (State == state && Outcome == outcome)
        {
            return false;
        }

        ValidateStateTransition(state);
        ValidateOutcomeTransition(outcome);
        ValidateObservedState(state, outcome);
        (DateTimeOffset? startedAt, DateTimeOffset? finishedAt) = ResolveTaskTiming(state);
        ApplyRuntimeState(state, outcome, startedAt, finishedAt);
        return true;
    }

}
