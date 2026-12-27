using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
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
    private readonly ExecutionGraphNodeContextMenuController _graphNodeContextMenuController;
    // Applies graph-owned viewport framing after successful log task navigation.
    private ExecutionGraphCanvas _executionGraphCanvas = null!;
    // Reveals the selected task after successful log task navigation while the table is shown.
    private ExecutionTaskTableView _taskTable = null!;
    // Moves with the visible area of a scrolling page, together with the table headings.
    private StackPanel _viewSwitch = null!;
    private Border? _graphHost;
    private GridSplitter? _graphLogSplitter;
    private Border? _logHost;
    // Holds only the row targeted by the active log context request.
    private LogEntryViewModel? _contextLogEntry;
    // Provides direct access to the task action whose availability follows the targeted row.
    private MenuItem _goToTaskMenuItem = null!;
    private ExecutionWorkspaceViewModel? _observedViewModel;

    /// <summary>
    /// Initializes the runtime panel.
    /// </summary>
    public ExecutionWorkspacePanel()
    {
        _graphNodeContextMenuController = new ExecutionGraphNodeContextMenuController(
            getClipboard: () => TopLevel.GetTopLevel(this)?.Clipboard,
            setStatus: message => ViewModel.SetStatus(message),
            getCurrentSessionLog: () => ViewModel.SelectedRuntimeTab?.Session?.Logs);
        InitializeComponent();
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
            ? _executionGraphCanvas.TryFrameSelectedNode()
            : _taskTable.TryScrollToSelectedTask();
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

        if (sourceControl.DataContext is ExecutionNodeViewModel graphNode)
        {
            if (toggleWarningFilter)
            {
                viewModel.ToggleGraphNodeWarningLogFilter(graphNode);
            }
            else
            {
                viewModel.ToggleGraphNodeErrorLogFilter(graphNode);
            }
        }
        else if (toggleWarningFilter)
        {
            viewModel.ToggleSelectedRuntimeWarningLogFilter();
        }
        else
        {
            viewModel.ToggleSelectedRuntimeErrorLogFilter();
        }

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
        /* Workspace layout is a pure function of the selected tab's presentation profile. Log-entry churn and log-source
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
        if (_graphHost == null || _graphLogSplitter == null || _logHost == null)
        {
            activity.SetTag("layout.skipped", "MissingHosts");
            return;
        }

        RuntimeWorkspaceTabViewModel? selectedTab = (DataContext as ExecutionWorkspaceViewModel)?.SelectedRuntimeTab;
        bool showsGraph = selectedTab?.ShowsGraph == true;
        bool showsLog = selectedTab?.ShowsLog == true;
        bool usesSplitWorkspace = showsGraph && showsLog;
        activity.SetTag("selected.tab.id", selectedTab?.Id ?? string.Empty)
            .SetTag("selected.tab.kind", selectedTab?.Kind.ToString() ?? string.Empty)
            .SetTag("shows.graph", showsGraph)
            .SetTag("shows.log", showsLog)
            .SetTag("uses.split_workspace", usesSplitWorkspace);

        _graphHost.IsVisible = showsGraph;
        Grid.SetColumn(_graphHost, 0);
        Grid.SetColumnSpan(_graphHost, usesSplitWorkspace ? 1 : 3);
        _graphHost.BorderThickness = new Thickness(0);

        /* The splitter exists only for the true split workspace. Full-width modes keep the single surviving host clean
           and uninterrupted instead of leaving behind an inert divider gutter. */
        _graphLogSplitter.IsVisible = usesSplitWorkspace;

        _logHost.IsVisible = showsLog;
        Grid.SetColumn(_logHost, usesSplitWorkspace ? 2 : 0);
        Grid.SetColumnSpan(_logHost, usesSplitWorkspace ? 1 : 3);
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
        _viewSwitch.RenderTransform = offset;
        _taskTable.SetHeadingTransform(offset);
    }

    /// <summary>
    /// Loads the compiled Avalonia markup for the execution workspace panel.
    /// </summary>
    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
        _executionGraphCanvas = this.FindControl<ExecutionGraphCanvas>("ExecutionGraphCanvas")
            ?? throw new InvalidOperationException($"{nameof(ExecutionWorkspacePanel)} requires the ExecutionGraphCanvas control.");
        _executionGraphCanvas.SetNodeContextMenuController(_graphNodeContextMenuController);
        _taskTable = this.FindControl<ExecutionTaskTableView>("TaskTable")
            ?? throw new InvalidOperationException($"{nameof(ExecutionWorkspacePanel)} requires the TaskTable control.");
        _taskTable.SetNodeContextMenuController(_graphNodeContextMenuController);
        _viewSwitch = this.FindControl<StackPanel>("ViewSwitch")
            ?? throw new InvalidOperationException($"{nameof(ExecutionWorkspacePanel)} requires the ViewSwitch control.");
        _graphHost = this.FindControl<Border>("GraphHost")
            ?? throw new InvalidOperationException($"{nameof(ExecutionWorkspacePanel)} requires the GraphHost control.");
        _graphHost.EffectiveViewportChanged += HandleGraphHostEffectiveViewportChanged;
        _graphLogSplitter = this.FindControl<GridSplitter>("GraphLogSplitter");
        _logHost = this.FindControl<Border>("LogHost")
            ?? throw new InvalidOperationException($"{nameof(ExecutionWorkspacePanel)} requires the LogHost control.");
        _goToTaskMenuItem = _logHost.ContextMenu?.Items.OfType<MenuItem>().FirstOrDefault()
            ?? throw new InvalidOperationException($"{nameof(ExecutionWorkspacePanel)} requires the Go to task context action.");
    }

}
