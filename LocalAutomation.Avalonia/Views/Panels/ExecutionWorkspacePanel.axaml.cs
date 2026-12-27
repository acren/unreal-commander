using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using LocalAutomation.Avalonia.Controls;
using LocalAutomation.Avalonia.ViewModels;
using LocalAutomation.Core;

namespace LocalAutomation.Avalonia.Views.Panels;

/// <summary>
/// Hosts the selected workspace item, graph selection, and termination actions while delegating log-view behavior to the
/// reusable log-viewer control.
/// </summary>
public partial class ExecutionWorkspacePanel : UserControl
{
    // Holds only the row targeted by the active log context request.
    private LogEntryViewModel? _contextLogEntry;
    // Provides direct access to the task action whose availability follows the targeted row.
    private readonly MenuItem _goToTaskMenuItem;
    private ExecutionWorkspaceViewModel? _observedViewModel;

    /// <summary>
    /// Initializes the runtime panel.
    /// </summary>
    public ExecutionWorkspacePanel()
    {
        InitializeComponent();

        // Both task views share one controller, so the same task offers the same context actions in each view.
        ExecutionGraphNodeContextMenuController nodeContextMenuController = new(
            getClipboard: () => TopLevel.GetTopLevel(this)?.Clipboard,
            setStatus: message => ViewModel.SetStatus(message),
            getCurrentSessionLog: () => ViewModel.SelectedRuntimeTab?.Session?.Logs);
        ExecutionGraphCanvas.SetNodeContextMenuController(nodeContextMenuController);
        TaskTable.SetNodeContextMenuController(nodeContextMenuController);
        GraphHost.EffectiveViewportChanged += HandleGraphHostEffectiveViewportChanged;

        // The action has no name in the markup, so its position as the first menu item identifies it.
        _goToTaskMenuItem = LogHost.ContextMenu?.Items.OfType<MenuItem>().FirstOrDefault()
            ?? throw new InvalidOperationException($"{nameof(ExecutionWorkspacePanel)} requires the Go to task context action.");
        AddHandler(ExecutionMetricsStrip.WarningFilterClickedEvent, HandleWarningFilterClicked);
        AddHandler(ExecutionMetricsStrip.ErrorFilterClickedEvent, HandleErrorFilterClicked);
        DataContextChanged += HandleDataContextChanged;
    }

    /// <summary>
    /// Gets the runtime panel view model backing this panel.
    /// </summary>
    private ExecutionWorkspaceViewModel ViewModel => (ExecutionWorkspaceViewModel)DataContext!;

    /// <summary>
    /// Cancels the current execution session when one is active.
    /// </summary>
    private async void Terminate_Click(object? sender, RoutedEventArgs e)
    {
        await ViewModel.CancelExecutionAsync();
    }

