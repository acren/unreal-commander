using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LocalAutomation.Core;
using Microsoft.Extensions.Logging;

namespace LocalAutomation.Runtime;

/// <summary>
/// Executes one live execution session graph. The initial plan only seeds the session; after execution begins the
/// scheduler always reads tasks, dependencies, and task states from the current session so runtime graph growth remains
/// part of the same run instead of spawning detached child schedulers.
/// </summary>
public sealed class ExecutionPlanScheduler
{
    private enum SchedulerStopReason
    {
        None,
        UserCancelled,
        InterruptedByTerminalOutcome
    }

    private readonly ILogger _logger;
    private readonly ExecutionSession _session;
    // Downstream-work scoring stays separate from orchestration so scheduler ordering and lock admission share one policy module.
    private readonly DownstreamWorkScorer _downstreamWorkScorer;
    private readonly object _workSignalSyncRoot = new();
    private readonly object _executionCancellationSyncRoot = new();
    // Task-scope locks are held by the task that declared them; behavior comes from the owner's body status.
    private readonly Dictionary<ExecutionTaskId, ActiveExecutionLockScope> _activeExecutionLockScopes = new();
    private TaskCompletionSource<bool> _workAvailableSignal = CreateWorkAvailableSignal();
    private CancellationTokenSource? _schedulerCancellationSource;
    private CancellationToken _executionCancellationToken;
    private SchedulerStopReason _stopReason;
    private bool _encounteredFailure;
    // Feeds the latency telemetry between one handled completion and the next scheduling pass or task start.
    private (ExecutionTaskId TaskId, DateTime HandledAtUtc)? _lastCompletion;

    /// <summary>
    /// Creates a scheduler that routes task-state updates through the provided logger/session pair.
    /// </summary>
    public ExecutionPlanScheduler(ILogger logger, ExecutionSession? session = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _downstreamWorkScorer = new DownstreamWorkScorer(_session);
    }

