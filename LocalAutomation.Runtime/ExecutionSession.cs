using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using LocalAutomation.Core;
using Microsoft.Extensions.Logging;
using Serilog.Extensions.Logging;

namespace LocalAutomation.Runtime;

/// <summary>
/// Represents one live execution session. The session owns graph coordination, locking, and session-wide lifecycle
/// state, while each execution task owns its own mutable runtime state, subtree metrics, graph links, and task-scoped
/// log stream.
/// </summary>
public sealed class ExecutionSession
{
    private static readonly string SessionLoggerCategoryName = typeof(ExecutionSession).FullName ?? nameof(ExecutionSession);
    private readonly TaskCompletionSource<bool> _completionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ExecutionTask? _rootTask;
    private readonly CancellationTokenSource _cancellationTokenSource = new();
    /* The live task graph needs one session-scoped synchronization boundary, but graph traversal happens much more
       often than graph mutation. A recursive reader/writer lock keeps traversal coherent while still letting the
       scheduler's write-side updates break through tight concurrent read loops such as the inserted-child traversal
       regression scenario. */
    private readonly ReaderWriterLockSlim _graphLock = new(LockRecursionPolicy.SupportsRecursion);
    /* Some runtime follow-up work, such as session-level notifications, must happen only after the outermost graph
       write scope releases the lock. Keep those callbacks generic so any future post-write action can reuse the same
       deferral path instead of adding one-off state for each notification type. */
    private readonly List<Action> _afterGraphWriteReleasedCallbacks = new();
    private readonly Serilog.ILogger _sessionSerilogLogger;
    private readonly SerilogLoggerProvider _sessionLoggerProvider;
    private readonly ILogger _sessionLogger;
    /* Provider-backed task loggers need their provider instances to stay alive for the same lifetime as the logger.
       Cache one provider/logger pair per task instead of rebuilding throwaway wrapper objects every time the scheduler
       asks for a task logger. */
    private readonly Dictionary<ExecutionTaskId, (SerilogLoggerProvider Provider, ILogger Logger)> _taskLoggers = new();
    private readonly object _taskLoggerSyncRoot = new();
    private Task<OperationResult>? _currentTask;
    /* Recursive write scopes are allowed, so only the outermost write-lock owner is allowed to drain the queued
       task-state notifications after releasing the graph lock. */
    private int _graphWriteLockDepth;

    /// <summary>
    /// Creates an execution session around a shared log stream and the authored plan it will execute.
    /// </summary>
    public ExecutionSession(ILogStream logStream, ExecutionPlan plan, string? logDirectory = null, Serilog.ILogger? sharedProcessOutputLogger = null)
    {
        ArgumentNullException.ThrowIfNull(logStream);
        ArgumentNullException.ThrowIfNull(plan);

        Id = ExecutionSessionId.New();
        TempSlot = OutputPaths.AllocateSessionTempSlot();
        TempRootPath = OutputPaths.GetSessionTempRoot(TempSlot);
        StartedAt = DateTimeOffset.Now;
        Logs = new ExecutionSessionLog(this, logStream);
        _sessionSerilogLogger = CreateSessionSerilogLogger(sharedProcessOutputLogger);
        _sessionLoggerProvider = new SerilogLoggerProvider(_sessionSerilogLogger, dispose: false);
        _sessionLogger = _sessionLoggerProvider.CreateLogger(SessionLoggerCategoryName);

        try
        {
            InitializeFromPlan(plan);
            LogFilePath = CreateLogFilePath(logDirectory);
        }
        catch
        {
            ReleaseUnusedTempSlot();
            throw;
        }
    }

    public event Action<ExecutionTaskId, ExecutionTaskState, ExecutionTaskOutcome?>? TaskStateChanged;
    public event Action? TaskGraphChanged;

    public ExecutionSessionId Id { get; }

    /// <summary>
    /// Gets the reusable integer temp slot reserved for this live session.
    /// </summary>
    public ExecutionSessionTempSlot TempSlot { get; }

    /// <summary>
    /// Gets the absolute temp root captured when the slot was reserved for this session.
    /// </summary>
    internal string TempRootPath { get; }

    /// <summary>
    /// Gets the concrete session-log owner for this execution session.
    /// </summary>
    public ExecutionSessionLog Logs { get; }

    /// <summary>
    /// Gets the aggregate buffered log stream exposed by the session-log owner.
    /// </summary>
    public ILogStream LogStream => Logs.Stream;

    /// <summary>
    /// Gets the durable log file path assigned to mirror this session's in-memory log stream when file logging is configured.
    /// </summary>
    public string? LogFilePath { get; }

    /// <summary>
    /// Gets the live task graph coordinated by this session. Sessions clone plan tasks when they start so runtime
    /// mutations never modify preview plan objects, and the cloned task objects then own all per-task runtime data while
    /// the session serializes graph reads and writes through one lock.
    /// </summary>
    public IReadOnlyList<ExecutionTask> Tasks => WithGraphReadLock(() => _rootTask?.GetAllTasks() ?? Array.Empty<ExecutionTask>());

    public DateTimeOffset StartedAt { get; }

    public DateTimeOffset? FinishedAt { get; private set; }

    /// <summary>
    /// Gets whether the host-visible session is still active. Session running state follows the authoritative completion
    /// signal instead of keeping a second mutable flag that can drift from task completion.
    /// </summary>
    public bool IsRunning => !Completion.IsCompleted;

    /// <summary>
    /// Gets the task that completes when the runtime has fully finalized the session outcome and running state.
    /// </summary>
    public Task Completion => _completionSource.Task;

    /// <summary>
    /// Gets the semantic result of the root task, which is the semantic result of the overall session.
    /// </summary>
    public ExecutionTaskOutcome? Outcome => _rootTask == null ? null : RootTask.Outcome;

    public bool? Success
    {
        get => Outcome == null ? null : Outcome == ExecutionTaskOutcome.Completed;
    }

    public string OperationName => RootTask.Operation.OperationName;

    public string TargetName => GetRootOperationParameters().Target?.DisplayName ?? string.Empty;

    /// <summary>
    /// Creates the configured durable log file path from this session's stable identity and root operation name.
    /// </summary>
    private string? CreateLogFilePath(string? logDirectory)
    {
        if (string.IsNullOrWhiteSpace(logDirectory))
        {
            return null;
        }

        // Keep the operation segment readable while relying on the session id for uniqueness.
        string operationSegment = ExecutionPathConventions.MakeCompactSegment(OperationName, maxLength: 40);
        string fileName = $"{StartedAt:yyyyMMdd_HHmmssfff}_{operationSegment}_{Id.Value}.log";
        return Path.Combine(logDirectory, fileName);
    }

