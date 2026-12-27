using System;
using System.Linq;
using LocalAutomation.Application;
using LocalAutomation.Avalonia.Collections;
using LocalAutomation.Core;
using LocalAutomation.Runtime;
using Microsoft.Extensions.Logging;
using Serilog.Events;
using RuntimeExecutionSession = LocalAutomation.Runtime.ExecutionSession;
using RuntimeExecutionTask = LocalAutomation.Runtime.ExecutionTask;
using RuntimeExecutionTaskId = LocalAutomation.Runtime.ExecutionTaskId;
using RuntimeExecutionTaskMetrics = LocalAutomation.Runtime.ExecutionTaskMetrics;
using RuntimeExecutionTaskOutcome = LocalAutomation.Runtime.ExecutionTaskOutcome;

namespace LocalAutomation.Avalonia.ViewModels;

/// <summary>
/// Represents one execution-workspace tab, including the app log, the live plan preview, or a specific execution
/// session with graph state and scoped output.
/// </summary>
public sealed class RuntimeWorkspaceTabViewModel : ViewModelBase
{
    private bool _isSelected;
    // The active warning filter belongs to this tab so execution sessions keep independent log filter choices.
    private bool _isWarningLogFilterActive;
    // The active error filter belongs to this tab and represents error plus critical log entries.
    private bool _isErrorLogFilterActive;
    // Tracks the raw event instances represented by the selected rows so rebuild and append paths cannot duplicate them.
    private readonly HashSet<LogEvent> _selectedLogEvents = new(ReferenceEqualityComparer.Instance);
    // Publishes bursty live output as one collection-add notification per dispatcher batch.
    private RangeObservableCollection<LogEntryViewModel> _selectedLogEntries = new();
    // Holds the shared task view models of this tab, which the graph nodes wrap.
    private readonly Dictionary<RuntimeExecutionTaskId, ExecutionTaskViewModel> _tasksById = new();

    /// <summary>
    /// Creates a workspace tab with the provided graph and optional execution session.
    /// </summary>
    public RuntimeWorkspaceTabViewModel(string id, string title, string subtitle, RuntimeWorkspaceTabKind kind, ExecutionGraphViewModel graph, RuntimeExecutionSession? session = null)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Title = title ?? throw new ArgumentNullException(nameof(title));
        Subtitle = subtitle ?? throw new ArgumentNullException(nameof(subtitle));
        Kind = kind;
        Graph = graph ?? throw new ArgumentNullException(nameof(graph));
        Session = session;

