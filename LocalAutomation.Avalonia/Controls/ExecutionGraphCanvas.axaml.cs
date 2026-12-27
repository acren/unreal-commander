using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LocalAutomation.Avalonia.ExecutionGraph;
using LocalAutomation.Avalonia.ViewModels;
using LocalAutomation.Core;
using RuntimeExecutionTaskId = LocalAutomation.Runtime.ExecutionTaskId;
using Shape = Avalonia.Controls.Shapes.Shape;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace LocalAutomation.Avalonia.Controls;

/// <summary>
/// Hosts the first-pass execution graph canvas, renders nested comment-style group containers, and owns interactive
/// viewport pan/zoom behavior for the graph surface.
/// </summary>
public partial class ExecutionGraphCanvas : UserControl
{
    /* These viewport constants keep wheel zoom predictable while allowing large execution plans to zoom farther out. */
    private const double DefaultZoom = 1.0;
    private const double MinZoom = 0.1;
    private const double MaxZoom = 2.5;
    private const double ZoomStep = 1.15;
    private const double ViewportRecoveryMargin = 40;
    private const double ViewportFitMargin = 12;
    private const double EdgeHitThickness = 10;
    private const int ReconciliationInstrumentationInterval = 10;

    private ExecutionGraphViewModel? _observedGraph;
    private readonly Dictionary<RuntimeExecutionTaskId, ExecutionGroupContainer> _renderedGroupControls = new();
    private readonly Dictionary<RuntimeExecutionTaskId, ExecutionTaskCard> _renderedTaskControls = new();
    private readonly Dictionary<(RuntimeExecutionTaskId SourceId, RuntimeExecutionTaskId TargetId), RetainedEdgeVisual> _renderedEdges = new();
    private readonly Dictionary<RuntimeExecutionTaskId, double> _pendingNodeWidthUpdates = new();
    private bool _isPanning;
    private bool _refreshQueuedWhileUpdating;
    private bool _pendingViewportAdjustment;
    private bool _suppressGraphNotifications;
    private Point _lastPanPoint;
    private double _zoom = DefaultZoom;
    private double _panX;
    private double _panY;
    // The graph stays fitted to the viewport until the user pans, zooms, or navigates to a task.
    private bool _isViewportUserControlled;
    private int _reconciliationCount;
    // True from the first queued intrinsic width until the graph relayout has applied the whole coalesced batch.
    private bool _isNodeWidthFlushPending;
    private ExecutionGraphNodeContextMenuController? _nodeContextMenuController;

    /// <summary>
    /// Initializes the execution graph canvas.
    /// </summary>
    public ExecutionGraphCanvas()
    {
        InitializeComponent();
        DataContextChanged += HandleDataContextChanged;

        /* A pending fit needs a real viewport size. Retry it when the control joins layout and when the viewport gets a
           size after graph content has already rendered. */
        ViewportHost.SizeChanged += (_, _) => ApplyPendingViewportAdjustment();
        AttachedToVisualTree += (_, _) => ApplyPendingViewportAdjustment();
    }

    /// <summary>
    /// Supplies the graph-node context-menu controller used to bind node menus as retained controls are created.
    /// </summary>
    internal void SetNodeContextMenuController(ExecutionGraphNodeContextMenuController nodeContextMenuController)
    {
        ArgumentNullException.ThrowIfNull(nodeContextMenuController);
        if (ReferenceEquals(_nodeContextMenuController, nodeContextMenuController))
        {
            return;
        }

        if (_nodeContextMenuController != null)
        {
            throw new InvalidOperationException($"{nameof(ExecutionGraphCanvas)} accepts one {nameof(ExecutionGraphNodeContextMenuController)} for its lifetime.");
        }

        // No node control can exist yet, because each control needs this controller when it is created.
        _nodeContextMenuController = nodeContextMenuController;
    }

    /// <summary>
    /// Centers the selected visible node at a comfortable zoom when the graph and viewport have completed layout.
    /// </summary>
    internal bool TryFrameSelectedNode()
    {
        if (_observedGraph?.SelectedNode is not { } selectedNode ||
            !TryGetViewportMetrics(out ViewportMetrics metrics))
        {
            return false;
        }

        /* Raise distant nodes to a readable scale, preserve a closer user zoom while the complete node fits, and reduce
           zoom only when an oversized selected group requires more viewport space. */
        double nodeFitZoom = Math.Min(
            metrics.AvailableWidth / Math.Max(1, selectedNode.Width),
            metrics.AvailableHeight / Math.Max(1, selectedNode.Height));
        double comfortableZoom = Math.Max(_zoom, DefaultZoom);
        _zoom = Math.Clamp(Math.Min(nodeFitZoom, comfortableZoom), MinZoom, MaxZoom);

        double nodeCenterX = selectedNode.X + (selectedNode.Width / 2.0);
        double nodeCenterY = selectedNode.Y + (selectedNode.Height / 2.0);
        _panX = (metrics.ViewportWidth / 2.0) - (nodeCenterX * _zoom);
        _panY = (metrics.ViewportHeight / 2.0) - (nodeCenterY * _zoom);

        /* Explicit navigation owns this transform, so a queued fit or tab-recovery pass must not replace it on the next
           layout callback. */
        _isViewportUserControlled = true;
        _pendingViewportAdjustment = false;
        ApplyViewportTransform();
        return true;
    }

