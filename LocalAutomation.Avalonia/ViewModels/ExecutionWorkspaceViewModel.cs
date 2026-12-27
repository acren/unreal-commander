using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using LocalAutomation.Application;
using LocalAutomation.Core;
using LocalAutomation.Runtime;
using Microsoft.Extensions.Logging;
using Serilog.Events;
using RuntimeExecutionPlan = LocalAutomation.Runtime.ExecutionPlan;
using RuntimeExecutionSession = LocalAutomation.Runtime.ExecutionSession;
using RuntimeExecutionSessionId = LocalAutomation.Runtime.ExecutionSessionId;
using RuntimeExecutionTask = LocalAutomation.Runtime.ExecutionTask;
using RuntimeExecutionTaskId = LocalAutomation.Runtime.ExecutionTaskId;
using RuntimeExecutionTaskMetrics = LocalAutomation.Runtime.ExecutionTaskMetrics;
using RuntimeExecutionTaskOutcome = LocalAutomation.Runtime.ExecutionTaskOutcome;
using RuntimeExecutionTaskState = LocalAutomation.Runtime.ExecutionTaskState;

namespace LocalAutomation.Avalonia.ViewModels;

/// <summary>
/// Owns the execution workspace tabs, plan preview, task-scoped log selection, and live execution-session lifecycle
/// actions for the Avalonia shell.
/// </summary>
public sealed class ExecutionWorkspaceViewModel : ViewModelBase
{
    private static readonly ObservableCollection<LogEntryViewModel> EmptyLogEntries = new();

    private const int MaxLogEntriesPerFlush = 100;
    private static readonly TimeSpan PendingLogFlushInterval = TimeSpan.FromMilliseconds(50);

    private readonly ApplicationSettingsService _applicationSettingsService;
    private readonly ExecutionSessionService _execution;
    private readonly object _pendingLogSyncRoot = new();
    private readonly object _pendingTaskStateSyncRoot = new();
    private readonly object _pendingGraphRefreshSyncRoot = new();
    private readonly Action<string> _setStatus;
    private readonly DispatcherTimer _pendingLogFlushTimer;
    private readonly DispatcherTimer _runtimeDurationTimer;
    private readonly Dictionary<RuntimeWorkspaceTabViewModel, Queue<LogEvent>> _pendingLogEntries = new();
    private readonly Dictionary<RuntimeWorkspaceTabViewModel, HashSet<RuntimeExecutionTaskId>> _pendingTaskStateChanges = new();
    private readonly HashSet<RuntimeWorkspaceTabViewModel> _taskStateFlushQueuedTabs = new();
    private readonly HashSet<RuntimeWorkspaceTabViewModel> _pendingGraphRefreshTabs = new();
    private readonly Dictionary<RuntimeWorkspaceTabViewModel, ILogStream> _attachedLogStreams = new();
    private readonly Dictionary<RuntimeWorkspaceTabViewModel, RuntimeExecutionSession> _attachedSessions = new();
    private readonly Dictionary<RuntimeWorkspaceTabViewModel, Action<LogEvent>> _attachedMetricsLogHandlers = new();
    private bool _isPendingLogFlushStartQueued;
    // Applies to every session and the plan preview, so switching between them keeps the chosen task view.
    private bool _isGraphViewSelected;
    private RuntimeWorkspaceTabViewModel? _observedWorkspaceTab;
    private RuntimeWorkspaceTabViewModel? _selectedRuntimeTab;

    /// <summary>
    /// Creates the execution workspace view model around execution services and the shell status sink.
    /// </summary>
    public ExecutionWorkspaceViewModel(ApplicationSettingsService applicationSettingsService, ExecutionSessionService execution, Action<string> setStatus)
    {
        _applicationSettingsService = applicationSettingsService ?? throw new ArgumentNullException(nameof(applicationSettingsService));
        _execution = execution ?? throw new ArgumentNullException(nameof(execution));
        _setStatus = setStatus ?? throw new ArgumentNullException(nameof(setStatus));
        _pendingLogFlushTimer = new DispatcherTimer { Interval = PendingLogFlushInterval };
        _pendingLogFlushTimer.Tick += HandlePendingLogFlushTimerTick;
        _runtimeDurationTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _runtimeDurationTimer.Tick += HandleRuntimeDurationTimerTick;
        _applicationSettingsService.Settings.PropertyChanged += HandleApplicationSettingsChanged;

        ApplicationLogTab = CreateApplicationLogTab();
        SettingsTab = CreateSettingsTab();
        PlanPreviewTab = CreatePlanPreviewTab();
        RuntimeTabs.Add(ApplicationLogTab);
        RuntimeTabs.Add(SettingsTab);
        // Closing the first session selects the tab before it, so the plan preview must be the last permanent tab.
        RuntimeTabs.Add(PlanPreviewTab);
        SelectedRuntimeTab = PlanPreviewTab;
        AttachApplicationLogStream();
    }

    /// <summary>
    /// Gets the runtime workspace tabs. The first three are the permanent application-log, settings, and plan-preview tabs.
    /// </summary>
    public ObservableCollection<RuntimeWorkspaceTabViewModel> RuntimeTabs { get; } = new();

    /// <summary>
    /// Gets the permanent tab that shows application-level logs.
    /// </summary>
    public RuntimeWorkspaceTabViewModel ApplicationLogTab { get; }

    /// <summary>
    /// Gets the permanent tab that makes the main area show the application settings. It has no tasks and no log.
    /// </summary>
    public RuntimeWorkspaceTabViewModel SettingsTab { get; }

    /// <summary>
    /// Gets the permanent tab that previews the plan of the selected target. Selecting it makes the main area show that
    /// target's setup.
    /// </summary>
    public RuntimeWorkspaceTabViewModel PlanPreviewTab { get; }

    /// <summary>
    /// Gets whether the main area shows the setup of the selected target instead of a session, the application log, or the
    /// settings.
    /// </summary>
    public bool IsSetupSelected => ReferenceEquals(SelectedRuntimeTab, PlanPreviewTab);