    /// <summary>
    /// Captures the rendered row under a native log context request and updates task-navigation availability.
    /// </summary>
    private void LogViewer_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        _contextLogEntry = e.Source is LogViewport viewport && e.TryGetPosition(viewport, out Point point)
            ? viewport.GetEntryAtPoint(point)
            : null;
        _goToTaskMenuItem.IsEnabled = _contextLogEntry?.ExecutionTaskId != null &&
            ViewModel.SelectedRuntimeTab?.Session != null;
    }

    /// <summary>
    /// Selects and frames the task associated with the targeted log row through the current graph owners.
    /// </summary>
    private void GoToTask_Click(object? sender, RoutedEventArgs e)
    {
        RuntimeWorkspaceTabViewModel? runtimeTab = ViewModel.SelectedRuntimeTab;
        /* Task identity and visible-ancestor resolution complete before any camera state changes, so stale navigation
           leaves both selection and the viewport untouched. */
        if (_contextLogEntry?.ExecutionTaskId is not { } taskId || runtimeTab?.Session == null ||
            !runtimeTab.Graph.TrySelectTask(taskId))
        {
            ViewModel.SetStatus("Task is unavailable.");
            return;
        }

        // Each task view reveals the selected task from its own layout state.
        bool isTaskVisible = ViewModel.IsGraphViewSelected
            ? ExecutionGraphCanvas.TryFrameSelectedNode()
            : TaskTable.TryScrollToSelectedTask();
        if (!isTaskVisible)
        {
            ViewModel.SetStatus("The task view is unavailable.");
        }
    }

    /// <summary>
    /// Clears the currently selected runtime log from the context menu.
    /// </summary>
    private void ClearLog_Click(object? sender, RoutedEventArgs e)
    {
        ViewModel.ClearSelectedRuntimeLog();
    }

    /// <summary>
    /// Routes WARN badge clicks from the header or graph metric strips into the selected runtime log filter state.
    /// </summary>
    private void HandleWarningFilterClicked(object? sender, RoutedEventArgs e)
    {
        RouteMetricFilterClick(e, toggleWarningFilter: true);
    }

    /// <summary>
    /// Routes ERR badge clicks from the header or graph metric strips into the selected runtime log filter state.
    /// </summary>
    private void HandleErrorFilterClicked(object? sender, RoutedEventArgs e)
    {
        RouteMetricFilterClick(e, toggleWarningFilter: false);
    }

    /// <summary>
    /// Applies header badge clicks to the selected tab and graph badge clicks to the clicked node's log scope first.
    /// </summary>
    private void RouteMetricFilterClick(RoutedEventArgs e, bool toggleWarningFilter)
    {
        if (DataContext is not ExecutionWorkspaceViewModel viewModel || e.Source is not Control sourceControl)
        {
            return;
        }

        // The header badge has no graph node, so its click keeps the current log scope.
        viewModel.ToggleRuntimeSeverityFilter(sourceControl.DataContext as ExecutionNodeViewModel, toggleWarningFilter);
        e.Handled = true;
    }

    /// <summary>
    /// Recomputes the shared graph/log host layout whenever the selected workspace tab or panel data context changes.
    /// </summary>
    private void HandleDataContextChanged(object? sender, System.EventArgs e)
    {
        if (_observedViewModel != null)
        {
            _observedViewModel.PropertyChanged -= HandleViewModelPropertyChanged;
        }

        _observedViewModel = DataContext as ExecutionWorkspaceViewModel;
        if (_observedViewModel != null)
        {
            _observedViewModel.PropertyChanged += HandleViewModelPropertyChanged;
        }

        UpdateWorkspaceLayout();
    }

    /// <summary>
    /// Refreshes the shared workspace layout only when the selected workspace tab changes.
    /// </summary>
    private void HandleViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        /* Workspace layout is a pure function of the selected tab's kind. Log-entry churn and log-source
           switches update the mounted LogViewer directly through binding and do not change whether the shared hosts are
           in graph-only, log-only, or split mode. */
        if (string.IsNullOrWhiteSpace(e.PropertyName) ||
            e.PropertyName == nameof(ExecutionWorkspaceViewModel.SelectedRuntimeTab))
        {
            using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionWorkspacePanel.HandleViewModelPropertyChanged")
                .SetTag("property.name", e.PropertyName ?? string.Empty);
            UpdateWorkspaceLayout();
        }
    }

    /// <summary>
    /// Applies the selected tab's graph/log presentation to the shared hosts so the panel keeps only one graph canvas
    /// and one log viewer alive while still switching between split and full-width layouts.
    /// </summary>
    private void UpdateWorkspaceLayout()
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionWorkspacePanel.UpdateWorkspaceLayout");
        RuntimeWorkspaceTabViewModel? selectedTab = (DataContext as ExecutionWorkspaceViewModel)?.SelectedRuntimeTab;
        bool showsGraph = selectedTab?.ShowsGraph == true;
        bool showsLog = selectedTab?.ShowsLog == true;
        bool usesSplitWorkspace = showsGraph && showsLog;
        activity.SetTag("selected.tab.id", selectedTab?.Id ?? string.Empty)
            .SetTag("selected.tab.kind", selectedTab?.Kind.ToString() ?? string.Empty)
            .SetTag("shows.graph", showsGraph)
            .SetTag("shows.log", showsLog)
            .SetTag("uses.split_workspace", usesSplitWorkspace);

        GraphHost.IsVisible = showsGraph;
        Grid.SetColumnSpan(GraphHost, usesSplitWorkspace ? 1 : 3);

        /* The splitter exists only for the true split workspace. Full-width modes keep the single surviving host clean
           and uninterrupted instead of leaving behind an inert divider gutter. */
        GraphLogSplitter.IsVisible = usesSplitWorkspace;

        LogHost.IsVisible = showsLog;
        Grid.SetColumn(LogHost, usesSplitWorkspace ? 2 : 0);
        Grid.SetColumnSpan(LogHost, usesSplitWorkspace ? 1 : 3);
    }

    /// <summary>
    /// Keeps the view switch and the table headings at the top of the visible area while a surrounding page scrolls. In a
    /// session the host is always fully visible, so the offset is zero.
    /// </summary>
    private void HandleGraphHostEffectiveViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        // Stop at the last row, so the headings leave the page together with the table.
        double maximumOffset = Math.Max(0, ((Control)sender!).Bounds.Height - ExecutionTaskTableView.HeadingHeight);
        TranslateTransform offset = new(0, Math.Clamp(e.EffectiveViewport.Y, 0, maximumOffset));
        ViewSwitch.RenderTransform = offset;
        TaskTable.SetHeadingTransform(offset);
    }
}