    /// <summary>
    /// Creates the session-owned Serilog branch that targets this session log directly and also forwards events to any
    /// shared process outputs.
    /// </summary>
    private Serilog.ILogger CreateSessionSerilogLogger(Serilog.ILogger? sharedProcessOutputLogger)
    {
        Serilog.LoggerConfiguration loggerConfiguration = new Serilog.LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(Logs);

        if (sharedProcessOutputLogger != null)
        {
            loggerConfiguration = loggerConfiguration.WriteTo.Logger(sharedProcessOutputLogger, attemptDispose: false);
        }

        return loggerConfiguration
            .CreateLogger()
            .ForContext("SessionId", Id.Value);
    }

    /// <summary>
    /// Creates or reuses the provider-backed logger that should receive output for one executing task.
    /// </summary>
    internal ILogger CreateTaskLogger(ExecutionTaskId taskId)
    {
        lock (_taskLoggerSyncRoot)
        {
            if (_taskLoggers.TryGetValue(taskId, out (SerilogLoggerProvider Provider, ILogger Logger) entry))
            {
                return entry.Logger;
            }

            SerilogLoggerProvider provider = new(_sessionSerilogLogger.ForContext("TaskId", taskId.Value), dispose: false);
            ILogger taskLogger = provider.CreateLogger(SessionLoggerCategoryName);
            _taskLoggers.Add(taskId, (provider, taskLogger));
            return taskLogger;
        }
    }

    /// <summary>
    /// Gets the session-scoped logger that enriches unified log events with this session id.
    /// </summary>
    public ILogger Logger => _sessionLogger;

    /// <summary>
    /// Executes this live session through the shared scheduler after preparing the top-level runtime logger and output
    /// directory state.
    /// </summary>
    public async Task RunAsync()
    {
        if (_currentTask != null)
        {
            throw new InvalidOperationException("Task is already running");
        }

        ExecutionTask rootTask = RootTask;
        Operation operation = rootTask.Operation;
        OperationParameters operationParameters = GetRootOperationParameters();

        /* Top-level execution owns the concrete output directory lifecycle so each run starts from a clean workspace
           before any schedulable task body begins. */
        string outputPath = operation.GetOutputPath(operationParameters);
        if (Directory.Exists(outputPath))
        {
            Directory.Delete(outputPath, recursive: true);
        }

        string? requirementsError = operation.CheckRequirementsSatisfied(operationParameters);
        if (requirementsError != null)
        {
            /* Requirement failures are normal failed results, not exceptions. Log the concrete validation message here so
               parent bodies and the UI can surface the actual reason even when no task body ever starts. */
            _sessionLogger.LogError("Operation '{OperationName}' requirements failed: {RequirementsError}", operation.OperationName, requirementsError);
            CompleteRootTaskIfNeeded(ExecutionTaskOutcome.Failed);
            CompleteExecution();
            return;
        }

        using IDisposable operationTimingScope = _sessionLogger.BeginSection(operation.OperationName);
        _currentTask = ExecuteOnThread(() => new ExecutionPlanScheduler(_sessionLogger, this).ExecuteAsync(_cancellationTokenSource.Token));
        try
        {
            OperationResult result = await _currentTask.ConfigureAwait(false);
            using PerformanceActivityScope finalizeActivity = PerformanceTelemetry.StartActivity("ExecutionSession.Run.FinalizeOutcome")
                .SetTag("operation.name", operation.OperationName)
                .SetTag("incoming.result", result.Outcome.ToString());
            LogOutcomeSummary(result.Outcome);
            CompleteRootTaskIfNeeded(result.Outcome);
        }
        catch (OperationCanceledException)
        {
            CompleteRootTaskIfNeeded(ExecutionTaskOutcome.Cancelled);
            throw;
        }
        catch (Exception ex)
        {
            _sessionLogger.LogError(ex, "Execution session '{SessionId}' failed while running '{OperationName}': {ExceptionMessage}", Id.Value, operation.OperationName, ex.Message);

            /* Any fatal scheduler/session exception must leave the live graph in one coherent terminal state. Mark the
               root failed, cancel running work, and force every remaining task to a terminal outcome before the session
               completion signal is published so the UI never shows a failed root beside still-running descendants. */
            FailOutstandingTasksAfterFatalException();
            throw;
        }
        finally
        {
            _sessionLogger.LogDebug("'{OperationName}' task ended", operation.OperationName);
            _currentTask = null;
            CompleteExecution();
        }
    }

    /// <summary>
    /// Gets the single root task that represents the overall task graph for this session.
    /// </summary>
    public ExecutionTask RootTask => WithGraphReadLock(GetRootTaskCore);

    public IReadOnlyList<ExecutionTaskId> GetTaskSubtreeIds(ExecutionTaskId taskId)
    {
        return WithGraphReadLock(() => GetTaskCore(taskId).GetSubtreeIds());
    }

    /// <summary>
    /// Returns the current metrics for one task or for the whole session. Task duration comes from that task's lifecycle
    /// timestamps, while task warning/error counts come from cached subtree log counters owned by the live task objects.
    /// </summary>
    public ExecutionTaskMetrics GetTaskMetrics(ExecutionTaskId? taskId, DateTimeOffset? now = null)
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionSession.GetTaskMetrics")
            .SetTag("task.id", taskId?.Value ?? string.Empty);