    /// <summary>
    /// Gets or sets the currently selected runtime workspace tab.
    /// </summary>
    public RuntimeWorkspaceTabViewModel? SelectedRuntimeTab
    {
        get => _selectedRuntimeTab;
        set
        {
            using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionWorkspace.SetSelectedRuntimeTab")
                .SetTag("previous.tab.id", _selectedRuntimeTab?.Id ?? string.Empty)
                .SetTag("previous.tab.kind", _selectedRuntimeTab?.Kind.ToString() ?? string.Empty)
                .SetTag("next.tab.id", value?.Id ?? string.Empty)
                .SetTag("next.tab.kind", value?.Kind.ToString() ?? string.Empty);

            /* The shared graph host should only see a SelectedGraph property change when the selected tab actually swaps
               to a different graph owner. Broadly re-raising SelectedGraph during unrelated header/log refreshes causes
               the canvas DataContext to churn and forces a full measured redraw. */
            ExecutionGraphViewModel? previousSelectedGraph = SelectedGraph;
            ExecutionGraphViewModel? previousSelectedTaskTableSource = SelectedTaskTableSource;
            if (!SetProperty(ref _selectedRuntimeTab, value))
            {
                activity.SetTag("selection.changed", false);
                return;
            }

            activity.SetTag("selection.changed", true);

            if (_observedWorkspaceTab != null)
            {
                _observedWorkspaceTab.PropertyChanged -= HandleObservedRuntimeTabPropertyChanged;
                _observedWorkspaceTab = null;
            }

            if (value != null)
            {
                value.PropertyChanged += HandleObservedRuntimeTabPropertyChanged;
                _observedWorkspaceTab = value;
            }

            foreach (RuntimeWorkspaceTabViewModel tab in RuntimeTabs)
            {
                tab.IsSelected = ReferenceEquals(tab, value);
            }

            if (value != null)
            {
                if (value.Session != null)
                {
                    /* Hidden execution tabs trust incremental updates while backgrounded, but their displayed durations only
                       advance on the selected-tab timer. Refresh immediately on selection so elapsed times are current
                       before the next one-second tick lands. */
                    value.RefreshLiveTaskDurations();
                }

                RebuildTabSelectedLogEntries(value);
                // The buffered log streams remain the source of truth even while a tab is hidden. We can discard any
                // queued UI rows for non-selected tabs because selecting a tab always rebuilds the visible pane from the
                // full buffered stream instead of relying on incremental rows that happened to stay queued.
                foreach (RuntimeWorkspaceTabViewModel tab in RuntimeTabs.Where(tab => !ReferenceEquals(tab, value) && _attachedLogStreams.ContainsKey(tab)).ToList())
                {
                    RemovePendingLogEntries(tab);
                }
            }

            if (!ReferenceEquals(previousSelectedGraph, SelectedGraph))
            {
                activity.SetTag("selected_graph.changed", true)
                    .SetTag("previous.graph.hash", previousSelectedGraph?.GetHashCode() ?? 0)
                    .SetTag("next.graph.hash", SelectedGraph?.GetHashCode() ?? 0);
                RaisePropertyChanged(nameof(SelectedGraph));
            }
            else
            {
                activity.SetTag("selected_graph.changed", false);
            }

            // Rebuilding the table is also avoidable work, so it follows the same change check as the graph.
            if (!ReferenceEquals(previousSelectedTaskTableSource, SelectedTaskTableSource))
            {
                RaisePropertyChanged(nameof(SelectedTaskTableSource));
            }

            RaiseSelectionStateChanged();
        }
    }

    /// <summary>
    /// Gets whether the selected runtime tab currently represents active work that can be terminated.
    /// </summary>
    public bool IsRunning => SelectedRuntimeTab?.IsRunning == true;

    /// <summary>
    /// Gets the log entries shown for the selected graph node, or the full session log when nothing is selected.
    /// </summary>
    public ObservableCollection<LogEntryViewModel> SelectedRuntimeLogEntries => SelectedRuntimeTab?.SelectedLogEntries ?? EmptyLogEntries;

    /// <summary>
    /// Gets whether the selected execution tab has the WARN severity filter enabled.
    /// </summary>
    public bool IsSelectedRuntimeWarningLogFilterActive => SelectedRuntimeTab?.ShowsRuntimeMetrics == true &&
        SelectedRuntimeTab.IsWarningLogFilterActive;

    /// <summary>
    /// Gets whether the selected execution tab has the ERR severity filter enabled.
    /// </summary>
    public bool IsSelectedRuntimeErrorLogFilterActive => SelectedRuntimeTab?.ShowsRuntimeMetrics == true &&
        SelectedRuntimeTab.IsErrorLogFilterActive;

    /// <summary>
    /// Gets the stable logical source id for the currently displayed log stream so the reusable log viewer can reset
    /// follow-tail only when the user actually switches to a different source.
    /// </summary>
    public string SelectedRuntimeLogSourceId
    {
        get
        {
            if (SelectedRuntimeTab == null)
            {
                return string.Empty;
            }

            if (SelectedRuntimeTab.IsApplicationLog)
            {
                return $"{SelectedRuntimeTab.Id}:application-log";
            }

            if (SelectedRuntimeTab.IsPlanPreview)
            {
                return $"{SelectedRuntimeTab.Id}:plan-preview";
            }

            if (SelectedRuntimeTab.Graph.SelectedTaskId == null)
            {
                return $"{SelectedRuntimeTab.Id}:session-output";
            }

            return $"{SelectedRuntimeTab.Id}:{SelectedRuntimeTab.Graph.SelectedTaskId.Value}";
        }
    }

    /// <summary>
    /// Gets whether the selected runtime tab should show task metrics in the header.
    /// </summary>
    public bool ShowSelectedRuntimeMetrics => SelectedRuntimeTab?.ShowsRuntimeMetrics == true;

    /// <summary>
    /// Gets the shared metrics shown in the selected runtime-tab header.
    /// </summary>
    public RuntimeExecutionTaskMetrics SelectedRuntimeMetrics
    {
        get
        {
            RuntimeWorkspaceTabViewModel? selectedTab = SelectedRuntimeTab;
            if (selectedTab?.Session is not RuntimeExecutionSession)
            {
                return RuntimeExecutionTaskMetrics.Empty;
            }

            if (selectedTab.Graph.SelectedNode?.Task is ExecutionTaskViewModel selectedTask)
            {
                return selectedTask.Metrics;
            }

            return selectedTab.Graph.Nodes.Count > 0 ? selectedTab.Graph.Nodes[0].Task.Metrics : RuntimeExecutionTaskMetrics.Empty;
        }
    }

    /// <summary>
    /// Gets or sets whether tasks are shown as a dependency graph instead of a table.
    /// </summary>
    public bool IsGraphViewSelected
    {
        get => _isGraphViewSelected;
        set
        {
            if (SetProperty(ref _isGraphViewSelected, value))
            {
                RaisePropertyChanged(nameof(SelectedGraph));
                RaisePropertyChanged(nameof(SelectedTaskTableSource));
            }
        }
    }

    /// <summary>
    /// Gets the graph that the canvas renders, or null while the table is shown so the hidden canvas does no layout work.
    /// </summary>
    public ExecutionGraphViewModel? SelectedGraph => IsGraphViewSelected ? SelectedTaskSource : null;

    /// <summary>
    /// Gets the graph whose tasks the table lists, or null while the graph is shown.
    /// </summary>
    public ExecutionGraphViewModel? SelectedTaskTableSource => IsGraphViewSelected ? null : SelectedTaskSource;