        /* Every graph-rendering tab now shares task VMs through its tab-owned registry. Attach the dictionary once here
           so both execution-session tabs and the always-present plan-preview tab can materialize graph nodes safely. */
        Graph.AttachTasks(_tasksById);
    }

    /// <summary>
    /// Gets the stable tab identifier.
    /// </summary>
    public string Id { get; }

    /// <summary>
    /// Gets the title shown in the sidebar and the workspace header.
    /// </summary>
    public string Title { get; }

    /// <summary>
    /// Gets the descriptive tab subtitle.
    /// </summary>
    public string Subtitle { get; }

    /// <summary>
    /// Gets the workspace-tab kind.
    /// </summary>
    public RuntimeWorkspaceTabKind Kind { get; }

    /// <summary>
    /// Gets the graph view model rendered inside the tab.
    /// </summary>
    public ExecutionGraphViewModel Graph { get; }

    /// <summary>
    /// Gets the backing execution session when this tab represents a live or completed run.
    /// </summary>
    public RuntimeExecutionSession? Session { get; }

    /// <summary>
    /// Gets the durable log file path for execution-session tabs when disk logging is available.
    /// </summary>
    public string? SessionLogFilePath => Session?.LogFilePath;

    /// <summary>
    /// Gets the log entries currently shown in the details pane for the selected graph node or current tab-wide log view.
    /// </summary>
    public RangeObservableCollection<LogEntryViewModel> SelectedLogEntries
    {
        get => _selectedLogEntries;
        private set => SetProperty(ref _selectedLogEntries, value);
    }

    /// <summary>
    /// Gets whether the tab's WARN badge currently filters the visible log pane to warning entries.
    /// </summary>
    public bool IsWarningLogFilterActive
    {
        get => _isWarningLogFilterActive;
        private set => SetProperty(ref _isWarningLogFilterActive, value);
    }

    /// <summary>
    /// Gets whether the tab's ERR badge currently filters the visible log pane to error and critical entries.
    /// </summary>
    public bool IsErrorLogFilterActive
    {
        get => _isErrorLogFilterActive;
        private set => SetProperty(ref _isErrorLogFilterActive, value);
    }

    /// <summary>
    /// Gets or sets whether the main area currently shows this item.
    /// </summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    /// <summary>
    /// Gets the task that spans the whole execution session, so its metrics describe the complete run. Only items with
    /// loaded tasks have one.
    /// </summary>
    public ExecutionTaskViewModel RootTask => _tasksById.Values.Single(task => task.ParentId == null);

    /// <summary>
    /// Gets whether this tab is the permanent application log tab.
    /// </summary>
    public bool IsApplicationLog => Kind == RuntimeWorkspaceTabKind.ApplicationLog;

    /// <summary>
    /// Gets whether this tab is the permanent plan-preview tab.
    /// </summary>
    public bool IsPlanPreview => Kind == RuntimeWorkspaceTabKind.PlanPreview;

    /// <summary>
    /// Gets whether the tab can be closed by the user.
    /// </summary>
    public bool CanClose => Kind == RuntimeWorkspaceTabKind.ExecutionSession;

    /// <summary>
    /// Gets whether the tab has a durable session log path that can be copied to the clipboard.
    /// </summary>
    public bool CanCopySessionLogPath => !string.IsNullOrWhiteSpace(SessionLogFilePath);

    /// <summary>
    /// Gets whether the tab represents a running execution session.
    /// </summary>
    public bool IsRunning => Session is { IsRunning: true };

    /// <summary>
    /// Gets whether this tab should render the execution graph pane.
    /// </summary>
    public bool ShowsGraph => Kind is RuntimeWorkspaceTabKind.PlanPreview or RuntimeWorkspaceTabKind.ExecutionSession;

    /// <summary>
    /// Gets whether this tab should render the log pane.
    /// </summary>
    public bool ShowsLog => Kind is RuntimeWorkspaceTabKind.ApplicationLog or RuntimeWorkspaceTabKind.ExecutionSession;

    /// <summary>
    /// Gets whether the selected-tab metrics should be shown for this tab.
    /// </summary>
    public bool ShowsRuntimeMetrics => Kind == RuntimeWorkspaceTabKind.ExecutionSession;

    /// <summary>
    /// Gets the semantic status rendered by the shared status-indicator control.
    /// </summary>
    public ExecutionTaskDisplayStatus SessionStatusForIndicator => Session?.IsRunning == true
        ? ExecutionTaskDisplayStatus.Running
        : Session?.Outcome == RuntimeExecutionTaskOutcome.Completed
            ? ExecutionTaskDisplayStatus.Completed
            : Session?.Outcome == RuntimeExecutionTaskOutcome.Failed
                ? ExecutionTaskDisplayStatus.Failed
                : Session?.Outcome == RuntimeExecutionTaskOutcome.Cancelled
                    ? ExecutionTaskDisplayStatus.Cancelled
                    : Session?.Outcome == RuntimeExecutionTaskOutcome.Interrupted
                        ? ExecutionTaskDisplayStatus.Interrupted
                    : ExecutionTaskDisplayStatus.Queued;

    /// <summary>
    /// Replaces the currently displayed log rows from an authoritative raw-event snapshot.
    /// </summary>
    public void SetSelectedLogEntries(IEnumerable<LogEvent> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        _selectedLogEvents.Clear();
        List<LogEntryViewModel> rows = CreateNewSelectedLogEntries(entries);
        RangeObservableCollection<LogEntryViewModel> selectedLogEntries = new();
        selectedLogEntries.AddRange(rows);
        SelectedLogEntries = selectedLogEntries;
    }

    /// <summary>
    /// Appends raw events that are not already represented by the selected collection.
    /// </summary>
    public void AppendSelectedLogEntries(IEnumerable<LogEvent> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        SelectedLogEntries.AddRange(CreateNewSelectedLogEntries(entries));
    }

    /// <summary>
    /// Returns the raw session-log entries visible for the current graph selection under the display threshold and the
    /// tab's active severity filters. A tab without a session has the log source "none" and no entries.
    /// </summary>
    public IReadOnlyList<LogEvent> GetSelectedScopedLogEntries(out string logSource, out int selectedTaskCount)
    {
        if (Session == null)
        {
            logSource = "none";
            selectedTaskCount = 0;
            return Array.Empty<LogEvent>();
        }

        IReadOnlyList<RuntimeExecutionTaskId> selectedTaskIds = Graph.GetSelectedLogTaskIds();
        logSource = selectedTaskIds.Count == 0 ? "session" : "selection";
        selectedTaskCount = selectedTaskIds.Count;
        return Session.Logs.GetScopedEvents(selectedTaskIds)
            .Where(MatchesActiveLogFilters)
            .ToList();
    }

    /// <summary>
    /// Filters one pending batch through the current tab source, task scope, display threshold, and severity policy.
    /// </summary>
    public IReadOnlyList<LogEvent> GetVisibleSelectedLogEntries(IEnumerable<LogEvent> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        IReadOnlyList<RuntimeExecutionTaskId> selectedTaskIds = Graph.GetSelectedLogTaskIds();
        return entries
            .Where(entry => IsSelectedLogEventVisible(entry, selectedTaskIds))
            .ToList();
    }

    /// <summary>
    /// Toggles the tab-local WARN severity filter used by the visible log pane.
    /// </summary>
    public void ToggleWarningLogFilter()
    {
        IsWarningLogFilterActive = !IsWarningLogFilterActive;
    }

    /// <summary>
    /// Toggles the tab-local ERR severity filter used by the visible log pane.
    /// </summary>
    public void ToggleErrorLogFilter()
    {
        IsErrorLogFilterActive = !IsErrorLogFilterActive;
    }

    /// <summary>
    /// Replaces the shared task view-model registry for this execution tab from the current plan snapshot.
    /// </summary>
    public void SetTasks(IEnumerable<RuntimeExecutionTask> tasks)
    {
        /* Runtime graph refreshes often add only a few child tasks at a time. Reuse existing task view models for stable
           task ids so structural refreshes do not resubscribe every visible task and force avoidable UI churn. */
        List<RuntimeExecutionTask> materializedTasks = tasks?.ToList() ?? new List<RuntimeExecutionTask>();
        foreach (RuntimeExecutionTaskId removedTaskId in _tasksById.Keys.Except(materializedTasks.Select(task => task.Id)).ToList())
        {
            _tasksById[removedTaskId].Dispose();
            _tasksById.Remove(removedTaskId);
        }

        foreach (RuntimeExecutionTask task in materializedTasks)
        {
            if (!_tasksById.ContainsKey(task.Id))
            {
                _tasksById[task.Id] = new ExecutionTaskViewModel(task);
            }
        }
    }

    /// <summary>
    /// Rebuilds all stored task metrics from the current runtime snapshot owned by the live execution tasks. Without a
    /// session the metrics are empty.
    /// </summary>
    public void RebuildMetricsFromSession()
    {
        // One shared timestamp keeps the durations of all tasks consistent.
        DateTimeOffset now = DateTimeOffset.Now;
        foreach (ExecutionTaskViewModel task in _tasksById.Values)
        {
            task.SetMetrics(Session?.GetTaskMetrics(task.Id, now) ?? RuntimeExecutionTaskMetrics.Empty);
        }
    }

    /// <summary>
    /// Refreshes the stored runtime metrics for the specified tasks and their ancestors after runtime state or log
    /// changes.
    /// </summary>
    public void RefreshTaskMetrics(IEnumerable<RuntimeExecutionTaskId> taskIds)
    {
        List<RuntimeExecutionTaskId> requestedTaskIds = taskIds?.ToList() ?? new List<RuntimeExecutionTaskId>();
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("RuntimeWorkspaceTab.RefreshTaskMetrics")
            .SetTag("tab.id", Id)
            .SetTag("tab.title", Title)
            .SetTag("requested.task.count", requestedTaskIds.Count)
            .SetTag("task.id", requestedTaskIds.Count > 0 ? requestedTaskIds[^1].Value : string.Empty);

        if (Session == null)
        {
            activity.SetTag("refresh.skipped", "MissingSession");
            return;
        }

        // One shared timestamp keeps the durations of all refreshed tasks consistent.
        DateTimeOffset now = DateTimeOffset.Now;
        HashSet<RuntimeExecutionTaskId> refreshedTaskIds = new();
        foreach (RuntimeExecutionTaskId taskId in requestedTaskIds)
        {
            if (!_tasksById.TryGetValue(taskId, out ExecutionTaskViewModel? taskViewModel))
            {
                continue;
            }

            RuntimeExecutionTask? currentTask = taskViewModel.Task;
            while (currentTask != null && refreshedTaskIds.Add(currentTask.Id))
            {
                if (_tasksById.TryGetValue(currentTask.Id, out ExecutionTaskViewModel? currentTaskViewModel))
                {
                    currentTaskViewModel.SetMetrics(Session.GetTaskMetrics(currentTask.Id, now));
                }

                currentTask = currentTask.Parent;
            }
        }

        activity.SetTag("refreshed.task.count", refreshedTaskIds.Count);
    }

    /// <summary>
    /// Projects events not already represented by the selected collection and records their raw identities.
    /// </summary>
    private List<LogEntryViewModel> CreateNewSelectedLogEntries(IEnumerable<LogEvent> entries)
    {
        List<LogEntryViewModel> rows = new();
        foreach (LogEvent entry in entries)
        {
            if (_selectedLogEvents.Add(entry))
            {
                rows.Add(new LogEntryViewModel(entry));
            }
        }

        return rows;
    }

    /// <summary>
    /// Returns whether one pending event belongs in the selected pane under the current tab state.
    /// </summary>
    private bool IsSelectedLogEventVisible(LogEvent entry, IReadOnlyCollection<RuntimeExecutionTaskId> selectedTaskIds)
    {
        if (IsApplicationLog)
        {
            return ApplicationLogThresholdSettings.AllowsDisplay(LogLevelInterop.ToMicrosoftLogLevel(entry.Level));
        }

        return Session != null &&
               MatchesActiveLogFilters(entry) &&
               Session.Logs.IsEventInScope(entry, selectedTaskIds);
    }

    /// <summary>
    /// Returns whether one raw log entry should remain visible under the global display threshold and the tab's active
    /// WARN and ERR filters.
    /// </summary>
    private bool MatchesActiveLogFilters(LogEvent entry)
    {
        LogLevel logLevel = LogLevelInterop.ToMicrosoftLogLevel(entry.Level);

        /* Without an active severity filter, only the display threshold applies. Unknown event levels map to
           LogLevel.None, so the error filter names its levels instead of using a minimum. */
        bool matchesSeverity = (!IsWarningLogFilterActive && !IsErrorLogFilterActive) ||
            (IsWarningLogFilterActive && logLevel == LogLevel.Warning) ||
            (IsErrorLogFilterActive && logLevel is LogLevel.Error or LogLevel.Critical);
        return matchesSeverity && ApplicationLogThresholdSettings.AllowsDisplay(logLevel);
    }

    /// <summary>
    /// Refreshes metrics for tasks whose lifecycle duration can still advance according to the runtime snapshot.
    /// </summary>
    public void RefreshLiveTaskDurations()
    {
        RefreshTaskMetrics(_tasksById.Values
            .Where(task => task.Task.StartedAt != null && task.Task.FinishedAt == null)
            .Select(task => task.Id));
    }

    /// <summary>
    /// Disposes every shared task view model owned by this tab.
    /// </summary>
    public void DisposeTasks()
    {
        foreach (ExecutionTaskViewModel task in _tasksById.Values)
        {
            task.Dispose();
        }

        _tasksById.Clear();
    }

    /// <summary>
    /// Raises the tab properties that change when the backing execution session transitions between runtime states.
    /// </summary>
    public void NotifyStateChanged()
    {
        RaisePropertyChanged(nameof(IsRunning));
        RaisePropertyChanged(nameof(SessionStatusForIndicator));
    }

}