        return WithGraphReadLock(() =>
        {
            ExecutionTask task = taskId == null ? GetRootTaskCore() : GetTaskCore(taskId.Value);
            ExecutionTaskMetrics metrics = task.GetMetrics(now);
            activity.SetTag("scope", taskId == null ? "session" : "subtree")
                .SetTag("warning.count", metrics.WarningCount)
                .SetTag("error.count", metrics.ErrorCount);
            if (taskId == null)
            {
                // The session clock also covers work outside the root task lifecycle.
                return new ExecutionTaskMetrics(GetSessionDuration(now), metrics.WarningCount, metrics.ErrorCount);
            }

            activity.SetTag("duration.available", metrics.Duration != null);
            return metrics;
        });
    }

    /// <summary>
    /// Updates warning and error metrics from one projected log entry appended by the session log owner.
    /// </summary>
    internal void ApplyLogMetrics(Serilog.Events.LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);

        (int warningDelta, int errorDelta) = GetLogCountDeltas(logEvent);
        ExecutionTaskId? taskId = ExecutionSessionLog.TryGetTaskId(logEvent, out ExecutionTaskId parsedTaskId)
            ? parsedTaskId
            : null;

        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionSession.ApplyLogMetrics")
            .SetTag("task.id", taskId?.Value ?? string.Empty)
            .SetTag("warning.delta", warningDelta)
            .SetTag("error.delta", errorDelta);
        WithGraphWriteLock(() =>
        {
            ExecutionTask task = taskId == null ? GetRootTaskCore() : GetTaskCore(taskId.Value);
            ApplyTaskLogMetrics(task, warningDelta, errorDelta);
        });
    }

    /// <summary>
    /// Clears the cached warning/error metrics that are derived from the session log and task-scoped subtree log counts.
    /// The owning task objects keep the per-task counters; the session only coordinates resetting them.
    /// </summary>
    public void ResetCachedLogMetrics()
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionSession.ResetCachedLogMetrics");
        WithGraphWriteLock(() =>
        {
            if (_rootTask == null)
            {
                activity.SetTag("task.count", 0);
                return;
            }

            IReadOnlyList<ExecutionTask> tasks = _rootTask.GetAllTasks();
            foreach (ExecutionTask task in tasks)
            {
                task.ResetSubtreeMetrics();
            }

            activity.SetTag("task.count", tasks.Count);
        });
    }

    public void SetTaskState(ExecutionTaskId taskId, ExecutionTaskState state)
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionSession.SetTaskState")
            .SetTag("task.id", taskId.Value)
            .SetTag("task.state", state.ToString());
        WithGraphWriteLock(() =>
        {
            /* Public state writes update execution state only. Semantic outcome is derived separately so direct
               execution, child aggregation, and failure propagation can share one runtime model without overloading one
               enum with two meanings. */
            GetTaskCore(taskId).TransitionState(state);
        });
    }

    /// <summary>
    /// Fails one task scope, skips untouched descendants, interrupts started sibling subtrees, and propagates the failure
    /// up through ancestors so scope status follows hierarchy rather than only explicit dependency edges.
    /// </summary>
    public void FailScopeFromTask(ExecutionTaskId failedTaskId)
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionSession.FailScopeFromTask")
            .SetTag("task.id", failedTaskId.Value);
        WithGraphWriteLock(() =>
        {
            /* A failed subtree keeps lifecycle and semantic outcome separate: the failing task completes with
               Result=Failed, untouched descendants complete with Result=Skipped, and sibling subtrees that already began
               real work are marked Interrupted while still allowing active descendant work to unwind. */
            ExecutionTask failedTask = GetTaskCore(failedTaskId);
            failedTask.CompleteWithOutcome(ExecutionTaskOutcome.Failed);
            failedTask.SkipUnfinishedDescendants();

            ExecutionTask currentAncestor = failedTask;
            ExecutionTaskId failedSiblingRootId = failedTaskId;
            while (currentAncestor.Parent != null)
            {
                currentAncestor = currentAncestor.Parent;
                foreach (ExecutionTask child in currentAncestor.Children)
                {
                    if (child.Id == failedSiblingRootId)
                    {
                        continue;
                    }

                    child.InterruptSiblingSubtree(failedSiblingRootId);
                }

                currentAncestor.CompleteWithOutcome(ExecutionTaskOutcome.Failed);
                failedSiblingRootId = currentAncestor.Id;
            }
        });
    }

    /// <summary>
    /// Inserts one child plan beneath the currently executing task in the live session graph using the shared
    /// task-insertion path.
    /// </summary>
    public ChildTaskMergeResult MergeChildTasks(ExecutionTaskId parentTaskId, ExecutionPlan childPlan, bool hideChildRootInGraph = false, Action<ChildTaskMergeResult>? beforeGraphChanged = null)
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionSession.MergeChildTasks")
            .SetTag("parent.task.id", parentTaskId.Value)
            .SetTag("child.plan.title", childPlan.Title)
            .SetTag("child.plan.task.count", childPlan.Tasks.Count)
            .SetTag("child.root.hidden", hideChildRootInGraph);

        InsertedExecutionTasks insertedTasks;
        using (PerformanceActivityScope insertActivity = PerformanceTelemetry.StartActivity("ExecutionSession.MergeChildTasks.InsertUnderParent"))
        {
            insertedTasks = ExecutionTaskInsertion.InsertUnderParent(childPlan, parentTaskId, isHiddenInGraph: hideChildRootInGraph);
            insertActivity.SetTag("inserted.task.count", insertedTasks.Tasks.Count)
                .SetTag("inserted.root.id", insertedTasks.RootTaskId.Value);
        }

        ChildTaskMergeResult mergeResult;
        using (PerformanceActivityScope addTasksActivity = PerformanceTelemetry.StartActivity("ExecutionSession.MergeChildTasks.AddTasks"))
        {
            mergeResult = WithGraphWriteLock(() =>
            {
                _ = GetTaskCore(parentTaskId);
                List<ExecutionTaskId> insertedTaskIds = new();

                /* Dependency IDs copy through cloning as value types, so inserted tasks already carry the correct
                   dependency set from the child plan — no re-wiring needed. */
                foreach (ExecutionTask insertedTask in insertedTasks.Tasks)
                {
                    AddTaskCore(insertedTask);
                    insertedTaskIds.Add(insertedTask.Id);
                }

                WireObservedDependencies(insertedTasks.Tasks);
                addTasksActivity.SetTag("inserted.task.count", insertedTaskIds.Count);
                ChildTaskMergeResult result = new(GetTaskCore(insertedTasks.RootTaskId), insertedTasks.Tasks, insertedTaskIds);

                // The parent task's child-wait lifecycle starts before the graph-change signal lets inserted work start.
                beforeGraphChanged?.Invoke(result);
                return result;
            });
        }

        /* Notify the scheduler only after the entire child subtree has been attached and the parent task has crossed the
           child-wait boundary, so the next traversal sees a coherent and schedulable post-merge tree. */
        TaskGraphChanged?.Invoke();
        activity.SetTag("inserted.root.title", mergeResult.RootTask.Title)
            .SetTag("inserted.task.count", mergeResult.InsertedTaskIds.Count);
        return mergeResult;
    }

    /// <summary>
    /// Builds, attaches, and waits for one nested child operation within the current live session graph.
    /// </summary>
    internal async Task<OperationResult> RunChildOperationAsync(Operation operation, OperationParameters operationParameters, ExecutionTaskContext parentContext, ExecutionPlanScheduler scheduler, bool hideChildOperationRootInGraph = false)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(operationParameters);
        ArgumentNullException.ThrowIfNull(parentContext);
        ArgumentNullException.ThrowIfNull(scheduler);

        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionSession.RunChildOperation")
            .SetTag("parent.task.id", parentContext.TaskId.Value)
            .SetTag("parent.task.title", parentContext.Title)
            .SetTag("child.operation", operation.OperationName)
            .SetTag("target.type", operationParameters.Target?.GetType().Name ?? string.Empty)
            .SetTag("child.root.hidden", hideChildOperationRootInGraph);

        /* Child-operation orchestration can fail before any inserted task ever appears in the live graph, so log each
           stage explicitly to show whether the child plan was built, merged, awaited, and completed. */
        parentContext.Logger.LogDebug(
            "Starting child operation '{ChildOperation}' beneath task '{ParentTaskTitle}' ({ParentTaskId}) for target '{TargetDisplayName}'.",
            operation.OperationName,
            parentContext.Title,
            parentContext.TaskId,
            operationParameters.Target?.DisplayName ?? string.Empty);

        ExecutionPlan childPlan;
        using (PerformanceActivityScope buildPlanActivity = PerformanceTelemetry.StartActivity("ExecutionSession.RunChildOperation.BuildPlan"))
        {
            childPlan = ExecutionPlanFactory.BuildWrappedPlan(operation, operationParameters, parentContext.Logger)
                ?? throw new InvalidOperationException($"Operation '{operation.OperationName}' did not produce an execution plan.");
            buildPlanActivity.SetTag("child.task.count", childPlan.Tasks.Count)
                .SetTag("child.title", childPlan.Title);

            parentContext.Logger.LogDebug(
                "Built child plan '{ChildPlanTitle}' for operation '{ChildOperation}' with {ChildTaskCount} task(s).",
                childPlan.Title,
                operation.OperationName,
                childPlan.Tasks.Count);
        }

        ExecutionTask parentTask = GetTask(parentContext.TaskId);
        OperationResult result = await parentTask.RunInsertedChildWaitAsync(
            async enterInsertedChildWait =>
            {
                ChildTaskMergeResult mergeResult;
                using (PerformanceActivityScope mergeActivity = PerformanceTelemetry.StartActivity("ExecutionSession.RunChildOperation.MergeTasks"))
                {
                    mergeResult = MergeChildTasks(
                        parentContext.TaskId,
                        childPlan,
                        hideChildOperationRootInGraph,
                        result =>
                        {
                            /* Validate the child lock closure before the task crosses into child-wait reservation behavior. */
                            scheduler.ValidateInsertedChildLockClosure(parentContext, result);
                            enterInsertedChildWait();
                        });
                    mergeActivity.SetTag("inserted.task.count", mergeResult.InsertedTaskIds.Count)
                        .SetTag("inserted.root.id", mergeResult.RootTask.Id.Value)
                        .SetTag("inserted.root.title", mergeResult.RootTask.Title);

                    parentContext.Logger.LogDebug(
                        "Merged child operation '{ChildOperation}' beneath task '{ParentTaskId}'. Root='{InsertedRootTitle}' ({InsertedRootId}), inserted task ids=[{InsertedTaskIds}]",
                        operation.OperationName,
                        parentContext.TaskId,
                        mergeResult.RootTask.Title,
                        mergeResult.RootTask.Id,
                        string.Join(", ", mergeResult.InsertedTaskIds));
                }

                parentContext.Logger.LogDebug(
                    "Waiting for child operation '{ChildOperation}' inserted tasks to complete beneath task '{ParentTaskId}'.",
                    operation.OperationName,
                    parentContext.TaskId);
                return await scheduler.WaitForInsertedChildTasksAsync(operation, parentContext, mergeResult).ConfigureAwait(false);
            }).ConfigureAwait(false);

        activity.SetTag("result.outcome", result.Outcome.ToString())
            .SetTag("result.success", result.Success);
        parentContext.Logger.LogDebug(
            "Child operation '{ChildOperation}' finished beneath task '{ParentTaskId}' with outcome '{Outcome}'.",
            operation.OperationName,
            parentContext.TaskId,
            result.Outcome);
        return result;
    }

    /// <summary>
    /// Resolves the top-level operation parameters through the same operation-root resolver used by scheduled task bodies.
    /// </summary>
    private OperationParameters GetRootOperationParameters()
    {
        ExecutionTask rootTask = RootTask;
        ExecutionParameterContext parameterContext = new(rootTask.Id, rootTask.Title, _sessionLogger, _cancellationTokenSource.Token, rootTask.Operation, runtime: null);
        return rootTask.ResolveOperationParameters(parameterContext);
    }

    /// <summary>
    /// Blocks until the supplied task ids reach terminal runtime states.
    /// </summary>
    public async Task WaitForTaskCompletionAsync(IReadOnlyCollection<ExecutionTaskId> taskIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(taskIds);
        if (taskIds.All(IsTaskTerminal))
        {
            return;
        }

        TaskCompletionSource completionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        HashSet<ExecutionTaskId> remainingTaskIds = new(taskIds);

        void OnTaskStateChanged(ExecutionTaskId taskId, ExecutionTaskState state, ExecutionTaskOutcome? _)
        {
            /* Session task-state subscribers can run while the graph write lock is still held, so this callback must not
               perform any additional session graph reads before it acquires its own local completion bookkeeping lock.
               The changed state already tells us whether the task reached the terminal lifecycle state we care about. */
            if (state != ExecutionTaskState.Completed)
            {
                return;
            }

            lock (remainingTaskIds)
            {
                if (remainingTaskIds.Remove(taskId) && remainingTaskIds.Count == 0)
                {
                    completionSource.TrySetResult();
                }
            }
        }

        TaskStateChanged += OnTaskStateChanged;
        try
        {
            /* Do the post-subscription terminal sweep without holding the local remaining-task lock across session graph
               reads. Holding that lock while calling `IsTaskTerminal` can deadlock against the completion callback above,
               which is allowed to run under the graph write lock and then needs this same local lock to remove the task. */
            foreach (ExecutionTaskId taskId in taskIds.Where(IsTaskTerminal))
            {
                OnTaskStateChanged(taskId, ExecutionTaskState.Completed, null);
            }

            await completionSource.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TaskStateChanged -= OnTaskStateChanged;
        }
    }

    public Task CancelAsync()
    {
        Task<OperationResult>? currentTask = _currentTask;
        if (currentTask == null)
        {
            return Task.CompletedTask;
        }

        if (_cancellationTokenSource.IsCancellationRequested)
        {
            _sessionLogger.LogDebug("Cancellation was already requested for operation '{OperationName}'.", OperationName);
            return currentTask;
        }

        _sessionLogger.LogWarning("Cancelling operation '{OperationName}'", OperationName);
        _cancellationTokenSource.Cancel();
        return currentTask;
    }

    /// <summary>
    /// Returns the schedulable tasks that are immediately ready to start in the current live graph state.
    /// </summary>
    internal IReadOnlyList<ExecutionTask> GetSchedulerReadyTasks()
    {
        return WithGraphReadLock(() => RootTask.GetSchedulerReadyBranchRoots());
    }

    /// <summary>
    /// Returns every scheduler-managed task that has not yet reached a terminal runtime state.
    /// </summary>
    internal IReadOnlyList<ExecutionTaskId> GetIncompleteSchedulableTaskIds()
    {
        return WithGraphReadLock(() => Tasks
            .Where(task => task.HasActiveExecution || task.GetTaskStartState() != TaskStartState.NoStartableWork)
            .Where(task => task.HasActiveExecution || task.ParentId == null || GetTaskCore(task.ParentId.Value).GetTaskStartState() == TaskStartState.NoStartableWork)
            .Select(task => task.Id)
            .Where(taskId => !IsTaskTerminal(taskId))
            .ToList());
    }

    /// <summary>
    /// Returns whether forced terminalization must treat this task as in-progress work instead of untouched queued work.
    /// The visible task state is the primary lifecycle contract here, while the active-execution fallbacks preserve
    /// correctness during the narrow admission window before the visible state catches up.
    /// </summary>
    private static bool IsTaskInProgressForForcedTerminalization(ExecutionTask task, Func<ExecutionTaskId, bool>? isTaskTrackedAsRunning = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.IsInProgress
            || task.HasActiveExecution
            || (isTaskTrackedAsRunning?.Invoke(task.Id) ?? false);
    }

    /// <summary>
    /// Applies a scheduler-wide stop outcome to every non-terminal task in the live graph.
    /// Started work becomes Cancelled or Interrupted, while untouched queued work remains Skipped.
    /// </summary>
    internal void CancelOutstandingSchedulableTasks(
        Func<ExecutionTaskId, bool> isTaskTrackedAsRunning,
        bool userCancelled,
        bool preserveRunningTerminalOutcomes)
    {
        ArgumentNullException.ThrowIfNull(isTaskTrackedAsRunning);

        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionSession.CancelOutstandingSchedulableTasks")
            .SetTag("user.cancelled", userCancelled)
            .SetTag("preserve.running.terminal.outcomes", preserveRunningTerminalOutcomes);
        WithGraphWriteLock(() =>
        {
            /* Finalize in-progress tasks before untouched descendants so a started container scope can keep its cancelled
               or interrupted outcome and then propagate skipped completion only to the descendants that never ran.
               Within each in-progress/untouched bucket, finish deeper tasks first so container rollups still observe
               already-terminal descendants where possible. */
            List<(ExecutionTask task, bool isInProgress)> outstandingTasks = Tasks
                .Where(task => !task.IsTerminal)
                .Select(task => (task, isInProgress: IsTaskInProgressForForcedTerminalization(task, isTaskTrackedAsRunning)))
                .OrderByDescending(entry => entry.isInProgress)
                .ThenByDescending(entry => GetTaskDepth(entry.task))
                .ToList();
            foreach ((ExecutionTask task, bool taskIsInProgress) in outstandingTasks)
            {
                /* Earlier parent completions can terminalize untouched descendants through propagation even though this
                   loop already snapshotted them as outstanding, so re-check terminality on each iteration. */
                if (task.IsTerminal)
                {
                    continue;
                }

                ExecutionTaskOutcome nextOutcome = taskIsInProgress
                    ? userCancelled ? ExecutionTaskOutcome.Cancelled : ExecutionTaskOutcome.Interrupted
                    : ExecutionTaskOutcome.Skipped;
                task.CompleteLifecycle(nextOutcome);
            }
        });
    }

    /// <summary>
    /// Starts one lock-free scheduler-ready task through the single runtime start path for direct internal callers.
    /// </summary>
    internal TaskStartResult StartTaskAsync(ExecutionTaskId taskId, Func<ExecutionTaskId, ILogger> createLogger, CancellationToken cancellationToken, ExecutionPlanScheduler scheduler, TaskExecutionRunner runTaskAsync, bool executionLocksAdmitted = false)
    {
        ArgumentNullException.ThrowIfNull(createLogger);
        ArgumentNullException.ThrowIfNull(runTaskAsync);

        // Direct session-start callers may only bypass the scheduler's lock coordinator for genuinely lock-free work.
        ExecutionTask task = GetTask(taskId);
        ExecutionTask startedTask = task.ResolveTaskToStart();
        ExecutionTaskRuntimeServices runtime = new(this, scheduler);
        /* Check the whole ancestor chain, as the scheduler does, so that test-only direct starts cannot bypass the locks of
           parent containers. */
        if (!executionLocksAdmitted && startedTask.SelfAndAncestors().Reverse().Any(scope => scope.GetExecutionScopeLocks(new ExecutionParameterContext(scope.Id, scope.Title, createLogger(scope.Id), cancellationToken, scope.Operation, runtime)).Count > 0))
        {
            throw new InvalidOperationException($"Task '{startedTask.Id}' cannot start without scheduler-managed execution-lock admission.");
        }

        ExecutionTaskContext startedContext = ExecutionTaskContext.CreateForRuntimeTask(startedTask, createLogger(startedTask.Id), cancellationToken, runtime);

        /* The scheduler only calls this method after the task's declared execution locks are already granted. Entering
           Running here therefore means the task body is eligible to execute immediately, not merely queued for locks. */
        SetTaskState(task.Id, ExecutionTaskState.Running);

        Func<Task<OperationResult>> executeAsync = CreateStartedTaskBody(startedTask, startedContext);
        return new TaskStartResult(task, runTaskAsync(task, () => startedTask.RunBodyAsync(executeAsync)));
    }

    /// <summary>
    /// Creates the concrete task body that the scheduler will await, wrapping it in retry orchestration only when authored.
    /// </summary>
    private static Func<Task<OperationResult>> CreateStartedTaskBody(ExecutionTask startedTask, ExecutionTaskContext startedContext)
    {
        Func<ExecutionTaskContext, Task<OperationResult>> taskBody = startedTask.Spec.ExecuteAsync
            ?? throw new InvalidOperationException($"Task '{startedTask.Title}' has no executable body.");
        ExecutionRetryPolicy? retryPolicy = startedTask.RetryPolicy;
        if (retryPolicy == null)
        {
            return async () => await taskBody(startedContext).ConfigureAwait(false);
        }

        return async () => await ExecutionRetryExecutor.ExecuteAsync(
            retryPolicy,
            startedTask.Title,
            startedContext.Logger,
            startedContext.CancellationToken,
            attemptLogger => taskBody(startedContext.WithLogger(attemptLogger))).ConfigureAwait(false);
    }

    /// <summary>
    /// Completes the root task when host-level shutdown needs to guarantee a terminal session outcome even if execution
    /// stopped before normal scheduler finalization reached the root.
    /// </summary>
    private void CompleteRootTaskIfNeeded(ExecutionTaskOutcome outcome)
    {
        if (_rootTask == null)
        {
            return;
        }

        ExecutionTask rootTask = RootTask;
        if (rootTask.State == ExecutionTaskState.Completed)
        {
            return;
        }

        CompleteTaskWithOutcome(rootTask.Id, outcome);
    }

    /// <summary>
    /// Forces the live graph into a coherent terminal state after an unexpected session-level exception. Started work is
    /// interrupted, untouched work is skipped, and the root preserves the failed session outcome.
    /// </summary>
    private void FailOutstandingTasksAfterFatalException()
    {
        if (_rootTask == null)
        {
            return;
        }

        /* Fatal session failure should propagate the same cancellation signal that ordinary interruption paths use so any
           cooperative running task can begin unwinding immediately instead of continuing after the host has already
           declared the session failed. */
        _cancellationTokenSource.Cancel();

        /* Mark the root as failed before terminalizing descendants so later ancestor-refresh completion preserves the
           failed session outcome instead of deriving success from the forced descendant completions. */
        if (RootTask.State != ExecutionTaskState.Completed)
        {
            SetTaskOutcome(RootTask.Id, ExecutionTaskOutcome.Failed);
        }

        /* Finalize descendants from the leaves upward so container refresh sees already-terminal children instead of
           bouncing parent state repeatedly while deeper active work is still being closed out. */
        List<ExecutionTask> outstandingTasks = Tasks
            .Where(task => task.Id != RootTask.Id && !task.IsTerminal)
            .OrderByDescending(GetTaskDepth)
            .ToList();
        foreach (ExecutionTask task in outstandingTasks)
        {
            if (IsTaskInProgressForForcedTerminalization(task))
            {
                CompleteTaskLifecycle(task.Id, ExecutionTaskOutcome.Interrupted);
                continue;
            }

            CompleteTaskWithOutcome(task.Id, ExecutionTaskOutcome.Skipped);
        }

        CompleteRootTaskIfNeeded(ExecutionTaskOutcome.Failed);
    }

    /// <summary>
    /// Returns the tree level of one task, starting at 1 for the root, so forced cleanup can finalize descendants before
    /// their containing scopes.
    /// </summary>
    private static int GetTaskDepth(ExecutionTask task)
    {
        return task.SelfAndAncestors().Count();
    }

    /// <summary>
    /// Marks the session as fully complete so host UI layers can await the authoritative runtime completion signal.
    /// </summary>
    private void CompleteExecution()
    {
        CleanupTempRoot();
        FinishedAt ??= DateTimeOffset.Now;
        _completionSource.TrySetResult(true);
    }

    /// <summary>
    /// Executes one delegate on a worker thread so UI-triggered runs remain asynchronous even though the live session now
    /// owns the top-level scheduler lifecycle directly.
    /// </summary>
    private static Task<OperationResult> ExecuteOnThread(Func<Task<OperationResult>> executeAsync)
    {
        return Task.Run(async () =>
        {
            try
            {
                return await executeAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return OperationResult.Cancelled();
            }
        });
    }

    /// <summary>
    /// Deletes the temp workspace owned by this session once the run has fully finished so session-scoped scratch data
    /// does not accumulate across completed runs, then releases the numeric slot for the next allocation attempt.
    /// </summary>
    private void CleanupTempRoot()
    {
        try
        {
            if (!Directory.Exists(TempRootPath))
            {
                return;
            }

            Directory.Delete(TempRootPath, recursive: true);
            _sessionLogger.LogInformation("Deleted session temp root '{SessionTempRoot}'.", TempRootPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            /* A locked stale directory should block only the next concrete reuse attempt. The in-memory slot represents
               live session ownership, while allocation-time directory deletion decides whether an old folder is reusable. */
            _sessionLogger.LogWarning(ex, "Failed to delete session temp root '{SessionTempRoot}'.", TempRootPath);
        }
        finally
        {
            OutputPaths.ReleaseSessionTempSlot(TempSlot);
        }
    }

    /// <summary>
    /// Frees the constructor-reserved temp slot when the session cannot finish initialization.
    /// </summary>
    private void ReleaseUnusedTempSlot()
    {
        try
        {
            if (Directory.Exists(TempRootPath))
            {
                Directory.Delete(TempRootPath, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            /* Constructor failure has no live session left to own the numeric slot. Keep the locked directory on disk so
               allocation can skip it until it becomes deletable, but release the in-memory reservation immediately. */
        }
        finally
        {
            OutputPaths.ReleaseSessionTempSlot(TempSlot);
        }
    }

    /// <summary>
    /// Logs the operation result with its warning and error totals after the scheduler has finished.
    /// </summary>
    private void LogOutcomeSummary(ExecutionTaskOutcome outcome)
    {
        /* Snapshot the root operation and metrics under the graph read lock, then emit the summary logs only after the
           lock is released. Session logging appends to buffered streams through the graph write path, so logging while a
           read lock is still held can recurse into an illegal write-under-read acquisition. */
        (string operationName, int warningCount, int errorCount) = WithGraphReadLock(() =>
        {
            ExecutionTask rootTask = GetRootTaskCore();
            ExecutionTaskMetrics metrics = rootTask.GetMetrics();
            return (rootTask.Operation.OperationName, metrics.WarningCount, metrics.ErrorCount);
        });

        switch (outcome)
        {
            case ExecutionTaskOutcome.Completed:
                _sessionLogger.LogInformation("Operation '{OperationName}' completed successfully - {ErrorCount} error(s), {WarningCount} warning(s)", operationName, errorCount, warningCount);
                if (errorCount > 0)
                {
                    _sessionLogger.LogError("{ErrorCount} error(s) encountered", errorCount);
                }

                if (warningCount > 0)
                {
                    _sessionLogger.LogWarning("{WarningCount} warning(s) encountered", warningCount);
                    _sessionLogger.LogWarning("{ShownCount} of {WarningCount} warnings:", Math.Min(warningCount, 50), warningCount);
                }

                if (errorCount > 0)
                {
                    _sessionLogger.LogWarning("{ShownCount} of {ErrorCount} errors:", Math.Min(errorCount, 50), errorCount);
                }

                _sessionLogger.LogInformation("'{OperationName}' finished with result: success", operationName);
                break;
            case ExecutionTaskOutcome.Cancelled:
                _sessionLogger.LogWarning("Operation '{OperationName}' terminated by user", operationName);
                _sessionLogger.LogWarning("'{OperationName}' finished with result: cancelled", operationName);
                break;
            case ExecutionTaskOutcome.Interrupted:
                _sessionLogger.LogWarning("Operation '{OperationName}' was interrupted - {ErrorCount} error(s), {WarningCount} warning(s)", operationName, errorCount, warningCount);
                _sessionLogger.LogWarning("'{OperationName}' finished with result: interrupted", operationName);
                break;
            default:
                _sessionLogger.LogWarning("Operation '{OperationName}' finished with failure - {ErrorCount} error(s), {WarningCount} warning(s)", operationName, errorCount, warningCount);
                _sessionLogger.LogError("'{OperationName}' finished with result: failure", operationName);
                break;
        }
    }

    /// <summary>
    /// Returns the current live task definition for one task id. Walks the task tree from the root to find the matching
    /// node. O(n) per lookup is acceptable for execution trees of 10-100 nodes where simplicity outweighs index overhead.
    /// </summary>
    public ExecutionTask GetTask(ExecutionTaskId taskId)
    {
        return WithGraphReadLock(() => GetTaskCore(taskId));
    }

    /// <summary>
    /// Runs one task-graph mutation while holding the shared write lock. The lock scope must stay limited to graph
    /// structure and graph-derived state only; task execution and external waits stay outside this lock.
    /// </summary>
    private void WithGraphWriteLock(Action action)
    {
        _ = WithGraphWriteLock(() =>
        {
            action();
            return true;
        });
    }

    /// <summary>
    /// Runs one task-graph mutation while holding the shared write lock and returns its result.
    /// </summary>
    private T WithGraphWriteLock<T>(Func<T> action)
    {
        Stopwatch totalStopwatch = Stopwatch.StartNew();
        Stopwatch waitStopwatch = Stopwatch.StartNew();
        _graphLock.EnterWriteLock();
        waitStopwatch.Stop();

        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionSession.GraphWriteLock")
            .SetTag("lock.wait_ms", waitStopwatch.Elapsed.TotalMilliseconds.ToString("0.###"));

        List<Action>? afterGraphWriteReleasedCallbacks = null;
        ExceptionDispatchInfo? capturedException = null;
        T result = default!;
        try
        {
            _graphWriteLockDepth += 1;
            result = action();
        }
        catch (Exception ex)
        {
            capturedException = ExceptionDispatchInfo.Capture(ex);
        }
        finally
        {
            /* Only the outermost write scope is allowed to detach the queued notifications for post-lock dispatch. */
            if (_graphWriteLockDepth == 1 && _afterGraphWriteReleasedCallbacks.Count > 0)
            {
                afterGraphWriteReleasedCallbacks = _afterGraphWriteReleasedCallbacks.ToList();
                _afterGraphWriteReleasedCallbacks.Clear();
            }

            _graphWriteLockDepth -= 1;
            TimeSpan holdDuration = totalStopwatch.Elapsed - waitStopwatch.Elapsed;
            activity.SetTag("lock.hold_ms", holdDuration.TotalMilliseconds.ToString("0.###"))
                .SetTag("lock.total_ms", totalStopwatch.Elapsed.TotalMilliseconds.ToString("0.###"));
            _graphLock.ExitWriteLock();
        }

        if (afterGraphWriteReleasedCallbacks != null)
        {
            try
            {
                ExecuteAfterGraphWriteReleasedCallbacks(afterGraphWriteReleasedCallbacks);
            }
            catch when (capturedException != null)
            {
                /* Preserve the original graph-mutation failure if both the mutation and a deferred subscriber fail. */
            }
        }

        capturedException?.Throw();
        return result;
    }

    /// <summary>
    /// Runs one task-graph read while holding the shared read lock and returns its result, so concurrent traversal stays
    /// coherent without blocking every other reader. Also measures how long the read waited for the lock and held it.
    /// </summary>
    private T WithGraphReadLock<T>(Func<T> action)
    {
        Stopwatch totalStopwatch = Stopwatch.StartNew();
        Stopwatch waitStopwatch = Stopwatch.StartNew();
        _graphLock.EnterReadLock();
        waitStopwatch.Stop();

        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionSession.GraphReadLock")
            .SetTag("lock.wait_ms", waitStopwatch.Elapsed.TotalMilliseconds.ToString("0.###"));

        try
        {
            return action();
        }
        finally
        {
            TimeSpan holdDuration = totalStopwatch.Elapsed - waitStopwatch.Elapsed;
            activity.SetTag("lock.hold_ms", holdDuration.TotalMilliseconds.ToString("0.###"))
                .SetTag("lock.total_ms", totalStopwatch.Elapsed.TotalMilliseconds.ToString("0.###"));
            _graphLock.ExitReadLock();
        }
    }

    /// <summary>
    /// Returns the session root task without taking the graph lock. Callers must already hold the graph lock.
    /// </summary>
    private ExecutionTask GetRootTaskCore()
    {
        return _rootTask ?? throw new InvalidOperationException("Session has no root task.");
    }

    /// <summary>
    /// Resolves one live task from the current root without taking the graph lock. Callers must already hold the graph
    /// lock when using this helper.
    /// </summary>
    private ExecutionTask GetTaskCore(ExecutionTaskId taskId)
    {
        return _rootTask?.FindTask(taskId)
            ?? throw new InvalidOperationException($"Execution session does not contain task '{taskId}'.");
    }

    /// <summary>
    /// Builds a human-readable task path from the current live parent chain so logs can identify one task by its visible
    /// location in the execution tree instead of only by its generated id.
    /// </summary>
    public string GetTaskDisplayPath(ExecutionTaskId taskId)
    {
        return WithGraphReadLock(() => GetTaskCore(taskId).GetDisplayPath());
    }

    /// <summary>
    /// Returns whether the current runtime state for one task is terminal.
    /// </summary>
    public bool IsTaskTerminal(ExecutionTaskId taskId)
    {
        return WithGraphReadLock(() => GetTaskCore(taskId).IsTerminal);
    }

    /// <summary>
    /// Writes one actual task state/outcome transition to the session log and re-emits it through the session-wide fanout
    /// after the graph mutation that produced it has completed.
    /// </summary>
    private void HandleTaskStateChanged(ExecutionTask task, ExecutionTaskState state, ExecutionTaskOutcome? outcome)
    {
        Action<ExecutionTaskId, ExecutionTaskState, ExecutionTaskOutcome?>? taskStateChanged = TaskStateChanged;

        /* Capture the payload at mutation time, then publish it only after the outermost graph write scope releases.
           Subscribers and logging should observe the completed task-state snapshot, but they must not become part of the
           graph-lock critical section. */
        AfterGraphWriteReleased(() =>
        {
            string taskPath = GetTaskDisplayPath(task.Id);
            if (outcome == null)
            {
                _sessionLogger.LogDebug("Execution task '{TaskPath}' ({TaskId}) -> {State}.", taskPath, task.Id, state);
            }
            else
            {
                _sessionLogger.LogDebug("Execution task '{TaskPath}' ({TaskId}) -> {State} ({Outcome}).", taskPath, task.Id, state, outcome);
            }

            if (taskStateChanged == null)
            {
                return;
            }

            using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionSession.TaskStateChanged.InvokePostLock")
                .SetTag("task.id", task.Id.Value)
                .SetTag("task.state", state.ToString())
                .SetTag("task.outcome", outcome?.ToString() ?? string.Empty)
                .SetTag("subscriber.count", taskStateChanged.GetInvocationList().Length);
            taskStateChanged.Invoke(task.Id, state, outcome);
        });
    }

    /// <summary>
    /// Registers one callback that should run only after the outermost graph write scope releases the write lock.
    /// </summary>
    private void AfterGraphWriteReleased(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);

        /* If no write scope is active on this thread, the callback can run immediately because there is no deferred graph
           mutation boundary left to wait for. */
        if (!_graphLock.IsWriteLockHeld || _graphWriteLockDepth == 0)
        {
            callback();
            return;
        }

        _afterGraphWriteReleasedCallbacks.Add(callback);
    }

    /// <summary>
    /// Executes the deferred post-write callbacks after the graph write lock has been released.
    /// </summary>
    private static void ExecuteAfterGraphWriteReleasedCallbacks(IReadOnlyList<Action> afterGraphWriteReleasedCallbacks)
    {
        foreach (Action callback in afterGraphWriteReleasedCallbacks)
        {
            callback();
        }
    }

    /// <summary>
    /// Records the semantic outcome for one task without changing its current lifecycle status. This lets a scope become
    /// doomed while nested work is still unwinding.
    /// </summary>
    internal void SetTaskOutcome(ExecutionTaskId taskId, ExecutionTaskOutcome? outcome)
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionSession.SetTaskOutcome")
            .SetTag("task.id", taskId.Value)
            .SetTag("task.outcome", outcome?.ToString() ?? string.Empty);
        WithGraphWriteLock(() => GetTaskCore(taskId).TransitionOutcome(outcome));
    }

    /// <summary>
    /// Marks one task as semantically interrupted without forcing its lifecycle to completed. Running work can keep
    /// unwinding, while untouched queued work should use the skipped completion path instead.
    /// </summary>
    internal void InterruptTask(ExecutionTaskId taskId)
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionSession.InterruptTask")
            .SetTag("task.id", taskId.Value);
        WithGraphWriteLock(() => GetTaskCore(taskId).Interrupt());
    }

    /// <summary>
    /// Completes one task lifecycle while preserving any previously assigned doomed outcome. The task resolves its own
    /// final outcome while task-to-task observation propagates any resulting parent or dependency updates.
    /// </summary>
    internal void CompleteTaskLifecycle(ExecutionTaskId taskId, ExecutionTaskOutcome successOutcome = ExecutionTaskOutcome.Completed)
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionSession.CompleteTaskLifecycle")
            .SetTag("task.id", taskId.Value)
            .SetTag("task.outcome", successOutcome.ToString());
        WithGraphWriteLock(() => GetTaskCore(taskId).CompleteLifecycle(successOutcome));
    }

    /// <summary>
    /// Completes one task lifecycle and assigns its semantic outcome. The task owns per-subtree work while task-to-task
    /// observation propagates any resulting parent or dependency updates.
    /// </summary>
    internal void CompleteTaskWithOutcome(ExecutionTaskId taskId, ExecutionTaskOutcome outcome)
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionSession.CompleteTaskWithOutcome")
            .SetTag("task.id", taskId.Value)
            .SetTag("task.outcome", outcome.ToString());
        WithGraphWriteLock(() => GetTaskCore(taskId).CompleteWithOutcome(outcome));
    }

    private TimeSpan GetSessionDuration(DateTimeOffset? now)
    {
        DateTimeOffset endTime = FinishedAt ?? now ?? DateTimeOffset.Now;
        TimeSpan duration = endTime - StartedAt;
        return duration < TimeSpan.Zero ? TimeSpan.Zero : duration;
    }

    /// <summary>
    /// Converts one Serilog event into the warning/error delta that subtree and session metrics should record.
    /// </summary>
    private static (int warningDelta, int errorDelta) GetLogCountDeltas(Serilog.Events.LogEvent logEvent)
    {
        LogLevel logLevel = LogLevelInterop.ToMicrosoftLogLevel(logEvent.Level);
        int warningDelta = logLevel == LogLevel.Warning ? 1 : 0;
        int errorDelta = logLevel >= LogLevel.Error ? 1 : 0;
        return (warningDelta, errorDelta);
    }

    /// <summary>
    /// Applies one warning/error delta to the emitting task and every ancestor that includes that task in its subtree.
    /// </summary>
    private static void ApplyTaskLogMetrics(ExecutionTask task, int warningDelta, int errorDelta)
    {
        if (warningDelta == 0 && errorDelta == 0)
        {
            return;
        }

        foreach (ExecutionTask scope in task.SelfAndAncestors())
        {
            scope.ApplySubtreeLogDelta(warningDelta, errorDelta);
        }
    }

    /// <summary>
    /// Seeds the live runtime graph from the initial authored plan. The cloned task instances then become the
    /// authoritative home for all per-task runtime data, while the session keeps only graph/session coordination state.
    /// </summary>
    private void InitializeFromPlan(ExecutionPlan plan)
    {
        /* Authored task specs already contain dependency IDs, so a single clone pass is sufficient to seed the live
           session graph. */
        foreach (ExecutionTask task in plan.Tasks)
        {
            AddTask(task.CloneForSession());
        }

        if (_rootTask != null)
        {
            WithGraphWriteLock(() =>
            {
                IReadOnlyList<ExecutionTask> allTasks = _rootTask.GetAllTasks();
                WireObservedDependencies(allTasks);
            });
        }
    }

    /// <summary>
    /// Registers one task in the live session graph, wires parent-child object references, and initializes the task-owned
    /// runtime state that will stay attached to that task for the rest of the session. Runtime dependency observation is
    /// wired later once the relevant target tasks are attached.
    /// </summary>
    private void AddTask(ExecutionTask task)
    {
        WithGraphWriteLock(() => AddTaskCore(task));
    }

    /// <summary>
    /// Attaches one task to the live session graph while the caller already holds the graph lock.
    /// </summary>
    private void AddTaskCore(ExecutionTask task)
    {
        /* Duplicate detection walks the tree instead of checking a dictionary index. This is only called during plan
           initialization and child-task merging, not on the scheduler hot path. */
        if (_rootTask?.FindTask(task.Id) != null)
        {
            throw new InvalidOperationException($"Execution session already contains task '{task.Id}'.");
        }

        task.InitializeRuntimeState();
        task.StateChanged += HandleTaskStateChanged;

        if (task.ParentId is ExecutionTaskId parentId)
        {
            /* Wire the parent-child object reference. GetTask walks the existing tree to find the parent, then
               AddChild sets the child's _parent back-reference, rejects enabled descendants under disabled parents,
               and adds it to the parent's _children list. */
            GetTask(parentId).AddChild(task);
        }
        else
        {
            /* First task without a parent becomes the session root. Sessions always have exactly one root task. */
            if (_rootTask != null)
            {
                throw new InvalidOperationException($"Execution session already has a root task '{_rootTask.Id}'. Cannot add second root '{task.Id}'.");
            }

            _rootTask = task;
        }

    }

    /// <summary>
    /// Wires task-local dependency observation for an already attached task set. Tasks observe their direct dependencies
    /// so dependency-driven frontier changes can recompute only the affected tasks instead of requiring a global sweep.
    /// Disabled parent scopes are validated here before any dependency observation can keep a contradictory live subtree
    /// attached to the session graph.
    /// </summary>
    private void WireObservedDependencies(IEnumerable<ExecutionTask> tasks)
    {
        foreach (ExecutionTask task in tasks)
        {
            task.ValidateDisabledSubtreeInvariant();
            foreach (ExecutionTaskId dependencyId in task.Dependencies)
            {
                task.ObserveDependency(GetTaskCore(dependencyId));
            }
        }
    }
}

/// <summary>
/// Describes the live-graph changes produced when one task adds nested child tasks at runtime.
/// </summary>
public sealed class ChildTaskMergeResult
{
    public ChildTaskMergeResult(ExecutionTask rootTask, IReadOnlyList<ExecutionTask> descendants, IReadOnlyList<ExecutionTaskId> insertedTaskIds)
    {
        RootTask = rootTask ?? throw new ArgumentNullException(nameof(rootTask));
        Descendants = descendants ?? throw new ArgumentNullException(nameof(descendants));
        InsertedTaskIds = insertedTaskIds ?? throw new ArgumentNullException(nameof(insertedTaskIds));
    }

    public ExecutionTask RootTask { get; }

    public IReadOnlyList<ExecutionTask> Descendants { get; }

    public IReadOnlyList<ExecutionTaskId> InsertedTaskIds { get; }
}