    /// <summary>
    /// Gets the tasks of the selected workspace tab when that tab has a task pane.
    /// </summary>
    private ExecutionGraphViewModel? SelectedTaskSource => SelectedRuntimeTab?.ShowsGraph == true ? SelectedRuntimeTab.Graph : null;

    /// <summary>
    /// Refreshes the permanent plan-preview tab from the latest selected target, operation, and option values.
    /// </summary>
    public void UpdatePlanPreview(RuntimeExecutionPlan? plan)
    {
        /* Trace the workspace-level preview update separately from shell refresh so the timing tree shows whether the
           cost sits in the plan graph rebuild or elsewhere in the surrounding view-model refresh. */
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("UpdatePlanPreview")
            .SetTag("plan.has_result", plan != null)
            .SetTag("plan.task.count", plan?.Tasks.Count ?? 0);

        PlanPreviewTab.SetTasks(plan?.Tasks ?? Array.Empty<RuntimeExecutionTask>());
        PlanPreviewTab.Graph.SetGraph(plan?.Tasks);
        RebuildTabSelectedLogEntries(PlanPreviewTab);

        if (IsSetupSelected)
        {
            RaiseSelectedGraphSelectionStateChanged();
        }
    }

    /// <summary>
    /// Adds a newly started execution session to the workspace, begins mirroring its plan, task states, and logs, and
    /// returns the selected tab that represents it.
    /// </summary>
    public RuntimeWorkspaceTabViewModel AttachExecutionSession(RuntimeExecutionSession session)
    {
        if (session == null)
        {
            throw new ArgumentNullException(nameof(session));
        }

        ExecutionGraphViewModel graph = CreateExecutionGraphViewModel();
        RuntimeWorkspaceTabViewModel runtimeTab = new(
            id: session.Id.Value,
            title: session.OperationName,
            subtitle: session.TargetName,
            kind: RuntimeWorkspaceTabKind.ExecutionSession,
            presentation: new RuntimeWorkspaceTabPresentation(showGraph: true, showLog: true, showRuntimeMetrics: true),
            graph: graph,
            session: session);
        /* Runtime child-task insertion can mutate the live session graph between reads, so build the shared task-view
           registry and the rendered graph from the same materialized snapshot each time. */
        List<RuntimeExecutionTask> taskSnapshot = session.Tasks.ToList();
        runtimeTab.SetTasks(taskSnapshot);
        runtimeTab.RebuildMetricsFromSession();
        /* The selected plan-preview tab has usually just measured the same authored graph. Reuse those widths when the
           execution session tab opens so the first runtime render can skip a redundant full hidden-host measurement pass
           for unchanged nodes. */
        graph.ImportMeasuredNodeWidthsFrom(SelectedTaskSource, taskSnapshot);

        graph.SetGraph(taskSnapshot);

        HookGraphSelection(runtimeTab);
        RuntimeTabs.Add(runtimeTab);
        SelectedRuntimeTab = runtimeTab;
        if (!_runtimeDurationTimer.IsEnabled)
        {
            _runtimeDurationTimer.Start();
        }

        AttachSessionLogs(runtimeTab, session);
        Action<LogEvent> metricsLogHandler = entry =>
        {
            /* Runtime task metrics only change on warning/error log lines that belong to one concrete task. Ignore every
               other entry so verbose info/debug output does not post needless UI refreshes. */
            RuntimeExecutionTaskId? taskId = ExecutionSessionLog.TryGetTaskId(entry, out RuntimeExecutionTaskId parsedTaskId)
                ? parsedTaskId
                : null;
            LogLevel logLevel = LogLevelInterop.ToMicrosoftLogLevel(entry.Level);
            if ((logLevel != LogLevel.Warning && logLevel < LogLevel.Error) || taskId == null)
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                runtimeTab.RefreshTaskMetrics(new[] { taskId.Value });
                if (ReferenceEquals(SelectedRuntimeTab, runtimeTab))
                {
                    RaisePropertyChanged(nameof(SelectedRuntimeMetrics));
                }
            });
        };
        _attachedMetricsLogHandlers[runtimeTab] = metricsLogHandler;
        session.Logs.Stream.EntryAdded += metricsLogHandler;
        session.TaskStateChanged += (taskId, state, outcome) =>
        {
            EnqueuePendingTaskStateChange(runtimeTab, taskId, state, outcome);
        };

        /* Child-task insertion can arrive in bursts while the runtime is expanding nested work. Queue at most one
           structural graph refresh per tab so the UI thread does not rebuild the full graph repeatedly before the first
           posted refresh has even run. */
        session.TaskGraphChanged += () => EnqueuePendingGraphRefresh(runtimeTab);

        _attachedSessions[runtimeTab] = session;
        _ = WatchExecutionCompletionAsync(runtimeTab);
        return runtimeTab;
    }

    /// <summary>
    /// Rebuilds one execution-session tab from the current live session task graph after runtime child attachment adds
    /// new descendants beneath an existing task.
    /// </summary>
    private void RefreshRuntimeSessionGraph(RuntimeWorkspaceTabViewModel runtimeTab)
    {
        RuntimeExecutionSession? session = runtimeTab.Session;
        if (session == null)
        {
            return;
        }

        /* Graph refresh must reuse one consistent session snapshot so task view-model lookup and graph-node creation
           cannot diverge while runtime child tasks are being merged into the live session. Refresh metrics before the
           graph rebuild so the next visible-width reconciliation sees the same current header content the user will
           actually render, rather than rebuilding once from stale metrics and catching up later. */
        List<RuntimeExecutionTask> taskSnapshot = session.Tasks.ToList();
        runtimeTab.SetTasks(taskSnapshot);
        runtimeTab.RebuildMetricsFromSession();
        runtimeTab.Graph.SetGraph(taskSnapshot);
        RebuildTabSelectedLogEntries(runtimeTab);
        if (ReferenceEquals(SelectedRuntimeTab, runtimeTab))
        {
            RaiseSelectedGraphSelectionStateChanged();
        }
    }

    /// <summary>
    /// Cancels the selected execution session when one is currently running.
    /// </summary>
    public async Task CancelExecutionAsync()
    {
        if (SelectedRuntimeTab?.Session is not { IsRunning: true } session)
        {
            return;
        }

        _setStatus($"Cancelling {session.OperationName}.");
        await session.CancelAsync();
        RaiseSelectedRuntimeHeaderStateChanged();
    }

    /// <summary>
    /// Clears the active log stream for the selected tab and graph selection.
    /// </summary>
    public void ClearSelectedRuntimeLog()
    {
        if (SelectedRuntimeTab == null)
        {
            return;
        }

        if (SelectedRuntimeTab.IsApplicationLog)
        {
            ApplicationLogService.LogStream.Clear();
            RebuildTabSelectedLogEntries(SelectedRuntimeTab);
            _setStatus("Cleared application log output.");
            RaiseSelectedRuntimeLogStateChanged();
            return;
        }

        if (SelectedRuntimeTab.Session != null)
        {
            RuntimeExecutionTaskId? selectedTaskId = SelectedRuntimeTab.Graph.SelectedTaskId;
            if (selectedTaskId == null)
            {
                SelectedRuntimeTab.Session.Logs.Clear();
                SelectedRuntimeTab.Session.ResetCachedLogMetrics();
            }
            else
            {
                SelectedRuntimeTab.Session.Logs.GetTaskLogStream(selectedTaskId)?.Clear();
            }

            SelectedRuntimeTab.RebuildMetricsFromSession();
        }

        RemovePendingLogEntries(SelectedRuntimeTab);
        RebuildTabSelectedLogEntries(SelectedRuntimeTab);
        _setStatus($"Cleared log output for {SelectedRuntimeTab.Title.ToLowerInvariant()}.");
        RaiseSelectedRuntimeLogStateChanged();
        RaisePropertyChanged(nameof(SelectedRuntimeMetrics));
    }

    /// <summary>
    /// Toggles the selected execution tab's WARN severity filter and rebuilds the visible scoped log rows.
    /// </summary>
    public void ToggleSelectedRuntimeWarningLogFilter()
    {
        ToggleRuntimeSeverityFilter(graphNode: null, toggleWarningFilter: true);
    }

    /// <summary>
    /// Toggles the selected execution tab's ERR severity filter and rebuilds the visible scoped log rows.
    /// </summary>
    public void ToggleSelectedRuntimeErrorLogFilter()
    {
        ToggleRuntimeSeverityFilter(graphNode: null, toggleWarningFilter: false);
    }

    /// <summary>
    /// Selects a graph node as the log scope before toggling the WARN severity filter for the selected execution tab.
    /// </summary>
    public void ToggleGraphNodeWarningLogFilter(ExecutionNodeViewModel graphNode)
    {
        if (graphNode == null)
        {
            throw new ArgumentNullException(nameof(graphNode));
        }

        ToggleRuntimeSeverityFilter(graphNode, toggleWarningFilter: true);
    }

    /// <summary>
    /// Selects a graph node as the log scope before toggling the ERR severity filter for the selected execution tab.
    /// </summary>
    public void ToggleGraphNodeErrorLogFilter(ExecutionNodeViewModel graphNode)
    {
        if (graphNode == null)
        {
            throw new ArgumentNullException(nameof(graphNode));
        }

        ToggleRuntimeSeverityFilter(graphNode, toggleWarningFilter: false);
    }

    /// <summary>
    /// Toggles one selected-tab severity filter, optionally selecting a graph node first so graph badge clicks scope the
    /// log pane to the task or group that rendered the clicked metric strip.
    /// </summary>
    private void ToggleRuntimeSeverityFilter(ExecutionNodeViewModel? graphNode, bool toggleWarningFilter)
    {
        RuntimeWorkspaceTabViewModel? selectedTab = SelectedRuntimeTab;
        if (selectedTab?.ShowsRuntimeMetrics != true)
        {
            return;
        }

        if (graphNode != null)
        {
            selectedTab.Graph.SelectNode(graphNode);
        }

        if (toggleWarningFilter)
        {
            selectedTab.ToggleWarningLogFilter();
        }
        else
        {
            selectedTab.ToggleErrorLogFilter();
        }

        RebuildTabSelectedLogEntries(selectedTab);
        if (graphNode != null)
        {
            RaiseSelectedGraphSelectionStateChanged();
            return;
        }

        RaiseSelectedRuntimeLogStateChanged();
    }

    /// <summary>
    /// Closes the provided runtime tab when it is not one of the permanent workspace tabs.
    /// </summary>
    public async Task CloseRuntimeTabAsync(RuntimeWorkspaceTabViewModel? runtimeTab)
    {
        if (runtimeTab == null || !runtimeTab.CanClose)
        {
            return;
        }

        if (runtimeTab.Session is { IsRunning: true } session)
        {
            await session.CancelAsync();
            _setStatus($"Cancelling {session.OperationName} before closing its tab.");
        }

        RemoveRuntimeTab(runtimeTab);
    }

    /// <summary>
    /// Reports that the provided execution session tab's durable log path was copied to the clipboard.
    /// </summary>
    public void ReportSessionLogPathCopied(RuntimeWorkspaceTabViewModel runtimeTab)
    {
        if (runtimeTab == null)
        {
            throw new ArgumentNullException(nameof(runtimeTab));
        }

        _setStatus($"Copied log path for {runtimeTab.Title.ToLowerInvariant()}.");
    }

    /// <summary>
    /// Reports that the requested execution session does not have a durable log file path available.
    /// </summary>
    public void ReportSessionLogPathUnavailable(RuntimeWorkspaceTabViewModel? runtimeTab)
    {
        string tabName = runtimeTab == null ? "this tab" : runtimeTab.Title.ToLowerInvariant();
        _setStatus($"No session log path is available for {tabName}.");
    }

    /// <summary>
    /// Reports that the current window cannot access the platform clipboard for tab actions.
    /// </summary>
    public void ReportClipboardUnavailable()
    {
        _setStatus("Clipboard access is not available in this window.");
    }

    /// <summary>
    /// Publishes one status message from the execution workspace view layer.
    /// </summary>
    public void SetStatus(string message)
    {
        _setStatus(message);
    }

    /// <summary>
    /// Awaits the runtime-owned completion signal so completion state can be reflected back into the workspace.
    /// </summary>
    private async Task WatchExecutionCompletionAsync(RuntimeWorkspaceTabViewModel runtimeTab)
    {
        RuntimeExecutionSession session = runtimeTab.Session!;
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionWorkspace.WatchExecutionCompletion")
            .SetTag("operation.name", session.OperationName)
            .SetTag("target.name", session.TargetName);
        await session.Completion.ConfigureAwait(false);

        activity.SetTag("session.outcome", session.Outcome.ToString());
        DateTime uiDispatchRequestedAtUtc = DateTime.UtcNow;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            using PerformanceActivityScope uiActivity = PerformanceTelemetry.StartActivity("ExecutionWorkspace.ApplyCompletionState")
                .SetTag("operation.name", session.OperationName)
                .SetTag("target.name", session.TargetName)
                .SetTag("session.outcome", session.Outcome.ToString())
                .SetTag("ui.dispatch.delay_ms", (DateTime.UtcNow - uiDispatchRequestedAtUtc).TotalMilliseconds.ToString("0"));
            runtimeTab.RebuildMetricsFromSession();
            runtimeTab.NotifyStateChanged();
            if (ReferenceEquals(SelectedRuntimeTab, runtimeTab))
            {
                RaiseSelectedRuntimeHeaderStateChanged();
            }

            if (session.Outcome == RuntimeExecutionTaskOutcome.Completed)
            {
                _setStatus($"{session.OperationName} succeeded for {session.TargetName}.");
            }
            else if (session.Outcome == RuntimeExecutionTaskOutcome.Cancelled)
            {
                _setStatus($"{session.OperationName} was cancelled for {session.TargetName}.");
            }
            else if (session.Outcome == RuntimeExecutionTaskOutcome.Interrupted)
            {
                _setStatus($"{session.OperationName} was interrupted for {session.TargetName}.");
            }
            else
            {
                _setStatus($"{session.OperationName} finished with failure for {session.TargetName}.");
            }
        });
    }

    /// <summary>
    /// Removes a runtime workspace tab and selects a neighboring tab when the removed tab was active.
    /// </summary>
    private void RemoveRuntimeTab(RuntimeWorkspaceTabViewModel runtimeTab)
    {
        RemovePendingLogEntries(runtimeTab);
        RemovePendingTaskStateChanges(runtimeTab);
        RemovePendingGraphRefresh(runtimeTab);
        _attachedLogStreams.Remove(runtimeTab);
        if (_attachedMetricsLogHandlers.Remove(runtimeTab, out Action<LogEvent>? metricsLogHandler) && runtimeTab.Session != null)
        {
            runtimeTab.Session.Logs.Stream.EntryAdded -= metricsLogHandler;
        }

        _attachedSessions.Remove(runtimeTab);
        runtimeTab.DisposeTasks();

        int removedIndex = RuntimeTabs.IndexOf(runtimeTab);
        RuntimeTabs.Remove(runtimeTab);

        if (runtimeTab.Session != null)
        {
            _execution.RemoveSession(runtimeTab.Session.Id);
        }

        if (ReferenceEquals(SelectedRuntimeTab, runtimeTab))
        {
            int nextIndex = Math.Clamp(removedIndex - 1, 0, RuntimeTabs.Count - 1);
            SelectedRuntimeTab = RuntimeTabs.Count > 0 ? RuntimeTabs[nextIndex] : null;
        }

    }

    /// <summary>
    /// Buffers task-state changes per runtime tab so one burst of scheduler transitions turns into one dispatcher flush
    /// instead of hundreds of tiny UI callbacks that fight with graph rendering for the UI thread.
    /// </summary>
    private void EnqueuePendingTaskStateChange(RuntimeWorkspaceTabViewModel runtimeTab, RuntimeExecutionTaskId taskId, RuntimeExecutionTaskState state, RuntimeExecutionTaskOutcome? outcome)
    {
        bool shouldPostFlush;
        DateTime postedAtUtc = DateTime.UtcNow;
        lock (_pendingTaskStateSyncRoot)
        {
            if (!_pendingTaskStateChanges.TryGetValue(runtimeTab, out HashSet<RuntimeExecutionTaskId>? pendingTaskIds))
            {
                pendingTaskIds = new HashSet<RuntimeExecutionTaskId>();
                _pendingTaskStateChanges[runtimeTab] = pendingTaskIds;
            }

            pendingTaskIds.Add(taskId);
            shouldPostFlush = _taskStateFlushQueuedTabs.Add(runtimeTab);
        }

        if (!shouldPostFlush)
        {
            return;
        }

        Dispatcher.UIThread.Post(() => FlushPendingTaskStateChanges(runtimeTab, postedAtUtc, state, outcome));
    }

    /// <summary>
    /// Applies one queued batch of task-state changes for a runtime tab on the UI thread.
    /// </summary>
    private void FlushPendingTaskStateChanges(RuntimeWorkspaceTabViewModel runtimeTab, DateTime postedAtUtc, RuntimeExecutionTaskState latestState, RuntimeExecutionTaskOutcome? latestOutcome)
    {
        List<RuntimeExecutionTaskId> pendingTaskIds;
        lock (_pendingTaskStateSyncRoot)
        {
            _taskStateFlushQueuedTabs.Remove(runtimeTab);
            if (!_pendingTaskStateChanges.Remove(runtimeTab, out HashSet<RuntimeExecutionTaskId>? pendingTaskIdSet) || pendingTaskIdSet.Count == 0)
            {
                return;
            }

            pendingTaskIds = pendingTaskIdSet.ToList();
        }

        if (!_attachedSessions.ContainsKey(runtimeTab))
        {
            return;
        }

        using PerformanceActivityScope uiActivity = CreateDispatcherPostedActivity(
            "ExecutionWorkspace.TaskStateChanged.Dispatch",
            runtimeTab,
            postedAtUtc,
            extraTags: activity => activity
                .SetTag("task.batch.count", pendingTaskIds.Count.ToString())
                .SetTag("task.id", pendingTaskIds[^1].Value)
                .SetTag("task.state", latestState.ToString())
                .SetTag("task.outcome", latestOutcome?.ToString() ?? string.Empty));

        /* Task state alone does not change which log stream is selected. Selected-log scope still rebuilds on true
           selection, tab, and graph-structure changes, while this batch flush only refreshes the rolled-up metrics that
           the selected runtime header reads from the affected task subtree. */
        runtimeTab.RefreshTaskMetrics(pendingTaskIds);
        if (ReferenceEquals(SelectedRuntimeTab, runtimeTab))
        {
            RaisePropertyChanged(nameof(SelectedRuntimeMetrics));
        }
    }

    /// <summary>
    /// Drops any queued task-state flush for a runtime tab that is being cleared or removed.
    /// </summary>
    private void RemovePendingTaskStateChanges(RuntimeWorkspaceTabViewModel runtimeTab)
    {
        lock (_pendingTaskStateSyncRoot)
        {
            _pendingTaskStateChanges.Remove(runtimeTab);
            _taskStateFlushQueuedTabs.Remove(runtimeTab);
        }
    }

    /// <summary>
    /// Queues one structural graph refresh for the provided runtime tab so bursts of child-task insertion collapse into
    /// one UI-thread rebuild instead of posting one dispatcher callback per graph mutation.
    /// </summary>
    private void EnqueuePendingGraphRefresh(RuntimeWorkspaceTabViewModel runtimeTab)
    {
        bool shouldPostRefresh;
        lock (_pendingGraphRefreshSyncRoot)
        {
            shouldPostRefresh = _pendingGraphRefreshTabs.Add(runtimeTab);
        }

        if (!shouldPostRefresh)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            lock (_pendingGraphRefreshSyncRoot)
            {
                if (!_pendingGraphRefreshTabs.Remove(runtimeTab))
                {
                    return;
                }
            }

            /* Closing a tab removes its session before the posted callback runs. Re-check that the tab still owns a live
               attached session so queued refreshes quietly disappear instead of rebuilding a tab that no longer exists. */
            if (!_attachedSessions.ContainsKey(runtimeTab))
            {
                return;
            }

            RefreshRuntimeSessionGraph(runtimeTab);
        });
    }

    /// <summary>
    /// Drops any queued structural graph refresh for a runtime tab that is being torn down.
    /// </summary>
    private void RemovePendingGraphRefresh(RuntimeWorkspaceTabViewModel runtimeTab)
    {
        lock (_pendingGraphRefreshSyncRoot)
        {
            _pendingGraphRefreshTabs.Remove(runtimeTab);
        }
    }

    /// <summary>
    /// Seeds the application-log tab from the shared process-wide log stream and keeps listening for new lines.
    /// </summary>
    private void AttachApplicationLogStream()
    {
        HookGraphSelection(ApplicationLogTab);
        AttachLogStream(ApplicationLogTab, ApplicationLogService.LogStream);
    }

    /// <summary>
    /// Attaches the aggregate log stream for one execution session. Task and subtree views are rebuilt by filtering the
    /// session-wide stream so hierarchical selections stay correct even when descendant tasks are created dynamically.
    /// </summary>
    private void AttachSessionLogs(RuntimeWorkspaceTabViewModel runtimeTab, RuntimeExecutionSession session)
    {
        AttachLogStream(runtimeTab, session.Logs.Stream);
    }

    /// <summary>
    /// Attaches one log stream to a workspace tab and seeds the currently visible log pane from its buffered entries.
    /// </summary>
    private void AttachLogStream(RuntimeWorkspaceTabViewModel runtimeTab, ILogStream logStream)
    {
        _attachedLogStreams[runtimeTab] = logStream;
        RebuildTabSelectedLogEntries(runtimeTab);
        // Queue raw events for every tab so visibility can be evaluated from current UI state when the dispatcher flushes.
        logStream.EntryAdded += entry => EnqueuePendingLogEntry(runtimeTab, entry);
    }

    /// <summary>
    /// Hooks the graph selection so the details pane and scoped log stream switch immediately when the user clicks a
    /// different node on the canvas.
    /// </summary>
    private void HookGraphSelection(RuntimeWorkspaceTabViewModel runtimeTab)
    {
        runtimeTab.Graph.PropertyChanged += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.PropertyName) &&
                !string.Equals(args.PropertyName, nameof(ExecutionGraphViewModel.SelectedNode), StringComparison.Ordinal))
            {
                return;
            }

            RebuildTabSelectedLogEntries(runtimeTab);
            if (ReferenceEquals(SelectedRuntimeTab, runtimeTab))
            {
                RaiseSelectedGraphSelectionStateChanged();
            }
        };
    }

    /// <summary>
    /// Rebuilds the selected log pane contents for one workspace tab from the appropriate aggregate or task-scoped log
    /// stream.
    /// </summary>
    private void RebuildTabSelectedLogEntries(RuntimeWorkspaceTabViewModel runtimeTab)
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionWorkspace.RebuildSelectedLogEntries")
            .SetTag("tab.id", runtimeTab.Id)
            .SetTag("tab.title", runtimeTab.Title)
            .SetTag("tab.kind", runtimeTab.Kind.ToString());

        if (runtimeTab.IsApplicationLog)
        {
            List<LogEvent> applicationEntries = ApplicationLogService.LogStream.Entries
                .Where(entry => ApplicationLogThresholdSettings.AllowsDisplay(LogLevelInterop.ToMicrosoftLogLevel(entry.Level)))
                .ToList();
            activity.SetTag("log.source", "application")
                .SetTag("selected.task.count", 0)
                .SetTag("session.entry.count", applicationEntries.Count)
                .SetTag("visible.entry.count", applicationEntries.Count);
            runtimeTab.SetSelectedLogEntries(applicationEntries);
            return;
        }

        if (runtimeTab.Session == null)
        {
            activity.SetTag("log.source", "none")
                .SetTag("selected.task.count", 0)
                .SetTag("session.entry.count", 0)
                .SetTag("visible.entry.count", 0);
            runtimeTab.SetSelectedLogEntries(Array.Empty<LogEvent>());
            return;
        }

        int sessionEntryCount = runtimeTab.Session.Logs.Stream.Entries.Count;
        IReadOnlyList<LogEvent> visibleEntries = runtimeTab.GetSelectedScopedLogEntries(
            applyActiveFilters: true,
            out string logSource,
            out int selectedTaskCount);
        activity.SetTag("log.source", logSource)
            .SetTag("selected.task.count", selectedTaskCount)
            .SetTag("session.entry.count", sessionEntryCount)
            .SetTag("visible.entry.count", visibleEntries.Count);
        runtimeTab.SetSelectedLogEntries(visibleEntries);
    }

    /// <summary>
    /// Buffers one raw event so high-volume output does not schedule one dispatcher callback per line.
    /// </summary>
    private void EnqueuePendingLogEntry(RuntimeWorkspaceTabViewModel runtimeTab, LogEvent entry)
    {
        bool queueFlushStart;
        lock (_pendingLogSyncRoot)
        {
            if (!_pendingLogEntries.TryGetValue(runtimeTab, out Queue<LogEvent>? pendingEntries))
            {
                pendingEntries = new Queue<LogEvent>();
                _pendingLogEntries[runtimeTab] = pendingEntries;
            }

            pendingEntries.Enqueue(entry);
            queueFlushStart = !_pendingLogFlushTimer.IsEnabled && !_isPendingLogFlushStartQueued;
            if (queueFlushStart)
            {
                _isPendingLogFlushStartQueued = true;
            }
        }

        if (!queueFlushStart)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            lock (_pendingLogSyncRoot)
            {
                _isPendingLogFlushStartQueued = false;
                if (_pendingLogEntries.Count == 0)
                {
                    return;
                }
            }

            if (!_pendingLogFlushTimer.IsEnabled)
            {
                _pendingLogFlushTimer.Start();
            }
        });
    }

    /// <summary>
    /// Drops any queued log lines for a workspace tab that is being cleared or removed.
    /// </summary>
    private void RemovePendingLogEntries(RuntimeWorkspaceTabViewModel runtimeTab)
    {
        bool shouldStopTimer;
        lock (_pendingLogSyncRoot)
        {
            _pendingLogEntries.Remove(runtimeTab);
            shouldStopTimer = _pendingLogEntries.Count == 0;
        }

        if (shouldStopTimer && _pendingLogFlushTimer.IsEnabled)
        {
            _pendingLogFlushTimer.Stop();
        }
    }

    /// <summary>
    /// Flushes pending log updates onto the selected log pane in bounded incremental batches.
    /// </summary>
    private void HandlePendingLogFlushTimerTick(object? sender, EventArgs e)
    {
        Dictionary<RuntimeWorkspaceTabViewModel, List<LogEvent>> pendingEntriesByTab = DrainPendingLogEntries(out bool hasMorePendingEntries);
        foreach ((RuntimeWorkspaceTabViewModel runtimeTab, List<LogEvent> pendingEntries) in pendingEntriesByTab)
        {
            // Hidden tabs read their complete authoritative stream when selected, so their drained UI batches need no work.
            if (!ReferenceEquals(SelectedRuntimeTab, runtimeTab))
            {
                continue;
            }

            using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionWorkspace.AppendSelectedLogEntries")
                .SetTag("tab.id", runtimeTab.Id)
                .SetTag("tab.title", runtimeTab.Title)
                .SetTag("tab.kind", runtimeTab.Kind.ToString())
                .SetTag("pending.entry.count", pendingEntries.Count);

            ILogStream logStream = _attachedLogStreams[runtimeTab];
            List<LogEvent> currentEntries = pendingEntries
                .Where(logStream.Contains)
                .ToList();
            IReadOnlyList<LogEvent> visibleEntries = runtimeTab.GetVisibleSelectedLogEntries(currentEntries);
            runtimeTab.AppendSelectedLogEntries(visibleEntries);

            activity.SetTag("visible.entry.count", visibleEntries.Count)
                .SetTag("resulting.visible.entry.count", runtimeTab.SelectedLogEntries.Count);
        }

        if (!hasMorePendingEntries)
        {
            _pendingLogFlushTimer.Stop();
        }
    }

    /// <summary>
    /// Drains bounded tab-local event batches while preserving each source stream's queued order.
    /// </summary>
    private Dictionary<RuntimeWorkspaceTabViewModel, List<LogEvent>> DrainPendingLogEntries(out bool hasMorePendingEntries)
    {
        Dictionary<RuntimeWorkspaceTabViewModel, List<LogEvent>> drainedEntries = new();
        lock (_pendingLogSyncRoot)
        {
            int remainingBudget = MaxLogEntriesPerFlush;
            foreach ((RuntimeWorkspaceTabViewModel runtimeTab, Queue<LogEvent> pendingEntries) in _pendingLogEntries.ToList())
            {
                if (remainingBudget == 0)
                {
                    break;
                }

                int entriesToDrain = Math.Min(remainingBudget, pendingEntries.Count);
                if (entriesToDrain == 0)
                {
                    continue;
                }

                List<LogEvent> tabEntries = new(entriesToDrain);
                for (int index = 0; index < entriesToDrain; index++)
                {
                    tabEntries.Add(pendingEntries.Dequeue());
                }

                drainedEntries[runtimeTab] = tabEntries;
                if (pendingEntries.Count == 0)
                {
                    _pendingLogEntries.Remove(runtimeTab);
                }

                remainingBudget -= entriesToDrain;
            }

            hasMorePendingEntries = _pendingLogEntries.Count > 0;
        }

        return drainedEntries;
    }

    /// <summary>
    /// Creates one activity for a dispatcher-posted callback and records how long the work sat in the UI queue before it ran.
    /// </summary>
    private static PerformanceActivityScope CreateDispatcherPostedActivity(string activityName, RuntimeWorkspaceTabViewModel runtimeTab, DateTime postedAtUtc, Func<PerformanceActivityScope, PerformanceActivityScope>? extraTags = null)
    {
        PerformanceActivityScope activity = PerformanceTelemetry.StartActivity(activityName)
            .SetTag("tab.id", runtimeTab.Id)
            .SetTag("tab.title", runtimeTab.Title)
            .SetTag("dispatch.queue.delay_ms", (DateTime.UtcNow - postedAtUtc).TotalMilliseconds.ToString("0"));
        return extraTags != null ? extraTags(activity) : activity;
    }

    /// <summary>
    /// Refreshes the visible session durations once per second while any runtime session remains active.
    /// </summary>
    private void HandleRuntimeDurationTimerTick(object? sender, EventArgs e)
    {
        /* The selected TIME pill and graph metric strips now come from live session task timings rather than from log
           activity. Refresh them once per second while any execution session remains active so long-running tasks keep
           counting up even during quiet periods with no new output. */
        List<RuntimeWorkspaceTabViewModel> runtimeTabs = RuntimeTabs.Where(tab => tab.Session != null).ToList();
        int runningTabCount = runtimeTabs.Count(tab => tab.IsRunning);
        if (SelectedRuntimeTab?.Session != null)
        {
            SelectedRuntimeTab.RefreshLiveTaskDurations();
            RaisePropertyChanged(nameof(SelectedRuntimeMetrics));
        }

        /* The sidebar shows the total duration of every session. Refresh only the root task of the sessions that are not
           selected, because none of their other tasks are visible. */
        foreach (RuntimeWorkspaceTabViewModel tab in runtimeTabs.Where(tab => tab.IsRunning && !ReferenceEquals(tab, SelectedRuntimeTab)))
        {
            tab.RefreshTaskMetrics(new[] { tab.RootTask.Id });
        }

        bool shouldStopTimer = runningTabCount == 0;
        if (shouldStopTimer)
        {
            _runtimeDurationTimer.Stop();
        }
    }

    /// <summary>
    /// Forwards the currently selected tab's property changes into the workspace-level derived-property invalidation path.
    /// </summary>
    private void HandleObservedRuntimeTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        HandleSelectedRuntimeTabPropertyChanged(e.PropertyName);
    }

    /// <summary>
    /// Mirrors selected runtime-tab property changes into the derived workspace properties used by the active bindings.
    /// </summary>
    private void HandleSelectedRuntimeTabPropertyChanged(string? propertyName)
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionWorkspace.HandleSelectedRuntimeTabPropertyChanged")
            .SetTag("property.name", propertyName ?? string.Empty);
        if (string.IsNullOrWhiteSpace(propertyName))
        {
            activity.SetTag("action", "RaiseSelectionStateChanged");
            RaiseSelectionStateChanged();
            return;
        }

        if (string.Equals(propertyName, nameof(RuntimeWorkspaceTabViewModel.SelectedLogEntries), StringComparison.Ordinal))
        {
            activity.SetTag("action", "RaiseSelectedRuntimeLogEntries");
            RaiseSelectedRuntimeLogStateChanged();
            return;
        }

        if (string.Equals(propertyName, nameof(RuntimeWorkspaceTabViewModel.IsWarningLogFilterActive), StringComparison.Ordinal) ||
            string.Equals(propertyName, nameof(RuntimeWorkspaceTabViewModel.IsErrorLogFilterActive), StringComparison.Ordinal))
        {
            activity.SetTag("action", "RaiseSelectedRuntimeSeverityFilters");
            RaiseWorkspaceProperties(
                "ExecutionWorkspace.RaiseSelectedRuntimeSeverityFilters",
                nameof(IsSelectedRuntimeWarningLogFilterActive),
                nameof(IsSelectedRuntimeErrorLogFilterActive));
            return;
        }

        if (string.Equals(propertyName, nameof(RuntimeWorkspaceTabViewModel.IsRunning), StringComparison.Ordinal))
        {
            activity.SetTag("action", "RaiseSelectedRuntimeHeaderState");
            RaiseSelectedRuntimeHeaderStateChanged();
            return;
        }

        activity.SetTag("action", "NoWorkspaceDerivedChange");
    }

    /// <summary>
    /// Raises change notifications for all derived state shown by the runtime workspace.
    /// </summary>
    private void RaiseSelectionStateChanged()
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionWorkspace.RaiseSelectionStateChanged")
            .SetTag("selected.tab.id", SelectedRuntimeTab?.Id ?? string.Empty)
            .SetTag("selected.tab.kind", SelectedRuntimeTab?.Kind.ToString() ?? string.Empty)
            .SetTag("selected.tab.shows_graph", SelectedRuntimeTab?.ShowsGraph ?? false)
            .SetTag("selected.tab.shows_log", SelectedRuntimeTab?.ShowsLog ?? false)
            .SetTag("selected.tab.shows_metrics", SelectedRuntimeTab?.ShowsRuntimeMetrics ?? false);

        RaiseWorkspaceProperties(
            "ExecutionWorkspace.RaiseSelectionStateChanged.Properties",
            nameof(IsSetupSelected),
            nameof(IsRunning),
            nameof(SelectedRuntimeMetrics),
            nameof(SelectedRuntimeLogEntries),
            nameof(IsSelectedRuntimeWarningLogFilterActive),
            nameof(IsSelectedRuntimeErrorLogFilterActive),
            nameof(SelectedRuntimeLogSourceId),
            nameof(ShowSelectedRuntimeMetrics));
    }

    /// <summary>
    /// Raises one targeted set of workspace properties and records which derived values were invalidated.
    /// </summary>
    private void RaiseWorkspaceProperties(string activityName, params string[] propertyNames)
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity(activityName)
            .SetTag("property.count", propertyNames.Length)
            .SetTag("property.names", string.Join(",", propertyNames));
        foreach (string propertyName in propertyNames)
        {
            RaisePropertyChanged(propertyName);
        }
    }

    /// <summary>
    /// Raises the selected-tab header properties whose values depend on the selected runtime tab and its session state.
    /// </summary>
    private void RaiseSelectedRuntimeHeaderStateChanged()
    {
        RaiseWorkspaceProperties(
            "ExecutionWorkspace.RaiseSelectedRuntimeHeaderStateChanged",
            nameof(IsRunning),
            nameof(SelectedRuntimeMetrics));
    }

    /// <summary>
    /// Raises the selected log pane entries without invalidating unrelated header or selection state.
    /// </summary>
    private void RaiseSelectedRuntimeLogStateChanged()
    {
        RaiseWorkspaceProperties(
            "ExecutionWorkspace.RaiseSelectedRuntimeLogStateChanged",
            nameof(SelectedRuntimeLogEntries),
            nameof(IsSelectedRuntimeWarningLogFilterActive),
            nameof(IsSelectedRuntimeErrorLogFilterActive));
    }

    /// <summary>
    /// Raises the selected graph-driven properties after node selection or graph structure changes affect the scoped log
    /// stream or selected-task metrics.
    /// </summary>
    private void RaiseSelectedGraphSelectionStateChanged()
    {
        RaiseWorkspaceProperties(
            "ExecutionWorkspace.RaiseSelectedGraphSelectionStateChanged",
            nameof(SelectedRuntimeMetrics),
            nameof(SelectedRuntimeLogEntries),
            nameof(IsSelectedRuntimeWarningLogFilterActive),
            nameof(IsSelectedRuntimeErrorLogFilterActive),
            nameof(SelectedRuntimeLogSourceId));
    }

    /// <summary>
    /// Creates the permanent workspace tab used for application-level logs.
    /// </summary>
    private RuntimeWorkspaceTabViewModel CreateApplicationLogTab()
    {
        return new RuntimeWorkspaceTabViewModel(
            id: "application-log",
            title: "App Log",
            subtitle: string.Empty,
            kind: RuntimeWorkspaceTabKind.ApplicationLog,
            presentation: new RuntimeWorkspaceTabPresentation(showGraph: false, showLog: true, showRuntimeMetrics: false),
            graph: CreateExecutionGraphViewModel());
    }

    /// <summary>
    /// Creates the permanent workspace tab used for the application settings.
    /// </summary>
    private RuntimeWorkspaceTabViewModel CreateSettingsTab()
    {
        return new RuntimeWorkspaceTabViewModel(
            id: "settings",
            title: "Settings",
            subtitle: string.Empty,
            kind: RuntimeWorkspaceTabKind.Settings,
            presentation: new RuntimeWorkspaceTabPresentation(showGraph: false, showLog: false, showRuntimeMetrics: false),
            graph: CreateExecutionGraphViewModel());
    }

    /// <summary>
    /// Creates the permanent plan-preview workspace tab.
    /// </summary>
    private RuntimeWorkspaceTabViewModel CreatePlanPreviewTab()
    {
        RuntimeWorkspaceTabViewModel planTab = new(
            id: "plan-preview",
            title: "Plan",
            subtitle: "Current selection preview",
            kind: RuntimeWorkspaceTabKind.PlanPreview,
            presentation: new RuntimeWorkspaceTabPresentation(showGraph: true, showLog: false, showRuntimeMetrics: false),
            graph: CreateExecutionGraphViewModel());
        return planTab;
    }

    /// <summary>
    /// Creates one graph view model that starts with the current global hidden-task reveal preference.
    /// </summary>
    private ExecutionGraphViewModel CreateExecutionGraphViewModel()
    {
        ExecutionGraphViewModel graph = new();
        graph.SetRevealHiddenTasks(_applicationSettingsService.Settings.RevealHiddenTasks);
        return graph;
    }

    /// <summary>
    /// Refreshes all open graph and log tabs when a global display-facing setting changes.
    /// </summary>
    private void HandleApplicationSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        bool propertyMatches(string propertyName)
        {
            return string.Equals(e.PropertyName, propertyName, StringComparison.Ordinal);
        }

        bool propertyNameSpecified = !string.IsNullOrWhiteSpace(e.PropertyName);
        bool revealHiddenTasksChanged = !propertyNameSpecified || propertyMatches(nameof(LocalAutomation.Application.ApplicationSettings.RevealHiddenTasks));
        bool displayLogLevelChanged = !propertyNameSpecified || propertyMatches(nameof(LocalAutomation.Application.ApplicationSettings.DisplayMinimumLogLevel));
        if (!revealHiddenTasksChanged && !displayLogLevelChanged)
        {
            return;
        }

        bool revealHiddenTasks = _applicationSettingsService.Settings.RevealHiddenTasks;
        foreach (RuntimeWorkspaceTabViewModel tab in RuntimeTabs)
        {
            if (revealHiddenTasksChanged)
            {
                tab.Graph.SetRevealHiddenTasks(revealHiddenTasks);
            }

            if (displayLogLevelChanged && tab.ShowsLog)
            {
                RebuildTabSelectedLogEntries(tab);
            }
        }

        RaiseSelectionStateChanged();
    }

}