    /// <summary>
    /// Executes the current live session until all runnable work reaches a terminal state.
    /// </summary>
    public async Task<OperationResult> ExecuteAsync(CancellationToken cancellationToken)
    {
        using CancellationTokenSource schedulerCancellationSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _schedulerCancellationSource = schedulerCancellationSource;
        _executionCancellationToken = schedulerCancellationSource.Token;
        // A lock-table or live-graph change may make waiting or new work startable.
        ExecutionLocks.Changed += SignalWorkAvailable;
        _session.TaskGraphChanged += SignalWorkAvailable;
        _session.TaskStateChanged += HandleSessionTaskChanged;
        try
        {
            while (true)
            {
                ResetWorkAvailableSignalIfCompleted();

                if (_executionCancellationToken.IsCancellationRequested)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        ApplyStopReason(SchedulerStopReason.UserCancelled);
                    }

                    CancelOutstandingTasks(_stopReason);
                    break;
                }

                bool handledCompletedTasks = await DrainCompletedRunningTasksAsync().ConfigureAwait(false);
                bool startedAny = StartReadyItems(_executionCancellationToken);
                handledCompletedTasks |= await DrainCompletedRunningTasksAsync().ConfigureAwait(false);
                IReadOnlyList<ExecutionTaskId> incompleteTaskIds = _session.GetIncompleteSchedulableTaskIds();
                if (incompleteTaskIds.Count == 0)
                {
                    break;
                }

                Task<OperationResult>[] runningTasksSnapshot = GetActiveExecutionTasksSnapshot();

                if (runningTasksSnapshot.Length == 0)
                {
                    if (HasTasksWaitingForExecutionLocks())
                    {
                        Task cancellationTask = Task.Delay(Timeout.InfiniteTimeSpan, _executionCancellationToken);
                        await Task.WhenAny(GetWorkAvailableSignalTask(), cancellationTask).ConfigureAwait(false);
                        continue;
                    }

                    if (!startedAny && !handledCompletedTasks)
                    {
                        /* This is the scheduler's dead-end branch. Log the exact incomplete task ids so the next run shows
                           whether work is stranded behind a non-running parent scope or missing dependency. */
                        _logger.LogWarning(
                            "Scheduler found no active running tasks and no new work to start. Marking incomplete executable tasks as unsatisfied: [{IncompleteTaskIds}]",
                            string.Join(", ", incompleteTaskIds));
                        MarkUnsatisfiedTasks(incompleteTaskIds);
                        _encounteredFailure = true;
                        break;
                    }

                    continue;
                }

                Task workAvailableTask = GetWorkAvailableSignalTask();
                Task completedTrigger = await Task.WhenAny(runningTasksSnapshot.Cast<Task>().Append(workAvailableTask)).ConfigureAwait(false);
                if (ReferenceEquals(completedTrigger, workAvailableTask))
                {
                    continue;
                }

                await HandleCompletedTaskAsync((Task<OperationResult>)completedTrigger).ConfigureAwait(false);
            }
        }
        finally
        {
            ReleaseAllActiveExecutionLockScopes();
            ExecutionLocks.Changed -= SignalWorkAvailable;
            _session.TaskGraphChanged -= SignalWorkAvailable;
            _session.TaskStateChanged -= HandleSessionTaskChanged;
            lock (_executionCancellationSyncRoot)
            {
                _schedulerCancellationSource = null;
                _executionCancellationToken = default;
            }
        }

        return BuildSessionResult();
    }

    /// <summary>
    /// Processes every running task that has already completed so visible task state is published promptly instead of
    /// waiting for one completion per outer scheduler loop iteration.
    /// </summary>
    private async Task<bool> DrainCompletedRunningTasksAsync()
    {
        bool handledAny = false;
        while (true)
        {
            Task<OperationResult>[] completedTasks = GetActiveExecutionTasksSnapshot()
                .Where(task => task.IsCompleted)
                .ToArray();
            if (completedTasks.Length == 0)
            {
                return handledAny;
            }

            foreach (Task<OperationResult> completedTask in completedTasks)
            {
                await HandleCompletedTaskAsync(completedTask).ConfigureAwait(false);
                handledAny = true;
            }
        }
    }

    /// <summary>
    /// Waits for one set of newly inserted child tasks. The scheduler itself stays purely dependency-driven; the wait is
    /// satisfied by ordinary task completion in the live session graph rather than by a special child-pump scheduler mode.
    /// </summary>
    internal async Task<OperationResult> WaitForInsertedChildTasksAsync(Operation operation, ExecutionTaskContext parentContext, ChildTaskMergeResult mergeResult)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(parentContext);
        ArgumentNullException.ThrowIfNull(mergeResult);
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionPlanScheduler.WaitForInsertedChildTasks")
            .SetTag("parent.task.id", parentContext.TaskId.Value)
            .SetTag("child.operation", operation.OperationName)
            .SetTag("inserted.task.count", mergeResult.InsertedTaskIds.Count)
            .SetTag("inserted.root.id", mergeResult.RootTask.Id.Value)
            .SetTag("inserted.root.title", mergeResult.RootTask.Title);

        _logger.LogDebug(
            "Waiting for child operation '{ChildOperation}' inserted root '{InsertedRootTitle}' ({InsertedRootId}) beneath task '{ParentTaskId}'. Inserted task ids=[{InsertedTaskIds}]",
            operation.OperationName,
            mergeResult.RootTask.Title,
            mergeResult.RootTask.Id,
            parentContext.TaskId,
            string.Join(", ", mergeResult.InsertedTaskIds));

        if (mergeResult.InsertedTaskIds.Count == 0)
        {
            _logger.LogWarning(
                "Child operation '{ChildOperation}' produced no inserted tasks beneath task '{ParentTaskId}'.",
                operation.OperationName,
                parentContext.TaskId);
            return OperationResult.Succeeded();
        }

        using (PerformanceActivityScope waitActivity = PerformanceTelemetry.StartActivity("ExecutionPlanScheduler.WaitForInsertedChildTasks.Wait"))
        {
            waitActivity.SetTag("parent.task.id", parentContext.TaskId.Value)
                .SetTag("inserted.root.id", mergeResult.RootTask.Id.Value)
                .SetTag("inserted.task.count", mergeResult.InsertedTaskIds.Count);

            /* The child-operation wait boundary decides whether the parent body stays alive. Log both entry and exit so
               the next launch log can distinguish a real wait from an immediate return or cancellation. */
            _logger.LogDebug(
                "Starting inserted-task wait for child operation '{ChildOperation}'. Non-terminal task ids at wait start=[{NonTerminalTaskIds}]",
                operation.OperationName,
                string.Join(", ", GetNonTerminalTaskIds(mergeResult.InsertedTaskIds)));

            try
            {
                await _session.WaitForTaskCompletionAsync(mergeResult.InsertedTaskIds, parentContext.CancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning(
                    "Inserted-task wait for child operation '{ChildOperation}' was cancelled. Remaining non-terminal task ids=[{RemainingTaskIds}]",
                    operation.OperationName,
                    string.Join(", ", GetNonTerminalTaskIds(mergeResult.InsertedTaskIds)));
                throw;
            }
        }

        IReadOnlyList<ExecutionTaskId> nonTerminalInsertedTaskIds = GetNonTerminalTaskIds(mergeResult.InsertedTaskIds);
        if (nonTerminalInsertedTaskIds.Count > 0)
        {
            _logger.LogError(
                "Child operation '{ChildOperation}' wait returned before inserted tasks reached terminal state. Non-terminal ids=[{NonTerminalTaskIds}]",
                operation.OperationName,
                string.Join(", ", nonTerminalInsertedTaskIds));
            throw new InvalidOperationException($"Child operation '{operation.OperationName}' returned before all inserted tasks reached terminal state.");
        }

        OperationResult result = BuildChildOperationResult(mergeResult.InsertedTaskIds);
        activity.SetTag("result.outcome", result.Outcome.ToString())
            .SetTag("result.success", result.Success);
        _logger.LogDebug(
            "Finished inserted-task wait for child operation '{ChildOperation}'. Outcome='{Outcome}'.",
            operation.OperationName,
            result.Outcome);
        return result;
    }

    /// <summary>
    /// Returns the supplied tasks that have not reached a terminal state.
    /// </summary>
    private IReadOnlyList<ExecutionTaskId> GetNonTerminalTaskIds(IEnumerable<ExecutionTaskId> taskIds)
    {
        return taskIds.Where(taskId => !_session.IsTaskTerminal(taskId)).ToList();
    }

    /// <summary>
    /// Signals the scheduler when task-state changes may unblock downstream work without requiring a task completion to be
    /// the only wake-up source.
    /// </summary>
    private void HandleSessionTaskChanged(ExecutionTaskId taskId, ExecutionTaskState state, ExecutionTaskOutcome? outcome)
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionPlanScheduler.HandleSessionTaskChanged")
            .SetTag("task.id", taskId.Value)
            .SetTag("task.state", state.ToString())
            .SetTag("task.outcome", outcome?.ToString() ?? string.Empty);
        if (state == ExecutionTaskState.Completed || outcome != null)
        {
            ExecutionLocks.UnregisterWaiter(taskId);
            ReleaseExecutionLockScopeIfComplete(taskId);
        }

        NormalizeRunningTaskTerminalOutcome(taskId, state, outcome);

        /* Running tasks only stop promptly when their shared execution token is cancelled. Session state alone is not
           enough because process-backed work observes cancellation through the task context token, so any externally
           forced terminal state must trigger the same cancellation path that user cancellation uses. */
        bool shouldCancelExecution = ShouldCancelExecutionForTerminalOutcome(taskId, state, outcome);
        activity.SetTag("execution.cancel.requested", shouldCancelExecution);
        if (shouldCancelExecution)
        {
            ApplyStopReason(ResolveStopReason(outcome));
            RequestExecutionCancellation();

            /* Forced terminal states should also immediately close out untouched queued work so the scheduler does not
               attempt to keep scheduling siblings while already-running tasks are unwinding. */
            CancelOutstandingTasks(_stopReason, preserveRunningTerminalOutcomes: true);
        }

        SignalWorkAvailable();
    }

    /// <summary>
    /// Acquires every task-scope lock required before the concrete task body starts. One atomic acquisition covers the
    /// owner chain so ancestor reservations and body locks cannot be granted in a deadlocking partial order.
    /// </summary>
    private bool TryAcquireExecutionLocksForStart(ExecutionTask visibleTask, ExecutionTask executingTask, DownstreamWorkScore downstreamWork)
    {
        IReadOnlyList<PendingExecutionLockScope> pendingScopes = GetPendingExecutionLockScopes(executingTask);
        if (pendingScopes.Count == 0)
        {
            return true;
        }

        int priority = downstreamWork.Count;
        ILogger executingTaskLogger = CreateTaskLogger(executingTask.Id);
        if (!ExecutionLocks.TryAcquireOrWait(visibleTask.Id, pendingScopes, priority, out IReadOnlyList<IDisposable> acquiredHandles))
        {
            LogDownstreamWorkEvidence(executingTaskLogger, visibleTask, executingTask, downstreamWork, granted: false);
            MarkTaskWaitingForExecutionLocks(visibleTask, executingTask, pendingScopes.SelectMany(scope => scope.Locks).ToList(), priority);
            return false;
        }

        /* Emit one debug-level evidence summary per admission decision so real execution logs can show exactly which
           downstream tasks produced the computed priority without duplicating that large payload once per owner scope. */
        LogDownstreamWorkEvidence(executingTaskLogger, visibleTask, executingTask, downstreamWork, granted: true);
        for (int index = 0; index < pendingScopes.Count; index += 1)
        {
            PendingExecutionLockScope pendingScope = pendingScopes[index];
            ILogger taskLogger = CreateTaskLogger(pendingScope.Owner.Id);
            string lockSummary = string.Join(", ", pendingScope.Locks.Select(executionLock => executionLock.Key));
            string modeName = DescribeLockBehavior(pendingScope.BodyStatusOnGrant);
            taskLogger.LogInformation(
                "Acquired {ExecutionLockMode}: {ExecutionLocks} (priority {DownstreamWorkPriority})",
                modeName,
                lockSummary,
                priority);
            _activeExecutionLockScopes.Add(
                pendingScope.Owner.Id,
                new ActiveExecutionLockScope(
                    pendingScope.Locks.Select(executionLock => executionLock.Key).ToList(),
                    new LoggedExecutionLockHandle(acquiredHandles[index], taskLogger, lockSummary, modeName)));
        }

        return true;
    }

    /// <summary>
    /// Builds the ordered list of lock scopes that must be active before the supplied task body can run. Ancestor owners
    /// contribute reservation behavior when their body status allows descendant work; the concrete executable task body
    /// contributes active ownership.
    /// </summary>
    private IReadOnlyList<PendingExecutionLockScope> GetPendingExecutionLockScopes(ExecutionTask executingTask)
    {
        HashSet<string> reservationKeys = new(StringComparer.Ordinal);
        List<PendingExecutionLockScope> pendingScopes = new();
        /* Walk from the root down to the executable task. The chain includes the executable task itself so body locks and
           container reservations use one admission path. */
        foreach (ExecutionTask owner in executingTask.SelfAndAncestors().Reverse())
        {
            if (_activeExecutionLockScopes.TryGetValue(owner.Id, out ActiveExecutionLockScope? activeScope))
            {
                if (ExecutionLocks.HasReservationBehavior(owner.BodyStatus))
                {
                    reservationKeys.UnionWith(activeScope.Keys);
                }

                continue;
            }

            ExecutionTaskBodyStatus bodyStatusOnGrant = GetBodyStatusForLockAdmission(owner, executingTask);
            if (bodyStatusOnGrant == ExecutionTaskBodyStatus.NotExecuting)
            {
                continue;
            }

            IReadOnlyList<ExecutionLock> ownerLocks = ResolveExecutionScopeLocks(owner);
            if (ownerLocks.Count == 0)
            {
                continue;
            }

            if (ExecutionLocks.HasReservationBehavior(bodyStatusOnGrant))
            {
                reservationKeys.UnionWith(ownerLocks.Select(executionLock => executionLock.Key));
            }
            else if (reservationKeys.Count > 0)
            {
                EnsureLockClosureCovered(ownerLocks.Select(executionLock => executionLock.Key), reservationKeys);
            }

            pendingScopes.Add(new PendingExecutionLockScope(owner, ownerLocks, bodyStatusOnGrant));
        }

        return pendingScopes;
    }

    /// <summary>
    /// Resolves the execution locks that one task scope declares.
    /// </summary>
    private IReadOnlyList<ExecutionLock> ResolveExecutionScopeLocks(ExecutionTask task)
    {
        ExecutionTaskRuntimeServices runtime = new(_session, this);
        return task.GetExecutionScopeLocks(new ExecutionParameterContext(task.Id, task.Title, CreateTaskLogger(task.Id), _executionCancellationToken, task.Operation, runtime));
    }

    /// <summary>
    /// Returns the body status a newly granted scope will have when the scheduler admits the next executable task.
    /// </summary>
    private static ExecutionTaskBodyStatus GetBodyStatusForLockAdmission(ExecutionTask owner, ExecutionTask executingTask)
    {
        if (owner.Id == executingTask.Id && owner.HasAuthoredBody)
        {
            return ExecutionTaskBodyStatus.Executing;
        }

        return owner.BodyStatus;
    }

    /// <summary>
    /// Formats the lock behavior that follows from a task body status for concise task logs.
    /// </summary>
    private static string DescribeLockBehavior(ExecutionTaskBodyStatus bodyStatus)
    {
        return ExecutionLocks.HasReservationBehavior(bodyStatus) ? "execution lock reservation(s)" : "active execution lock(s)";
    }

    /// <summary>
    /// Validates inserted child work before the owning task enters its task-owned child-wait lifecycle. The declared
    /// reservation set of a running parent must cover every lock key that the inserted tasks may need.
    /// </summary>
    internal void ValidateInsertedChildLockClosure(ExecutionTaskContext parentContext, ChildTaskMergeResult mergeResult)
    {
        ArgumentNullException.ThrowIfNull(parentContext);
        ArgumentNullException.ThrowIfNull(mergeResult);
        // Resolve every child declaration first so a broken one fails here, before any inserted task can enter lock wait.
        List<string> childLockClosure = mergeResult.Descendants
            .SelectMany(task => ResolveExecutionScopeLocks(task))
            .Select(executionLock => executionLock.Key)
            .ToList();
        ExecutionTask parentTask = _session.GetTask(parentContext.TaskId);
        if (!parentTask.HasAuthoredBody
            || !_activeExecutionLockScopes.TryGetValue(parentTask.Id, out ActiveExecutionLockScope? parentScope)
            || parentScope.Keys.Count == 0)
        {
            return;
        }

        HashSet<string> coveredKeys = new(parentScope.Keys, StringComparer.Ordinal);
        foreach (ExecutionTask ancestor in parentTask.SelfAndAncestors().Skip(1))
        {
            if (_activeExecutionLockScopes.TryGetValue(ancestor.Id, out ActiveExecutionLockScope? ancestorScope) && ExecutionLocks.HasReservationBehavior(ancestor.BodyStatus))
            {
                coveredKeys.UnionWith(ancestorScope.Keys);
            }
        }

        EnsureLockClosureCovered(childLockClosure, coveredKeys);
    }

    /// <summary>
    /// Fails fast when child work can need a lock key that is not covered by the active transaction reservation set.
    /// </summary>
    private static void EnsureLockClosureCovered(IEnumerable<string> childLockClosure, ISet<string> coveredKeys)
    {
        List<string> missingKeys = childLockClosure
            .Where(key => !coveredKeys.Contains(key))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();
        if (missingKeys.Count > 0)
        {
            throw new InvalidOperationException($"Incomplete child execution-lock closure. Parent task must declare child lock key(s): {string.Join(", ", missingKeys)}.");
        }
    }

    /// <summary>
    /// Releases a task-scope lock when the owner body or bodyless subtree reaches the lifecycle boundary for that claim.
    /// </summary>
    private void ReleaseExecutionLockScopeIfComplete(ExecutionTaskId taskId)
    {
        if (!_activeExecutionLockScopes.TryGetValue(taskId, out ActiveExecutionLockScope? activeScope))
        {
            return;
        }

        ExecutionTask ownerTask = _session.GetTask(taskId);
        if (ownerTask.HasAuthoredBody)
        {
            if (ownerTask.BodyStatus != ExecutionTaskBodyStatus.NotExecuting)
            {
                return;
            }
        }
        else if (ownerTask.HasActiveExecutionInSubtree)
        {
            return;
        }

        _activeExecutionLockScopes.Remove(taskId);
        activeScope.Handle.Dispose();
    }

    /// <summary>
    /// Releases every still-held task-scope lock during scheduler teardown so fatal errors cannot leave process-wide lock
    /// keys stranded for later sessions.
    /// </summary>
    private void ReleaseAllActiveExecutionLockScopes()
    {
        foreach (ActiveExecutionLockScope activeScope in _activeExecutionLockScopes.Values.ToList())
        {
            activeScope.Handle.Dispose();
        }

        _activeExecutionLockScopes.Clear();
    }

    /// <summary>
    /// Starts every ready session task. Ordering is entirely dependency-driven, so the scheduler no longer needs a
    /// separate parent-pump mode or semantic worker-capacity gate.
    /// </summary>
    private bool StartReadyItems(CancellationToken cancellationToken)
    {
        bool startedAny = false;
        int startedCount = 0;
        int passCount = 0;
        using PerformanceActivityScope readyActivity = PerformanceTelemetry.StartActivity("ExecutionPlanScheduler.StartReadyItems")
            .SetTag("running.count", _session.Tasks.Count(task => task.HasActiveExecution))
            .SetTag("queued.count", _session.Tasks.Count(task => task.State == ExecutionTaskState.Queued))
            .SetTag("lock_wait.count", _session.Tasks.Count(task => task.State == ExecutionTaskState.AwaitingLock));
        if (_lastCompletion is { } completionBeforePass)
        {
            readyActivity.SetTag("completed.task.id", completionBeforePass.TaskId.Value)
                .SetTag("completion_to_ready_ms", (DateTime.UtcNow - completionBeforePass.HandledAtUtc).TotalMilliseconds.ToString("0"));
        }

        while (true)
        {
            passCount += 1;
            bool startedThisPass = false;
            IReadOnlyList<ExecutionTask> readyTasks = OrderReadyTasksByDownstreamWork(_session.GetSchedulerReadyTasks());
            if (passCount == 1)
            {
                readyActivity.SetTag("ready.count", readyTasks.Count);
            }

            if (readyTasks.Count == 0)
            {
                break;
            }

            foreach (ExecutionTask task in readyTasks)
            {
                if (task.HasActiveExecution)
                {
                    continue;
                }

                using PerformanceActivityScope startActivity = PerformanceTelemetry.StartActivity("ExecutionPlanScheduler.StartTask")
                    .SetTag("task.id", task.Id.Value)
                    .SetTag("task.title", task.Title);
                if (_lastCompletion is { } completionBeforeStart)
                {
                    startActivity.SetTag("previous.task.id", completionBeforeStart.TaskId.Value)
                        .SetTag("completion_to_start_ms", (DateTime.UtcNow - completionBeforeStart.HandledAtUtc).TotalMilliseconds.ToString("0"));
                }

                if (task.Outcome != null)
                {
                    throw new InvalidOperationException($"Task '{task.Id}' cannot start execution while it already has semantic outcome '{task.Outcome}'.");
                }

                ExecutionTask? nextStartTask = task.TryGetNextStartableTask();
                if (nextStartTask == null)
                {
                    continue;
                }

                // Lock admission reuses the same downstream-work score as ready-branch ordering.
                DownstreamWorkScore downstreamWork = _downstreamWorkScorer.Evaluate(nextStartTask);
                if (!TryAcquireExecutionLocksForStart(task, nextStartTask, downstreamWork))
                {
                    continue;
                }

                _session.StartTaskAsync(
                    task.Id,
                    CreateTaskLogger,
                    cancellationToken,
                    this,
                    (startedTask, executeAsync) =>
                    {
                        TaskCompletionSource<OperationResult> completionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        startedTask.AttachActiveExecution(completionSource.Task);

                        _logger.LogDebug(
                            "Dispatching task '{TaskPath}' ({TaskId}) to worker execution.",
                            _session.GetTaskDisplayPath(startedTask.Id),
                            startedTask.Id);
                        StartTaskExecutionAsync(startedTask, executeAsync, completionSource);
                        return completionSource.Task;
                    },
                    executionLocksAdmitted: true);

                startedAny = true;
                startedThisPass = true;
                startedCount += 1;
            }

            /* A pass that found structurally ready work but could not start any of it means every candidate is blocked on
               execution locks. The scheduler must yield here and wait for running work to complete instead of spinning. */
            if (!startedThisPass)
            {
                break;
            }
        }

        readyActivity.SetTag("started.count", startedCount);
        readyActivity.SetTag("pass.count", passCount);
        return startedAny;
    }

    /// <summary>
    /// Publishes the explicit lock-wait state for a task that is ready but cannot yet receive its global lock grant,
    /// including the current downstream-work score used for lock arbitration.
    /// </summary>
    private void MarkTaskWaitingForExecutionLocks(ExecutionTask visibleTask, ExecutionTask executingTask, IReadOnlyList<ExecutionLock> executionLocks, int priority)
    {
        if (visibleTask.State == ExecutionTaskState.AwaitingLock)
        {
            return;
        }

        ILogger taskLogger = CreateTaskLogger(executingTask.Id);
        string lockSummary = string.Join(", ", executionLocks.Select(executionLock => executionLock.Key));
        taskLogger.LogDebug(
            "Waiting for execution lock(s) for task '{TaskTitle}' (priority {DownstreamWorkPriority}): {ExecutionLocks}",
            executingTask.Title,
            priority,
            lockSummary);
        SetState(visibleTask.Id, ExecutionTaskState.AwaitingLock);
    }

    /// <summary>
    /// Orders every ready branch by how much unfinished downstream work it can unlock after the next runnable task in that
    /// branch starts and completes. Ties keep the scheduler's original ready order for determinism.
    /// </summary>
    private IReadOnlyList<ExecutionTask> OrderReadyTasksByDownstreamWork(IReadOnlyList<ExecutionTask> readyTasks)
    {
        ArgumentNullException.ThrowIfNull(readyTasks);
        /* Ready-branch ordering and lock admission use the same scorer so wait/grant policy stays consistent. The sort is
           stable, so it needs no explicit tie-breaker. */
        return readyTasks
            .DistinctBy(task => task.Id)
            .Select(task => (Task: task, NextStartTask: task.TryGetNextStartableTask()))
            .Where(item => item.NextStartTask is { HasActiveExecution: false })
            .OrderByDescending(item => _downstreamWorkScorer.Evaluate(item.NextStartTask!).Count)
            .Select(item => item.Task)
            .ToList();
    }

    /// <summary>
    /// Logs the exact counted downstream task set only when trace logging is enabled so wait/grant evidence stays
    /// available for deep scheduler diagnosis without crowding the default debug view.
    /// </summary>
    private void LogDownstreamWorkEvidence(ILogger taskLogger, ExecutionTask visibleTask, ExecutionTask executingTask, DownstreamWorkScore downstreamWork, bool granted)
    {
        if (!taskLogger.IsEnabled(LogLevel.Trace))
        {
            return;
        }

        IReadOnlyList<ExecutionTask> countedTasks = downstreamWork.CountedTaskIds
            .Select(taskId => _session.GetTask(taskId))
            .OrderBy(task => task.Title, StringComparer.Ordinal)
            .ThenBy(task => task.Id.Value, StringComparer.Ordinal)
            .ToList();
        taskLogger.LogTrace(
            "Execution lock {Decision} after downstream-work scoring. Branch='{VisibleTaskTitle}' Executable='{ExecutingTaskTitle}' Priority={DownstreamWorkPriority} Counted=[{CountedDownstreamTasks}]",
            granted ? "granted" : "deferred",
            visibleTask.Title,
            executingTask.Title,
            downstreamWork.Count,
            string.Join("; ", countedTasks.Select(task => $"{task.Title} ({task.Id.Value})")));
    }

    /// <summary>
    /// Tracks one granted task-scope lock so the scheduler can release the exact grant at the owner lifecycle boundary.
    /// </summary>
    private sealed record ActiveExecutionLockScope(IReadOnlyList<string> Keys, IDisposable Handle);

    private sealed class LoggedExecutionLockHandle(IDisposable inner, ILogger logger, string summary, string modeName) : IDisposable
    {
        /// <summary>
        /// Releases the global execution-lock grant and records the matching release event in the owning task log.
        /// </summary>
        public void Dispose()
        {
            inner.Dispose();
            logger.LogInformation("Released {ExecutionLockMode}: {ExecutionLocks}", modeName, summary);
        }
    }

    /// <summary>
    /// Processes one completed task and updates live session state based on the task outcome.
    /// </summary>
    private async Task HandleCompletedTaskAsync(Task<OperationResult> completedTask)
    {
        ExecutionTask completedExecutionTask = _session.Tasks.FirstOrDefault(task => ReferenceEquals(task.ActiveExecutionTask, completedTask))
            ?? throw new InvalidOperationException("Scheduler received completion for a task that is not attached to any live execution task.");
        ExecutionTaskId completedTaskId = completedExecutionTask.Id;
        completedExecutionTask.ClearActiveExecution(completedTask);

        using PerformanceActivityScope completionActivity = PerformanceTelemetry.StartActivity("ExecutionPlanScheduler.HandleCompletedTask")
            .SetTag("task.id", completedTaskId.Value);

        /* Separate task-body failures from runtime state-application failures. If the completed task returned normally
           but applying its result violates a task-state invariant, that indicates a framework bug and should surface
           directly instead of being converted into a synthetic task failure on an already-completed task. */
        OperationResult result;
        try
        {
            result = await completedTask.ConfigureAwait(false);
            completionActivity.SetTag("task.outcome", result.Outcome.ToString());
        }
        catch (OperationCanceledException)
        {
            ApplyCancelledTaskCompletion(completedTaskId);
            _lastCompletion = (completedTaskId, DateTime.UtcNow);
            return;
        }
        catch (Exception ex)
        {
            completionActivity.SetTag("task.outcome", "Exception")
                .SetTag("exception.type", ex.GetBaseException().GetType().FullName ?? ex.GetBaseException().GetType().Name)
                .SetTag("exception.message", ex.GetBaseException().Message);
            ApplyTaskCompletionFailure(completedTaskId, ex);
            _lastCompletion = (completedTaskId, DateTime.UtcNow);
            return;
        }

        ApplyTaskCompletionResult(completedTaskId, result);
        _lastCompletion = (completedTaskId, DateTime.UtcNow);
    }

    /// <summary>
    /// Applies the semantic result returned by one completed task to the live session and shared scheduler stop
    /// state.
    /// </summary>
    private void ApplyTaskCompletionResult(ExecutionTaskId taskId, OperationResult result)
    {
        if (result.Outcome == ExecutionTaskOutcome.Completed)
        {
            _session.CompleteTaskLifecycle(taskId, ExecutionTaskOutcome.Completed);
            return;
        }

        if (result.Outcome == ExecutionTaskOutcome.Cancelled)
        {
            ApplyCancelledTaskCompletion(taskId);
            return;
        }

        if (result.Outcome == ExecutionTaskOutcome.Interrupted)
        {
            ApplyStopReason(SchedulerStopReason.InterruptedByTerminalOutcome);
            _session.InterruptTask(taskId);
            return;
        }

        _encounteredFailure = true;
        _session.FailScopeFromTask(taskId);
    }

    /// <summary>
    /// Applies the scheduler-wide cancellation or interruption policy to one completed task and all collateral runnable
    /// work.
    /// </summary>
    private void ApplyCancelledTaskCompletion(ExecutionTaskId taskId)
    {
        SchedulerStopReason stopReason = ResolveStopReasonOrDefault(SchedulerStopReason.UserCancelled);
        ApplyStopReason(stopReason);
        CompleteTaskWithStopOutcome(taskId, stopReason);
        CancelOutstandingTasks(stopReason);
    }

    /// <summary>
    /// Records a task exception in the task log and then fails the owning task scope with the most useful failure
    /// reason.
    /// </summary>
    private void ApplyTaskCompletionFailure(ExecutionTaskId taskId, Exception ex)
    {
        ExecutionTask failedTask = _session.GetTask(taskId);
        ILogger taskLogger = CreateTaskLogger(taskId);

        /* Task exceptions need to land in the task log with the full exception payload so the UI can surface the
           actual failure instead of only the scheduler's generic failure summary. */
        taskLogger.LogError(ex, "Execution task '{TaskTitle}' failed.", failedTask.Title);

        _encounteredFailure = true;
        _session.FailScopeFromTask(taskId);
    }

    /// <summary>
    /// Marks every remaining pending task as unsatisfied when no further work can be started.
    /// </summary>
    private void MarkUnsatisfiedTasks(IEnumerable<ExecutionTaskId> taskIds)
    {
        foreach (ExecutionTaskId taskId in taskIds)
        {
            ExecutionTaskState currentState = _session.GetTask(taskId).State;
            if (currentState == ExecutionTaskState.Completed)
            {
                continue;
            }

            _logger.LogWarning(
                "Marking task '{TaskPath}' ({TaskId}) unsatisfied.",
                _session.GetTaskDisplayPath(taskId),
                taskId);
            ExecutionLocks.UnregisterWaiter(taskId);
            _session.CompleteTaskWithOutcome(taskId, ExecutionTaskOutcome.Skipped);
        }
    }

    /// <summary>
    /// Marks all remaining runnable tasks after a global cancellation request.
    /// </summary>
    private void CancelOutstandingTasks(SchedulerStopReason stopReason, bool preserveRunningTerminalOutcomes = false)
    {
        foreach (ExecutionTask task in _session.Tasks)
        {
            ExecutionLocks.UnregisterWaiter(task.Id);
        }

        _session.CancelOutstandingSchedulableTasks(
            taskId => _session.GetTask(taskId).HasActiveExecution,
            userCancelled: stopReason == SchedulerStopReason.UserCancelled,
            preserveRunningTerminalOutcomes: preserveRunningTerminalOutcomes);
    }

    /// <summary>
    /// Records the most authoritative scheduler-wide stop reason seen so later token-driven shutdown paths map running
    /// work to the correct user-facing outcome. User cancellation is never replaced, so the final session result also
    /// reads it from here.
    /// </summary>
    private void ApplyStopReason(SchedulerStopReason stopReason)
    {
        if (stopReason != SchedulerStopReason.None && _stopReason != SchedulerStopReason.UserCancelled)
        {
            _stopReason = stopReason;
        }
    }

    /// <summary>
    /// Reuses the currently recorded stop reason when one already exists so later completion paths stay consistent with
    /// the earlier scheduler-wide decision.
    /// </summary>
    private SchedulerStopReason ResolveStopReasonOrDefault(SchedulerStopReason fallbackStopReason)
    {
        return _stopReason == SchedulerStopReason.None
            ? fallbackStopReason
            : _stopReason;
    }

    /// <summary>
    /// Completes one running task with the lifecycle and semantic outcome implied by the scheduler-wide stop reason.
    /// </summary>
    private void CompleteTaskWithStopOutcome(ExecutionTaskId taskId, SchedulerStopReason stopReason)
    {
        _session.CompleteTaskLifecycle(
            taskId,
            stopReason == SchedulerStopReason.UserCancelled ? ExecutionTaskOutcome.Cancelled : ExecutionTaskOutcome.Interrupted);
    }

    /// <summary>
    /// Maps terminal task outcomes to the scheduler-wide stop reason that should be applied to collateral work.
    /// </summary>
    private static SchedulerStopReason ResolveStopReason(ExecutionTaskOutcome? outcome)
    {
        return outcome == ExecutionTaskOutcome.Cancelled
            ? SchedulerStopReason.UserCancelled
            : SchedulerStopReason.InterruptedByTerminalOutcome;
    }

    /// <summary>
    /// Returns whether the provided task-state event describes a terminal semantic outcome that should stop the shared
    /// execution token while body code is still active.
    /// </summary>
    private bool ShouldCancelExecutionForTerminalOutcome(ExecutionTaskId taskId, ExecutionTaskState state, ExecutionTaskOutcome? outcome)
    {
        if (outcome is not (ExecutionTaskOutcome.Cancelled or ExecutionTaskOutcome.Interrupted or ExecutionTaskOutcome.Failed))
        {
            return false;
        }

        ExecutionTask task = _session.GetTask(taskId);
        return state == ExecutionTaskState.Running || task.State == ExecutionTaskState.Running || task.HasActiveExecution;
    }

    /// <summary>
    /// Converts externally forced terminal lifecycle states on active running tasks into semantic results without marking
    /// the task completed yet. This preserves the intended terminal outcome while task execution still unwinds under
    /// cancellation.
    /// </summary>
    private void NormalizeRunningTaskTerminalOutcome(ExecutionTaskId taskId, ExecutionTaskState state, ExecutionTaskOutcome? outcome)
    {
        if (outcome is not (ExecutionTaskOutcome.Cancelled or ExecutionTaskOutcome.Interrupted or ExecutionTaskOutcome.Failed))
        {
            return;
        }

        ExecutionTask task = _session.GetTask(taskId);
        if (state == ExecutionTaskState.Completed || task.State == ExecutionTaskState.Completed || task.Outcome != null || !task.HasActiveExecution)
        {
            return;
        }

        _session.SetTaskOutcome(taskId, outcome);
    }

    /// <summary>
    /// Cancels the scheduler-owned execution token source once so every running task observes the same stop signal,
    /// regardless of whether it came from explicit user cancellation or a forced terminal task result.
    /// </summary>
    private void RequestExecutionCancellation()
    {
        lock (_executionCancellationSyncRoot)
        {
            if (_schedulerCancellationSource == null || _schedulerCancellationSource.IsCancellationRequested)
            {
                return;
            }

            _schedulerCancellationSource.Cancel();
        }
    }

    /// <summary>
    /// Returns the currently active execution handles by scanning the live task graph. The graph is small enough that the
    /// scheduler can derive this view directly from the tasks instead of maintaining a duplicated ownership registry.
    /// </summary>
    private Task<OperationResult>[] GetActiveExecutionTasksSnapshot()
    {
        return _session.Tasks
            .Select(task => task.ActiveExecutionTask)
            .Where(task => task != null)
            .Cast<Task<OperationResult>>()
            .ToArray();
    }

    /// <summary>
    /// Returns the current scheduler wake task so the main loop can wait for new runnable work without polling.
    /// </summary>
    private Task GetWorkAvailableSignalTask()
    {
        lock (_workSignalSyncRoot)
        {
            return _workAvailableSignal.Task;
        }
    }

    /// <summary>
    /// Returns whether this scheduler has no active worker but is still legitimately waiting for a global lock grant.
    /// </summary>
    private bool HasTasksWaitingForExecutionLocks()
    {
        return _session.Tasks.Any(task => task.State == ExecutionTaskState.AwaitingLock && !task.HasActiveExecution);
    }

    /// <summary>
    /// Completes the current wake signal so the main loop can immediately reevaluate readiness after live graph changes.
    /// </summary>
    private void SignalWorkAvailable()
    {
        lock (_workSignalSyncRoot)
        {
            _workAvailableSignal.TrySetResult(true);
        }
    }

    /// <summary>
    /// Resets the shared wake signal after the scheduler has observed it so future graph/status changes can trigger the
    /// next scheduling pass without losing notifications that arrive around the wait boundary.
    /// </summary>
    private void ResetWorkAvailableSignalIfCompleted()
    {
        lock (_workSignalSyncRoot)
        {
            if (_workAvailableSignal.Task.IsCompleted)
            {
                _workAvailableSignal = CreateWorkAvailableSignal();
            }
        }
    }

    /// <summary>
    /// Creates the reusable scheduler wake signal with asynchronous continuations so running tasks do not resume the
    /// scheduler inline while still holding graph-mutation call stacks.
    /// </summary>
    private static TaskCompletionSource<bool> CreateWorkAvailableSignal()
    {
        return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// Builds the top-level run result from semantic session outcomes rather than lifecycle state alone.
    /// </summary>
    private OperationResult BuildSessionResult()
    {
        return BuildResultFromTasks(_session.Tasks.ToList(), encounteredFailure: _encounteredFailure, encounteredCancellation: _stopReason == SchedulerStopReason.UserCancelled);
    }

    /// <summary>
    /// Builds the child-operation result from the terminal states reached by the inserted child tasks.
    /// </summary>
    private OperationResult BuildChildOperationResult(IReadOnlyCollection<ExecutionTaskId> childTaskIds)
    {
        IReadOnlyList<ExecutionTask> childStates = childTaskIds
            .Select(taskId => _session.GetTask(taskId))
            .ToList();
        return BuildResultFromTasks(childStates, treatSkippedAsFailure: true);
    }

    /// <summary>
    /// Builds an operation result from terminal task outcomes while preserving the scheduler's existing precedence rules
    /// for failure, interruption, cancellation, and success.
    /// </summary>
    private static OperationResult BuildResultFromTasks(
        IReadOnlyList<ExecutionTask> tasks,
        bool encounteredFailure = false,
        bool encounteredCancellation = false,
        bool treatSkippedAsFailure = false)
    {
        /* Run outcome is synthesized from semantic results. Lifecycle state alone only answers whether work is still
           active, so failure/cancellation detection must read Result instead of Status. */
        if (encounteredFailure || tasks.Any(task => task.Outcome == ExecutionTaskOutcome.Failed) || (treatSkippedAsFailure && tasks.Any(task => task.Outcome == ExecutionTaskOutcome.Skipped)))
        {
            return OperationResult.Failed();
        }

        if (tasks.Any(task => task.Outcome == ExecutionTaskOutcome.Interrupted))
        {
            return OperationResult.Interrupted();
        }

        if (encounteredCancellation || tasks.Any(task => task.Outcome == ExecutionTaskOutcome.Cancelled))
        {
            return OperationResult.Cancelled();
        }

        return OperationResult.Succeeded();
    }

    /// <summary>
    /// Creates the logger that should receive output for one executing task.
    /// </summary>
    private ILogger CreateTaskLogger(ExecutionTaskId taskId)
    {
        return _session.CreateTaskLogger(taskId);
    }

    /// <summary>
    /// Dispatches one already-resolved task body onto worker execution. The scheduler owns worker dispatch and lock
    /// lifetime, but it no longer reconstructs task selection or runtime context because the
    /// session start path already performed that shared task-local work.
    /// </summary>
    private void StartTaskExecutionAsync(
        ExecutionTask task,
        Func<Task<OperationResult>> executeAsync,
        TaskCompletionSource<OperationResult> completionSource)
    {
        /* Lock acquisition and the Running transition have already happened before dispatch, so this coroutine only owns
           executing the task body and reporting its eventual operation result. */
        _ = Task.Factory.StartNew(
            async () =>
            {
                try
                {
                    completionSource.TrySetResult(await ExecuteTaskBodyAsync(task, executeAsync).ConfigureAwait(false));
                }
                catch (OperationCanceledException)
                {
                    completionSource.TrySetCanceled();
                }
                catch (Exception ex)
                {
                    completionSource.TrySetException(ex);
                }
            },
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach | TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    /// <summary>
    /// Executes one started task body while preserving task-state error and cancellation reporting at the scheduler
    /// boundary.
    /// </summary>
    private async Task<OperationResult> ExecuteTaskBodyAsync(
        ExecutionTask task,
        Func<Task<OperationResult>> executeAsync)
    {
        ILogger taskLogger = CreateTaskLogger(task.Id);
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionPlanScheduler.ExecuteTaskBody")
            .SetTag("task.id", task.Id.Value)
            .SetTag("task.title", task.Title);
        try
        {
            taskLogger.LogDebug("Starting task body '{TaskTitle}' ({TaskId}).", task.Title, task.Id);
            OperationResult result = await executeAsync().ConfigureAwait(false);
            activity.SetTag("task.outcome", result.Outcome.ToString());
            taskLogger.LogDebug("Finished task body '{TaskTitle}' ({TaskId}) with outcome '{Outcome}'.", task.Title, task.Id, result.Outcome);
            return result;
        }
        catch (OperationCanceledException)
        {
            activity.SetTag("task.outcome", ExecutionTaskOutcome.Cancelled.ToString());
            taskLogger.LogDebug("Task body '{TaskTitle}' ({TaskId}) observed cancellation.", task.Title, task.Id);
            throw;
        }
        catch (Exception ex)
        {
            activity.SetTag("task.outcome", "Exception")
                .SetTag("exception.type", ex.GetType().FullName ?? ex.GetType().Name)
                .SetTag("exception.message", ex.Message);

            taskLogger.LogDebug(ex, "Task body '{TaskTitle}' ({TaskId}) failed with an exception.", task.Title, task.Id);
            throw;
        }
    }

    /// <summary>
    /// Records one explicit task-state transition in the session. The session owns transition logging so direct
    /// scheduler changes and derived parent rollups share one log path.
    /// </summary>
    private void SetState(ExecutionTaskId taskId, ExecutionTaskState state)
    {
        _session.SetTaskState(taskId, state);
    }
}