    /// <summary>
    /// Selects the clicked graph node inside the current graph view model.
    /// </summary>
    private void ExecutionNode_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: ExecutionNodeViewModel node })
        {
            return;
        }

        SelectNode(node);
        e.Handled = true;
    }

    /// <summary>
    /// Starts a background-drag pan gesture when the user presses on empty viewport space.
    /// </summary>
    private void ViewportHost_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        PointerPoint point = e.GetCurrentPoint(ViewportHost);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        // A press that starts from a rendered node control keeps its click selection and must not start a pan.
        if (e.Source is Control sourceControl &&
            sourceControl.GetSelfAndVisualAncestors().OfType<Control>().Any(control => control.Classes.Contains("graph-interactive")))
        {
            return;
        }

        _isPanning = true;
        _lastPanPoint = point.Position;
        e.Pointer.Capture(ViewportHost);
        e.Handled = true;
    }

    /// <summary>
    /// Updates the viewport offset while the user drags the graph background.
    /// </summary>
    private void ViewportHost_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isPanning)
        {
            return;
        }

        Point currentPoint = e.GetPosition(ViewportHost);
        Vector delta = currentPoint - _lastPanPoint;
        _lastPanPoint = currentPoint;
        _panX += delta.X;
        _panY += delta.Y;
        _isViewportUserControlled = true;
        ApplyViewportTransform();
        e.Handled = true;
    }

    /// <summary>
    /// Finishes the current background-pan gesture.
    /// </summary>
    private void ViewportHost_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        EndPanGesture(e.Pointer);
    }

    /// <summary>
    /// Clears the pan gesture if pointer capture is interrupted.
    /// </summary>
    private void ViewportHost_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        EndPanGesture(e.Pointer);
    }

    /// <summary>
    /// Zooms the viewport around the pointer position so the graph feels anchored under the cursor.
    /// </summary>
    private void ViewportHost_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        // The graph position under the pointer must stay under the pointer after the zoom.
        Point pointerPosition = e.GetPosition(ViewportHost);
        Point worldPoint = new((pointerPosition.X - _panX) / _zoom, (pointerPosition.Y - _panY) / _zoom);
        double zoomFactor = e.Delta.Y >= 0 ? ZoomStep : 1.0 / ZoomStep;
        double newZoom = Math.Clamp(_zoom * zoomFactor, MinZoom, MaxZoom);
        if (Math.Abs(newZoom - _zoom) < 0.0001)
        {
            return;
        }

        _zoom = newZoom;
        _panX = pointerPosition.X - (worldPoint.X * _zoom);
        _panY = pointerPosition.Y - (worldPoint.Y * _zoom);
        _isViewportUserControlled = true;
        ApplyViewportTransform();
        e.Handled = true;
    }

    /// <summary>
    /// Rebinds graph collection listeners whenever the control receives a different graph view model.
    /// </summary>
    private void HandleDataContextChanged(object? sender, EventArgs e)
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.HandleDataContextChanged")
            .SetTag("previous.graph.hash", _observedGraph?.GetHashCode() ?? 0)
            .SetTag("next.graph.hash", (DataContext as ExecutionGraphViewModel)?.GetHashCode() ?? 0)
            .SetTag("pending.render", _refreshQueuedWhileUpdating)
            .SetTag("pending.width.update.count", _pendingNodeWidthUpdates.Count);

        if (_observedGraph != null)
        {
            _observedGraph.Nodes.CollectionChanged -= HandleGraphCollectionChanged;
            _observedGraph.Edges.CollectionChanged -= HandleGraphCollectionChanged;
            _observedGraph.PropertyChanged -= HandleGraphPropertyChanged;
        }

        _observedGraph = DataContext as ExecutionGraphViewModel;
        _pendingNodeWidthUpdates.Clear();
        _isNodeWidthFlushPending = false;
        activity.SetTag("graph.present", _observedGraph != null);
        if (_observedGraph != null)
        {
            _observedGraph.Nodes.CollectionChanged += HandleGraphCollectionChanged;
            _observedGraph.Edges.CollectionChanged += HandleGraphCollectionChanged;
            _observedGraph.PropertyChanged += HandleGraphPropertyChanged;
        }

        /* Re-evaluate the viewport every time the observed graph changes. First render fits the graph, while later tab
           switches preserve the current zoom/pan and only apply minimal recovery when the graph has drifted too far out
           of view. Defer the actual fit/recovery until the next real viewport layout pass so tab switches do not reuse
           stale bounds from the previously visible workspace mode. */
        _pendingViewportAdjustment = true;
        using (PerformanceActivityScope renderActivity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.HandleDataContextChanged.RenderGraph"))
        {
            RenderGraph();
        }

        if (ViewportHost.Bounds.Width > 0 && ViewportHost.Bounds.Height > 0)
        {
            using PerformanceActivityScope postViewportAdjustmentActivity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.HandleDataContextChanged.PostViewportAdjustment");
            Dispatcher.UIThread.Post(ApplyPendingViewportAdjustment, DispatcherPriority.Render);
        }
    }

    /// <summary>
    /// Re-renders the graph when the graph-node or graph-edge collections change.
    /// </summary>
    private void HandleGraphCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        /* Graph layout can internally relayout once after detached control measurement. That path already culminates in a
           final explicit render, so the observer should ignore intermediate collection notifications raised inside the
           same render transaction. */
        if (_suppressGraphNotifications)
        {
            return;
        }

        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.CollectionChanged")
            .SetTag("source", ReferenceEquals(sender, _observedGraph?.Nodes) ? "Nodes" : ReferenceEquals(sender, _observedGraph?.Edges) ? "Edges" : string.Empty)
            .SetTag("action", e.Action.ToString())
            .SetTag("new_item.count", e.NewItems?.Count ?? 0)
            .SetTag("old_item.count", e.OldItems?.Count ?? 0);

        if (TryQueueRenderWhileUpdating())
        {
            activity.SetTag("render.deferred", true);
            return;
        }

        RenderGraph();
    }

    /// <summary>
    /// Re-renders the graph when layout-dependent graph properties change.
    /// </summary>
    private void HandleGraphPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        /* Graph relayout mutates the node and edge collections that already drive explicit visible reconciliation, so the
           canvas ignores graph notifications raised from inside its own width-application transaction. */
        if (_suppressGraphNotifications)
        {
            return;
        }

        if (string.Equals(e.PropertyName, nameof(ExecutionGraphViewModel.IsUpdatingGraph), StringComparison.Ordinal))
        {
            if (_observedGraph?.IsUpdatingGraph == false && _refreshQueuedWhileUpdating)
            {
                _refreshQueuedWhileUpdating = false;
                RenderGraph();
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(e.PropertyName) ||
            string.Equals(e.PropertyName, nameof(ExecutionGraphViewModel.CanvasWidth), StringComparison.Ordinal) ||
            string.Equals(e.PropertyName, nameof(ExecutionGraphViewModel.CanvasHeight), StringComparison.Ordinal))
        {
            using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.PropertyChanged")
                .SetTag("property.name", e.PropertyName ?? string.Empty);

            if (TryQueueRenderWhileUpdating())
            {
                activity.SetTag("render.deferred", true);
                return;
            }

            RenderGraph();
        }
    }

    /// <summary>
    /// Queues one render to run after the current bulk graph update completes so collection and canvas-size churn do not
    /// rebuild the entire visual tree multiple times during one SetPlan pass.
    /// </summary>
    private bool TryQueueRenderWhileUpdating()
    {
        if (_observedGraph?.IsUpdatingGraph != true)
        {
            return false;
        }

        _refreshQueuedWhileUpdating = true;
        return true;
    }

    /// <summary>
    /// Rebuilds the graph canvas from the current graph view model so comment containers, edges, and task cards render
    /// in a deterministic back-to-front order.
    /// </summary>
    private void RenderGraph()
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.RenderGraph");

        if (_observedGraph is not { } graph)
        {
            activity.SetTag("render.skipped", "MissingGraph");
            return;
        }

        int groupCount = graph.Nodes.Count(node => node.IsContainer);
        int leafCount = graph.Nodes.Count - groupCount;
        activity.SetTag("group.count", groupCount)
            .SetTag("leaf.count", leafCount)
            .SetTag("edge.count", graph.Edges.Count);

        using (PerformanceActivityScope reconcileActivity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.ReconcileVisibleGraphLayers"))
        {
            ReconcileVisibleGraphLayers(graph, activity, reconcileActivity);
        }

        using (PerformanceActivityScope transformActivity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.ApplyViewportTransform"))
        {
            ApplyViewportTransform();
            transformActivity.SetTag("zoom", _zoom.ToString("0.###"))
                .SetTag("pan.x", _panX.ToString("0.###"))
                .SetTag("pan.y", _panY.ToString("0.###"));
        }

        activity.SetTag("render.child.count", StructureCanvas.Children.Count + TaskCanvas.Children.Count);

        using (PerformanceActivityScope viewportAdjustmentActivity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.ApplyPendingViewportAdjustment"))
        {
            ApplyPendingViewportAdjustment();
            viewportAdjustmentActivity.SetTag("pending.adjustment", _pendingViewportAdjustment)
                .SetTag("viewport.user_controlled", _isViewportUserControlled);
        }
    }

    /// <summary>
    /// Queues one intrinsic-width update coming from a visible node control so the graph relayout runs once per burst of
    /// width changes instead of once per individual control notification.
    /// </summary>
    private void EnqueuePendingNodeWidthUpdate(RuntimeExecutionTaskId taskId, double intrinsicWidth)
    {
        if (_observedGraph == null)
        {
            return;
        }

        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.EnqueuePendingNodeWidthUpdate")
            .SetTag("task.id", taskId.Value)
            .SetTag("reported.width", intrinsicWidth.ToString("0.###"));

        _pendingNodeWidthUpdates[taskId] = intrinsicWidth;
        activity.SetTag("pending.node.width.count", _pendingNodeWidthUpdates.Count)
            .SetTag("flush.already.pending", _isNodeWidthFlushPending);
        if (_isNodeWidthFlushPending)
        {
            return;
        }

        _isNodeWidthFlushPending = true;
        Dispatcher.UIThread.Post(FlushPendingNodeWidthUpdates, DispatcherPriority.Background);
    }

    /// <summary>
    /// Applies one coalesced batch of intrinsic node-width updates from visible controls through the shared graph layout
    /// cache, then rerenders the visible graph from the resulting relayout.
    /// </summary>
    private void FlushPendingNodeWidthUpdates()
    {
        if (_observedGraph == null || _pendingNodeWidthUpdates.Count == 0)
        {
            _isNodeWidthFlushPending = false;
            return;
        }

        if (_observedGraph.IsUpdatingGraph)
        {
            Dispatcher.UIThread.Post(FlushPendingNodeWidthUpdates, DispatcherPriority.Background);
            return;
        }

        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.FlushPendingNodeWidthUpdates")
            .SetTag("pending.node.width.count", _pendingNodeWidthUpdates.Count);
        KeyValuePair<RuntimeExecutionTaskId, double>[] updates = _pendingNodeWidthUpdates.ToArray();
        _pendingNodeWidthUpdates.Clear();

        int changedWidthCount = 0;
        foreach ((RuntimeExecutionTaskId taskId, double width) in updates)
        {
            if (_observedGraph.SetMeasuredNodeWidth(taskId, width))
            {
                changedWidthCount++;
            }
        }

        activity.SetTag("node.width.changed.count", changedWidthCount);
        try
        {
            if (changedWidthCount == 0)
            {
                return;
            }

            _suppressGraphNotifications = true;
            _observedGraph.Relayout();
            // Measured widths change the graph bounds, so an automatic fit must follow them.
            _pendingViewportAdjustment |= !_isViewportUserControlled;
            RenderGraph();
        }
        finally
        {
            _suppressGraphNotifications = false;
            // Widths that arrived while this batch was applied need a flush of their own.
            _isNodeWidthFlushPending = _pendingNodeWidthUpdates.Count > 0;
            if (_isNodeWidthFlushPending)
            {
                Dispatcher.UIThread.Post(FlushPendingNodeWidthUpdates, DispatcherPriority.Background);
            }
        }
    }

    /// <summary>
    /// Reconciles retained group/task controls plus the retained edge layer from the current graph snapshot.
    /// </summary>
    private void ReconcileVisibleGraphLayers(ExecutionGraphViewModel graph, PerformanceActivityScope activity, PerformanceActivityScope parentActivity)
    {
        int reconciliationSequence = System.Threading.Interlocked.Increment(ref _reconciliationCount);
        using PerformanceActivityScope sampledReconciliationActivity = reconciliationSequence % ReconciliationInstrumentationInterval == 0
            ? PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.ReconcileLayers")
                .SetTag("sequence", reconciliationSequence)
                .SetTag("group.count", graph.Nodes.Count(node => node.IsContainer))
                .SetTag("leaf.count", graph.Nodes.Count(node => !node.IsContainer))
                .SetTag("edge.count", graph.Edges.Count)
            : default;

        NodeLayerStats groupStats;
        using (PerformanceActivityScope groupActivity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.ReconcileGroupControls"))
        {
            List<ExecutionNodeViewModel> groups = graph.Nodes.Where(node => node.IsContainer).OrderByDescending(node => node.Width * node.Height).ToList();
            groupStats = ReconcileNodeLayer(
                groups,
                _renderedGroupControls,
                StructureCanvas,
                _renderedTaskControls,
                TaskCanvas,
                static (container, group) =>
                {
                    container.GroupWidth = group.Width;
                    container.GroupHeight = group.Height;
                    container.HeaderHeight = ExecutionGraphLayoutSettings.GroupHeaderHeight;
                });
            SetReconciliationTags(groupActivity, prefix: "group", groupStats);
        }

        /* Leaf task cards do not visually stack on top of each other the way nested group containers do, so preserving
           exact child order in the task layer only creates expensive detach/re-add churn without changing what the user
           sees. Keep cards mounted in their existing order and only add/remove cards when the visible leaf set changes. */
        NodeLayerStats taskStats;
        using (PerformanceActivityScope taskActivity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.ReconcileTaskControls"))
        {
            List<ExecutionNodeViewModel> leaves = graph.Nodes.Where(node => !node.IsContainer).ToList();
            taskStats = ReconcileNodeLayer(
                leaves,
                _renderedTaskControls,
                TaskCanvas,
                _renderedGroupControls,
                StructureCanvas,
                static (card, leaf) => card.CardHeight = leaf.Height);
            SetReconciliationTags(taskActivity, prefix: "task", taskStats);
        }

        EdgeLayerStats edgeStats;
        using (PerformanceActivityScope edgeActivity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.ReconcileEdgeLayer"))
        {
            edgeStats = ReconcileEdgeLayer(graph);
            SetEdgeLayerTags(edgeActivity, edgeStats);
        }

        SetReconciliationSummaryTags(parentActivity, groupStats, taskStats, edgeStats);
        SetReconciliationSummaryTags(activity, groupStats, taskStats, edgeStats);
        SetReconciliationSummaryTags(sampledReconciliationActivity, groupStats, taskStats, edgeStats);
    }

    /// <summary>
    /// Makes one layer show exactly the given nodes. Existing controls are updated in place, missing controls are created,
    /// and controls that the other layer still holds for these nodes are removed because the node changed its role.
    /// </summary>
    private NodeLayerStats ReconcileNodeLayer<TControl, TOtherControl>(
        List<ExecutionNodeViewModel> nodes,
        Dictionary<RuntimeExecutionTaskId, TControl> renderedControls,
        Canvas canvas,
        Dictionary<RuntimeExecutionTaskId, TOtherControl> otherRenderedControls,
        Canvas otherCanvas,
        Action<TControl, ExecutionNodeViewModel> applySize)
        where TControl : ExecutionGraphNodeControlBase, new()
        where TOtherControl : ExecutionGraphNodeControlBase
    {
        HashSet<RuntimeExecutionTaskId> nodeIds = nodes.Select(node => node.Id).ToHashSet();
        int removedCount = RemoveControls(renderedControls, canvas, taskId => !nodeIds.Contains(taskId));
        int recreatedForRoleChangeCount = RemoveControls(otherRenderedControls, otherCanvas, nodeIds.Contains);
        int createdCount = 0;
        foreach (ExecutionNodeViewModel node in nodes)
        {
            bool isRetained = renderedControls.TryGetValue(node.Id, out TControl? control);
            control ??= new TControl();
            control.DataContext = node;
            applySize(control, node);
            Canvas.SetLeft(control, node.X);
            Canvas.SetTop(control, node.Y);
            if (isRetained)
            {
                continue;
            }

            // Observe the width only after the first values are set, so that only real content changes cause a relayout.
            control.Invoked += ExecutionNode_Click;
            BindNodeContextMenu(control);
            ((INotifyPropertyChanged)control).PropertyChanged += HandleIntrinsicWidthChanged;
            renderedControls[node.Id] = control;
            canvas.Children.Add(control);
            createdCount++;
        }

        return new NodeLayerStats(nodes.Count - createdCount, createdCount, removedCount, recreatedForRoleChangeCount);
    }

    /// <summary>
    /// Removes the retained controls of all matching tasks, together with their width observers, and returns their count.
    /// </summary>
    private int RemoveControls<TControl>(
        Dictionary<RuntimeExecutionTaskId, TControl> renderedControls,
        Canvas canvas,
        Func<RuntimeExecutionTaskId, bool> shouldRemove)
        where TControl : ExecutionGraphNodeControlBase
    {
        List<RuntimeExecutionTaskId> removedIds = renderedControls.Keys.Where(shouldRemove).ToList();
        foreach (RuntimeExecutionTaskId taskId in removedIds)
        {
            TControl control = renderedControls[taskId];
            ((INotifyPropertyChanged)control).PropertyChanged -= HandleIntrinsicWidthChanged;
            canvas.Children.Remove(control);
            renderedControls.Remove(taskId);
        }

        return removedIds.Count;
    }

    /// <summary>
    /// Carries the retained-control reconciliation counts of either the group layer or the task layer.
    /// </summary>
    private readonly record struct NodeLayerStats(
        int RetainedCount,
        int CreatedCount,
        int RemovedCount,
        int RecreatedForRoleChangeCount);

    /// <summary>
    /// Applies one common set of retained-control reconciliation tags for either the group layer or the task layer.
    /// </summary>
    private static void SetReconciliationTags(PerformanceActivityScope activity, string prefix, NodeLayerStats stats)
    {
        activity.SetTag($"retained.{prefix}.count", stats.RetainedCount)
            .SetTag($"created.{prefix}.count", stats.CreatedCount)
            .SetTag($"removed.{prefix}.count", stats.RemovedCount)
            .SetTag($"recreated.{prefix}.kind_change.count", stats.RecreatedForRoleChangeCount);
    }

    /// <summary>
    /// Applies the combined reconciliation summary tags shared by the render, parent, and sampled activities.
    /// </summary>
    private static void SetReconciliationSummaryTags(
        PerformanceActivityScope activity,
        NodeLayerStats groupStats,
        NodeLayerStats taskStats,
        EdgeLayerStats edgeStats)
    {
        SetReconciliationTags(activity, prefix: "group", groupStats);
        SetReconciliationTags(activity, prefix: "task", taskStats);
        SetEdgeLayerTags(activity, edgeStats);
    }

    /// <summary>
    /// Applies the combined retained-edge reconciliation tags shared by the edge activity and higher-level render spans.
    /// </summary>
    private static void SetEdgeLayerTags(PerformanceActivityScope activity, EdgeLayerStats stats)
    {
        activity.SetTag("retained.edge.count", stats.RetainedCount)
            .SetTag("created.edge.count", stats.CreatedCount)
            .SetTag("removed.edge.count", stats.RemovedCount)
            .SetTag("logical.edge.count", stats.LogicalCount)
            .SetTag("edge.path.count", stats.LogicalCount * 2)
            .SetTag("total.route.point.count", stats.TotalRoutePointCount)
            .SetTag("max.route.point.count", stats.MaxRoutePointCount)
            .SetTag("avg.route.point.count", stats.AverageRoutePointCount);
    }

    /// <summary>
    /// Reconciles retained edge controls inside the shared structural canvas while leaving retained node controls and
    /// task cards mounted in place.
    /// </summary>
    private EdgeLayerStats ReconcileEdgeLayer(ExecutionGraphViewModel graph)
    {
        List<ExecutionEdgeViewModel> edges = graph.Edges.ToList();
        int totalRoutePointCount = edges.Sum(edge => edge.RoutePointCount);
        int maxRoutePointCount = edges.Count == 0 ? 0 : edges.Max(edge => edge.RoutePointCount);
        HashSet<(RuntimeExecutionTaskId SourceId, RuntimeExecutionTaskId TargetId)> activeEdgeKeys = edges
            .Select(edge => edge.EdgeKey)
            .ToHashSet();

        /* Capture only stale-edge teardown cost so steady-state relayouts make it obvious whether the remaining hitch
           comes from retained-edge updates or from structural edge churn. */
        int removedCount;
        using (PerformanceActivityScope removeActivity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.RemoveRetainedEdges"))
        {
            removeActivity.SetTag("logical.edge.count", _renderedEdges.Count)
                .SetTag("edge.path.count", _renderedEdges.Count * 2);
            removedCount = RemoveStaleEdges(activeEdgeKeys);
            removeActivity.SetTag("removed.edge.count", removedCount);
        }

        List<ExecutionEdgeViewModel> retainedEdges = edges.Where(edge => _renderedEdges.ContainsKey(edge.EdgeKey)).ToList();
        List<ExecutionEdgeViewModel> createdEdges = edges.Where(edge => !_renderedEdges.ContainsKey(edge.EdgeKey)).ToList();

        /* Update retained edge visuals in place so steady-state width relayout spends time only on geometry refresh and
           z-order assignment instead of on tearing down and rebuilding every path control. */
        using (PerformanceActivityScope updateActivity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.UpdateRetainedEdges"))
        {
            updateActivity.SetTag("logical.edge.count", retainedEdges.Count)
                .SetTag("edge.path.count", retainedEdges.Count * 2);
            foreach (ExecutionEdgeViewModel edge in retainedEdges)
            {
                /* Measure the full retained-edge update boundary so traces can compare geometry creation with the later
                   path property updates and task-status synchronization that happen on the same visual wrapper. */
                using PerformanceActivityScope edgeActivity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.UpdateEdgeVisual")
                    .SetTag("source.id", edge.Source.Id.Value)
                    .SetTag("target.id", edge.Target.Id.Value)
                    .SetTag("route.point.count", edge.RoutePointCount);
                _renderedEdges[edge.EdgeKey].Update(edge);
            }
        }

        /* Record how much time the canvas spends allocating genuinely new edge controls so traces can separate first-time
           visual creation from the cheaper retained-edge update path. */
        using (PerformanceActivityScope createActivity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.CreateEdgeControls"))
        {
            createActivity.SetTag("logical.edge.count", createdEdges.Count)
                .SetTag("edge.path.count", createdEdges.Count * 2);
            foreach (ExecutionEdgeViewModel edge in createdEdges)
            {
                RetainedEdgeVisual edgeVisual = new();
                edgeVisual.Update(edge);
                _renderedEdges[edge.EdgeKey] = edgeVisual;
                StructureCanvas.Children.Add(edgeVisual.VisiblePath);
                StructureCanvas.Children.Add(edgeVisual.HoverTargetPath);
            }
        }

        /* Whole-edge layering is intentionally separate from control creation so traces can show whether the current
           hitch comes from retained-edge updates or from constraint-based z-index assignment across groups and edges. */
        using (PerformanceActivityScope zOrderActivity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.ApplyStructureZOrder"))
        {
            zOrderActivity.SetTag("logical.edge.count", edges.Count)
                .SetTag("group.count", graph.StructureLayering.OrderedGroupIds.Count);
            ApplyStructureZOrder(graph);
        }

        return new EdgeLayerStats(
            retainedEdges.Count,
            createdEdges.Count,
            removedCount,
            edges.Count,
            totalRoutePointCount,
            maxRoutePointCount);
    }

    /// <summary>
    /// Removes retained edge visuals that no longer exist in the current visible edge set.
    /// </summary>
    private int RemoveStaleEdges(HashSet<(RuntimeExecutionTaskId SourceId, RuntimeExecutionTaskId TargetId)> activeEdgeKeys)
    {
        int removedCount = 0;
        foreach (((RuntimeExecutionTaskId SourceId, RuntimeExecutionTaskId TargetId) edgeKey, RetainedEdgeVisual edgeVisual) in _renderedEdges.ToList())
        {
            if (activeEdgeKeys.Contains(edgeKey))
            {
                continue;
            }

            edgeVisual.StopObservingTask();
            StructureCanvas.Children.Remove(edgeVisual.VisiblePath);
            StructureCanvas.Children.Remove(edgeVisual.HoverTargetPath);
            _renderedEdges.Remove(edgeKey);
            removedCount++;
        }

        return removedCount;
    }

    /// <summary>
    /// Applies one shared back-to-front ordering across groups and whole edges so disjoint unrelated groups can sit above
    /// or below a given dependency path without forcing segment-level clipping.
    /// </summary>
    private void ApplyStructureZOrder(ExecutionGraphViewModel graph)
    {
        /* Group containers keep their deterministic relative order, while each edge is placed into the highest valid slot
           that still stays below unrelated crossed groups and above the groups that own one of its endpoints. Groups use
           only even values, so an edge always has a free slot between two groups. */
        ExecutionGraphStructureLayeringSnapshot layering = graph.StructureLayering;
        Dictionary<RuntimeExecutionTaskId, int> groupBaseZ = new();
        foreach (RuntimeExecutionTaskId groupId in layering.OrderedGroupIds)
        {
            int groupZ = groupBaseZ.Count * 2;
            groupBaseZ.Add(groupId, groupZ);
            if (_renderedGroupControls.TryGetValue(groupId, out ExecutionGroupContainer? control))
            {
                control.ZIndex = groupZ;
            }
        }

        foreach (ExecutionEdgeViewModel edge in graph.Edges)
        {
            if (!layering.EdgeConstraints.TryGetValue(edge.EdgeKey, out ExecutionGraphEdgeLayeringConstraints? constraints) ||
                !_renderedEdges.TryGetValue(edge.EdgeKey, out RetainedEdgeVisual? edgeVisual))
            {
                continue;
            }

            int minimumEdgeZ = -1;
            foreach (RuntimeExecutionTaskId groupId in constraints.GroupsToRenderAbove)
            {
                if (groupBaseZ.TryGetValue(groupId, out int groupZ))
                {
                    minimumEdgeZ = Math.Max(minimumEdgeZ, groupZ + 1);
                }
            }

            int maximumEdgeZ = (layering.OrderedGroupIds.Count * 2) + 1;
            foreach (RuntimeExecutionTaskId groupId in constraints.GroupsToRenderBelow)
            {
                if (groupBaseZ.TryGetValue(groupId, out int groupZ))
                {
                    maximumEdgeZ = Math.Min(maximumEdgeZ, groupZ - 1);
                }
            }

            // When both limits conflict, the edge must still stay above the groups that own its endpoints.
            edgeVisual.SetZIndex(Math.Max(minimumEdgeZ, maximumEdgeZ));
        }
    }

    /// <summary>
    /// Binds the graph-node context menu to one retained node control through the configured controller.
    /// </summary>
    private void BindNodeContextMenu(ExecutionGraphNodeControlBase control)
    {
        ExecutionGraphNodeContextMenuController controller = _nodeContextMenuController
            ?? throw new InvalidOperationException($"{nameof(ExecutionGraphCanvas)} requires {nameof(ExecutionGraphNodeContextMenuController)} before graph node controls are created.");
        controller.Bind(control, SelectNode);
    }

    /// <summary>
    /// Selects one node inside the current graph view model when the canvas is bound to a graph.
    /// </summary>
    private void SelectNode(ExecutionNodeViewModel node)
    {
        (DataContext as ExecutionGraphViewModel)?.SelectNode(node);
    }

    /// <summary>
    /// Observes intrinsic width changes from one retained node control and forwards them into the coalesced graph width
    /// update queue.
    /// </summary>
    private void HandleIntrinsicWidthChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.Equals(e.PropertyName, nameof(ExecutionGraphNodeControlBase.IntrinsicNodeWidth), StringComparison.Ordinal) ||
            sender is not ExecutionGraphNodeControlBase control ||
            control.DataContext is not ExecutionNodeViewModel node)
        {
            return;
        }

        EnqueuePendingNodeWidthUpdate(node.Id, control.IntrinsicNodeWidth);
    }

    /// <summary>
    /// Carries one summarized retained-edge reconciliation result so the edge activity and higher-level render spans log
    /// the same structural counts and route complexity metrics.
    /// </summary>
    private readonly record struct EdgeLayerStats(
        int RetainedCount,
        int CreatedCount,
        int RemovedCount,
        int LogicalCount,
        int TotalRoutePointCount,
        int MaxRoutePointCount)
    {
        /// <summary>
        /// Gets the average routed point count per logical edge using the same compact format as the telemetry output.
        /// </summary>
        public string AverageRoutePointCount => LogicalCount == 0 ? "0" : ((double)TotalRoutePointCount / LogicalCount).ToString("0.##");
    }

    /// <summary>
    /// Owns the visible and hover path controls plus the target-task status subscription for one retained logical edge.
    /// </summary>
    private sealed class RetainedEdgeVisual
    {
        private IReadOnlyList<ExecutionGraphPoint>? _routePoints;
        private ExecutionTaskViewModel? _observedTask;

        /// <summary>
        /// Prepares both paths and shows hover styling on the visible path while the pointer is on the hover target.
        /// </summary>
        public RetainedEdgeVisual()
        {
            /* Semantic classes drive tinting from XAML, so the edge uses the same status language as the rest of the
               execution graph without hard-coded color values in view models. */
            VisiblePath.Classes.Add("execution-edge");

            // The handlers join only this edge's own two paths, so they need no removal when the edge leaves the canvas.
            HoverTargetPath.PointerEntered += (_, _) => VisiblePath.Classes.Set("hover", true);
            HoverTargetPath.PointerExited += (_, _) => VisiblePath.Classes.Set("hover", false);

            // A canvas can leave the visual tree and return with the same paths, which must not keep an old hover state.
            HoverTargetPath.DetachedFromVisualTree += (_, _) => VisiblePath.Classes.Set("hover", false);
        }

        /// <summary>
        /// Gets the painted edge stroke path.
        /// </summary>
        public ShapePath VisiblePath { get; } = new();

        /// <summary>
        /// Gets the wider transparent hover target path. It shares the same geometry as the visible path but never paints
        /// anything, which makes the edge easy to interact with while preserving the slimmer rendered line.
        /// </summary>
        public ShapePath HoverTargetPath { get; } = new()
        {
            Stroke = Brushes.Transparent,
            StrokeThickness = EdgeHitThickness,
            IsHitTestVisible = true
        };

        /// <summary>
        /// Updates the retained edge visual, replacing shared path geometry only when the ordered route changes.
        /// </summary>
        public void Update(ExecutionEdgeViewModel edge)
        {
            ArgumentNullException.ThrowIfNull(edge);

            IReadOnlyList<ExecutionGraphPoint> routePoints = edge.RoutePoints;
            if (_routePoints == null || !_routePoints.SequenceEqual(routePoints))
            {
                /* Keep the geometry-materialization span separate from the later visual-property writes so traces can show
                   whether the retained-edge hitch comes from geometry construction or from applying that geometry to paths. */
                Geometry sharedGeometry = edge.CreatePathGeometry();

                /* Assigning the shared geometry back onto the two ShapePath instances is the next likely UI-thread cost once
                   raw StreamGeometry construction is ruled out, so time that boundary independently. */
                using (PerformanceActivityScope geometryAssignmentActivity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.UpdateEdgeVisual.AssignPathData"))
                {
                    VisiblePath.Data = sharedGeometry;
                    HoverTargetPath.Data = sharedGeometry;
                }

                _routePoints = routePoints;
            }

            /* Target-task observation can rebalance subscriptions and status classes, so measure it separately from the
               raw path updates. */
            using (PerformanceActivityScope observeTaskActivity = PerformanceTelemetry.StartActivity("ExecutionGraphCanvas.UpdateEdgeVisual.ObserveTargetTask"))
            {
                ObserveTargetTask(edge.Target.Task);
            }
        }

        /// <summary>
        /// Applies one shared z-index to both retained edge paths.
        /// </summary>
        public void SetZIndex(int zIndex)
        {
            VisiblePath.ZIndex = zIndex;
            HoverTargetPath.ZIndex = zIndex;
        }

        /// <summary>
        /// Removes the current target-task subscription. The canvas must call this before it drops the edge, because the
        /// task lives longer than the edge and would keep it alive.
        /// </summary>
        public void StopObservingTask()
        {
            if (_observedTask != null)
            {
                _observedTask.PropertyChanged -= HandleObservedTaskPropertyChanged;
            }
        }

        /// <summary>
        /// Tracks the current target task so the visible edge classes stay synchronized with task status changes.
        /// </summary>
        private void ObserveTargetTask(ExecutionTaskViewModel task)
        {
            if (!ReferenceEquals(_observedTask, task))
            {
                StopObservingTask();
                _observedTask = task;
                _observedTask.PropertyChanged += HandleObservedTaskPropertyChanged;
            }

            ApplyStatusClasses();
        }

        /// <summary>
        /// Reapplies edge status classes when the target task changes the user-facing status used for tinting.
        /// </summary>
        private void HandleObservedTaskPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(e.PropertyName) ||
                string.Equals(e.PropertyName, nameof(ExecutionTaskViewModel.DisplayStatus), StringComparison.Ordinal))
            {
                ApplyStatusClasses();
            }
        }

        /// <summary>
        /// Applies the current target-task status classes to the visible edge path.
        /// </summary>
        private void ApplyStatusClasses()
        {
            ExecutionStatusClasses.ApplyStatusClasses(VisiblePath.Classes, _observedTask!.DisplayStatus);
        }
    }

    /// <summary>
    /// Ends the active pan gesture and releases pointer capture.
    /// </summary>
    private void EndPanGesture(IPointer? pointer)
    {
        _isPanning = false;
        pointer?.Capture(null);
    }

    /// <summary>
    /// Applies the current pan and zoom values to the graph content root.
    /// </summary>
    private void ApplyViewportTransform()
    {
        GraphContentRoot.RenderTransform = new TransformGroup
        {
            Children =
            {
                new ScaleTransform(_zoom, _zoom),
                new TranslateTransform(_panX, _panY)
            }
        };
    }

    /// <summary>
    /// Applies the pending graph fit, or the post-switch visibility recovery after the user moved the view. This waits
    /// until the current viewport has its real post-layout size, instead of making that decision during an earlier render
    /// triggered from the previous tab layout.
    /// </summary>
    private void ApplyPendingViewportAdjustment()
    {
        if (!_pendingViewportAdjustment || !TryGetViewportMetrics(out ViewportMetrics metrics))
        {
            return;
        }

        if (!_isViewportUserControlled)
        {
            FitGraphToViewport(metrics);
        }
        else
        {
            NudgeGraphIntoViewIfNeeded(metrics);
        }

        ApplyViewportTransform();
        _pendingViewportAdjustment = false;
    }

    /// <summary>
    /// Fits the current graph into the visible viewport.
    /// </summary>
    private void FitGraphToViewport(ViewportMetrics metrics)
    {
        double fitZoom = Math.Min(metrics.AvailableWidth / metrics.GraphWidth, metrics.AvailableHeight / metrics.GraphHeight);
        _zoom = Math.Clamp(fitZoom, MinZoom, DefaultZoom);
        _panX = Math.Max(ViewportFitMargin, (metrics.AvailableWidth - (metrics.GraphWidth * _zoom)) / 2.0 + ViewportFitMargin);
        _panY = Math.Max(ViewportFitMargin, (metrics.AvailableHeight - (metrics.GraphHeight * _zoom)) / 2.0 + ViewportFitMargin);
    }

    /// <summary>
    /// Nudges the graph back into view when the current pan has moved it mostly or completely outside the viewport. The
    /// current zoom level is preserved and only the minimum pan correction needed to restore a useful amount of visible
    /// graph area is applied.
    /// </summary>
    private void NudgeGraphIntoViewIfNeeded(ViewportMetrics metrics)
    {
        /* Recover more than a token sliver of the graph so tab switches bring the content back into a comfortably
           visible working area rather than leaving it clinging to the viewport edge. */
        double deltaX = CalculateRecoveryDelta(_panX, metrics.GraphWidth * _zoom, metrics.ViewportWidth, minimumVisible: 220, visibleShare: 0.35);
        double deltaY = CalculateRecoveryDelta(_panY, metrics.GraphHeight * _zoom, metrics.ViewportHeight, minimumVisible: 140, visibleShare: 0.3);

        if (Math.Abs(deltaX) > 0.001 || Math.Abs(deltaY) > 0.001)
        {
            _panX += deltaX;
            _panY += deltaY;
        }
    }

    /// <summary>
    /// Calculates the smallest translation of one axis that keeps enough of the graph visible inside the viewport margins:
    /// the given share of the viewport, but at least the given minimum and at most the whole graph.
    /// </summary>
    private static double CalculateRecoveryDelta(double graphStart, double graphLength, double viewportLength, double minimumVisible, double visibleShare)
    {
        double graphEnd = graphStart + graphLength;
        double viewStart = ViewportRecoveryMargin;
        double viewEnd = Math.Max(viewStart, viewportLength - ViewportRecoveryMargin);
        double requiredVisible = Math.Min(graphLength, Math.Max(minimumVisible, (viewEnd - viewStart) * visibleShare));
        double overlap = Math.Min(graphEnd, viewEnd) - Math.Max(graphStart, viewStart);
        if (overlap >= requiredVisible)
        {
            return 0;
        }

        if (graphStart < viewStart)
        {
            return (viewStart + requiredVisible) - graphEnd;
        }

        if (graphEnd > viewEnd)
        {
            return (viewEnd - requiredVisible) - graphStart;
        }

        // The whole graph is inside the margins, and only rounding made the overlap smaller than the graph.
        return 0;
    }

    /// <summary>
    /// Returns the current viewport and graph metrics used by the fit and recovery paths.
    /// </summary>
    private bool TryGetViewportMetrics(out ViewportMetrics metrics)
    {
        metrics = default;
        Size viewport = ViewportHost.Bounds.Size;
        if (_observedGraph == null || viewport.Width <= 0 || viewport.Height <= 0)
        {
            return false;
        }

        metrics = new ViewportMetrics(
            viewport.Width,
            viewport.Height,
            Math.Max(1, _observedGraph.CanvasWidth),
            Math.Max(1, _observedGraph.CanvasHeight),
            Math.Max(1, viewport.Width - (ViewportFitMargin * 2)),
            Math.Max(1, viewport.Height - (ViewportFitMargin * 2)));
        return true;
    }

    /// <summary>
    /// Carries the current viewport and graph dimensions so fit and recovery logic can share one validated source.
    /// </summary>
    private readonly record struct ViewportMetrics(
        double ViewportWidth,
        double ViewportHeight,
        double GraphWidth,
        double GraphHeight,
        double AvailableWidth,
        double AvailableHeight);
}
