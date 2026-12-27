using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using CorePerformanceTelemetry = LocalAutomation.Core.PerformanceTelemetry;
using PerformanceActivityScope = LocalAutomation.Core.PerformanceActivityScope;
using RuntimeExecutionTaskId = LocalAutomation.Runtime.ExecutionTaskId;

namespace LocalAutomation.Avalonia.ExecutionGraph;

/// <summary>
/// Computes execution-graph node bounds, dependency routes, canvas extents, and layering policy from a visible graph
/// projection plus the current measured-width cache.
/// </summary>
internal sealed class ExecutionGraphLayoutEngine
{
    private readonly ExecutionGraphProjection _projection;
    private readonly ExecutionGraphLayoutState _layoutState;
    // Holds the world-space rectangle of every node that the tree layout has placed so far.
    private readonly Dictionary<RuntimeExecutionTaskId, Rect> _nodeBounds = new();

    /// <summary>
    /// Computes one complete execution-graph layout result.
    /// </summary>
    public static ExecutionGraphLayoutResult Calculate(ExecutionGraphProjection projection, ExecutionGraphLayoutState layoutState)
    {
        return new ExecutionGraphLayoutEngine(projection, layoutState).Calculate();
    }

    /// <summary>
    /// Creates one layout engine instance for the provided graph snapshot.
    /// </summary>
    private ExecutionGraphLayoutEngine(ExecutionGraphProjection projection, ExecutionGraphLayoutState layoutState)
    {
        _projection = projection ?? throw new ArgumentNullException(nameof(projection));
        _layoutState = layoutState ?? throw new ArgumentNullException(nameof(layoutState));
    }

    /// <summary>
    /// Computes the final immutable layout result from the current projection and width cache.
    /// </summary>
    private ExecutionGraphLayoutResult Calculate()
    {
        if (_projection.VisibleTaskIds.Count == 0)
        {
            return ExecutionGraphLayoutResult.Empty;
        }

        /* The first-pass tree layout positions every visible node and subtree before any edge or layering work can run,
           so measure it separately from the later graph-derivation phases. */
        using (PerformanceActivityScope layoutTreeActivity = CorePerformanceTelemetry.StartActivity("ExecutionGraphLayout.LayoutVisibleTree")
            .SetTag("visible.node.count", _projection.VisibleTaskIds.Count)
            .SetTag("root.child.count", _projection.GetDirectChildIds(parentId: null).Count))
        {
            LayoutDirectChildren(parentId: null, originX: ExecutionGraphLayoutSettings.CanvasMargin, originY: ExecutionGraphLayoutSettings.CanvasMargin);
        }

        List<ExecutionGraphEdgeLayout> edgeLayouts;
        /* Edge extraction resolves the visible dependency set and routing after node bounds are known, so time it apart
           from the earlier tree layout and the later layering policy. */
        using (PerformanceActivityScope buildEdgesActivity = CorePerformanceTelemetry.StartActivity("ExecutionGraphLayout.BuildDependencyEdges"))
        {
            edgeLayouts = BuildDependencyEdges();
            buildEdgesActivity.SetTag("edge.count", edgeLayouts.Count);
        }

        ExecutionGraphStructureLayeringSnapshot structureLayering;
        /* Whole-edge layering performs the broadest edge-vs-group reasoning in the layout engine, so keep it isolated
           from route generation and immutable snapshot creation. */
        using (PerformanceActivityScope layeringActivity = CorePerformanceTelemetry.StartActivity("ExecutionGraphLayout.BuildStructureLayering")
            .SetTag("edge.count", edgeLayouts.Count))
        {
            structureLayering = BuildStructureLayeringSnapshot(edgeLayouts);
            layeringActivity.SetTag("group.count", structureLayering.OrderedGroupIds.Count)
                .SetTag("edge.constraint.count", structureLayering.EdgeConstraints.Count);
        }

        Dictionary<RuntimeExecutionTaskId, ExecutionNodeLayout> nodeLayouts;
        /* The final immutable node snapshot is a separate allocation step after all mutable layout work is complete. */
        using (PerformanceActivityScope materializeNodeLayoutsActivity = CorePerformanceTelemetry.StartActivity("ExecutionGraphLayout.MaterializeNodeLayouts")
            .SetTag("node.count", _nodeBounds.Count))
        {
            nodeLayouts = _projection.VisibleTaskIds.ToDictionary(taskId => taskId, CreateNodeLayout);
        }

        double canvasWidth;
        double canvasHeight;
        /* Canvas extents are derived from the immutable node snapshot, so measure them separately from snapshot
           materialization in case extent scans become significant on larger graphs. */
        using (PerformanceActivityScope canvasExtentsActivity = CorePerformanceTelemetry.StartActivity("ExecutionGraphLayout.CalculateCanvasExtents")
            .SetTag("node.count", nodeLayouts.Count))
        {
            canvasWidth = nodeLayouts.Values.Max(node => node.X + node.Width) + ExecutionGraphLayoutSettings.CanvasMargin;
            canvasHeight = nodeLayouts.Values.Max(node => node.Y + node.Height) + ExecutionGraphLayoutSettings.CanvasMargin;
            canvasExtentsActivity.SetTag("canvas.width", canvasWidth)
                .SetTag("canvas.height", canvasHeight);
        }

        return new ExecutionGraphLayoutResult(
            nodeLayouts,
            edgeLayouts,
            canvasWidth,
            canvasHeight,
            structureLayering);
    }

    /// <summary>
    /// Lays out one sibling set as dependency stages: sequential stages flow left-to-right while siblings that can run in
    /// parallel within the same stage stack vertically. Returns the bounds of all siblings.
    /// </summary>
    private Rect LayoutDirectChildren(RuntimeExecutionTaskId? parentId, double originX, double originY)
    {
        Rect bounds = default;
        double currentX = originX;
        List<(IReadOnlyList<RuntimeExecutionTaskId> NodeIds, double Height)> stages = new();
        foreach (IReadOnlyList<RuntimeExecutionTaskId> stageIds in BuildSiblingStages(_projection.GetDirectChildIds(parentId)))
        {
            Rect stageBounds = LayoutChildrenVertically(stageIds, currentX, originY);
            stages.Add((stageIds, stageBounds.Height));
            bounds = bounds.Union(stageBounds);
            currentX = stageBounds.Right + ExecutionGraphLayoutSettings.ColumnGap;
        }

        /* Center each stage column within the tallest one so shorter parallel stacks do not cling to the top edge when a
           neighboring stage grows taller. A centered column stays inside the vertical extent of the tallest column, so the
           row bounds do not change. */
        foreach ((IReadOnlyList<RuntimeExecutionTaskId> stageIds, double stageHeight) in stages)
        {
            OffsetSubtrees(stageIds, 0, (bounds.Height - stageHeight) / 2.0);
        }

        return bounds;
    }

    /// <summary>
    /// Partitions one sibling set into dependency stages so siblings with no remaining intra-sibling dependencies share a
    /// stage and later dependents flow into columns to the right.
    /// </summary>
    private IReadOnlyList<IReadOnlyList<RuntimeExecutionTaskId>> BuildSiblingStages(IReadOnlyList<RuntimeExecutionTaskId> childIds)
    {
        if (childIds.Count <= 1)
        {
            return new[] { childIds };
        }

        /* A rolled-up dependency can point to a node deep inside a sibling group. The dependency or one of its ancestors is
           then that sibling, so one sibling group can stage after another even when the actual dependency lives on a deeper
           child node. */
        HashSet<RuntimeExecutionTaskId> siblingIds = childIds.ToHashSet();
        Dictionary<RuntimeExecutionTaskId, HashSet<RuntimeExecutionTaskId>> remainingDependencies = childIds.ToDictionary(
            childId => childId,
            childId => _projection.GetVisibleDependencyIds(childId)
                .SelectMany(dependencyId => _projection.GetVisibleAncestorIds(dependencyId).Prepend(dependencyId))
                .Where(siblingIds.Contains)
                .ToHashSet());
        List<RuntimeExecutionTaskId> remainingChildIds = childIds.ToList();
        List<IReadOnlyList<RuntimeExecutionTaskId>> stages = new();

        while (remainingChildIds.Count > 0)
        {
            List<RuntimeExecutionTaskId> stage = remainingChildIds
                .Where(childId => remainingDependencies[childId].Count == 0)
                .ToList();

            if (stage.Count == 0)
            {
                /* Valid execution plans are DAGs, so this fallback should only protect the UI from malformed data. When a
                   cycle slips through, preserve authored order instead of failing layout. */
                stage.Add(remainingChildIds[0]);
            }

            stages.Add(stage);
            HashSet<RuntimeExecutionTaskId> completedStageIds = stage.ToHashSet();
            remainingChildIds.RemoveAll(completedStageIds.Contains);

            foreach (HashSet<RuntimeExecutionTaskId> dependencySet in remainingDependencies.Values)
            {
                dependencySet.ExceptWith(completedStageIds);
            }
        }

        return stages;
    }

    /// <summary>
    /// Lays out one sibling set vertically, treating each child subtree like its own stacked track.
    /// </summary>
    private Rect LayoutChildrenVertically(IReadOnlyList<RuntimeExecutionTaskId> childIds, double originX, double originY)
    {
        Rect stackedBounds = default;
        double currentY = originY;
        foreach (RuntimeExecutionTaskId childId in childIds)
        {
            Rect childBounds = LayoutNodeSubtree(childId, originX, currentY);
            stackedBounds = stackedBounds.Union(childBounds);
            currentY = childBounds.Bottom + ExecutionGraphLayoutSettings.RowGap;
        }

        return stackedBounds;
    }

    /// <summary>
    /// Lays out one leaf task as a normal card, or one container task as a comment-style frame around its direct visible
    /// child nodes.
    /// </summary>
    private Rect LayoutNodeSubtree(RuntimeExecutionTaskId nodeId, double x, double y)
    {
        double width = _layoutState.GetMeasuredNodeWidth(nodeId);
        double height = ExecutionGraphLayoutSettings.NodeHeight;
        if (_projection.HasChildren(nodeId))
        {
            Rect childBounds = LayoutDirectChildren(
                nodeId,
                x + ExecutionGraphLayoutSettings.GroupPadding,
                y + ExecutionGraphLayoutSettings.GroupHeaderHeight + ExecutionGraphLayoutSettings.GroupPadding);

            /* Size the outer frame from the laid-out child bounds so nested groups use the same child extents that the
               canvas eventually renders. */
            width = Math.Max(width, childBounds.Right - x + ExecutionGraphLayoutSettings.GroupPadding);
            height = childBounds.Bottom - y + ExecutionGraphLayoutSettings.GroupPadding;

            /* The frame height always fits its children exactly, but a wide header can make the frame wider than they are.
               Center the children in that width so compact subtrees do not cling to the left edge. */
            OffsetSubtrees(
                _projection.GetDirectChildIds(nodeId),
                ((width - childBounds.Width) / 2.0) - ExecutionGraphLayoutSettings.GroupPadding,
                0);
        }

        Rect bounds = new(x, y, width, height);
        _nodeBounds[nodeId] = bounds;
        return bounds;
    }

    /// <summary>
    /// Moves the provided nodes and all of their visible descendants by the same amount, which preserves their relative
    /// positions. Offsets that are too small to notice are ignored.
    /// </summary>
    private void OffsetSubtrees(IReadOnlyList<RuntimeExecutionTaskId> rootIds, double deltaX, double deltaY)
    {
        if (Math.Abs(deltaX) <= ExecutionGraphLayoutSettings.WidthChangeThreshold &&
            Math.Abs(deltaY) <= ExecutionGraphLayoutSettings.WidthChangeThreshold)
        {
            return;
        }

        foreach (RuntimeExecutionTaskId rootId in rootIds)
        {
            _nodeBounds[rootId] = GetNodeBounds(rootId).Translate(new Vector(deltaX, deltaY));
            OffsetSubtrees(_projection.GetDirectChildIds(rootId), deltaX, deltaY);
        }
    }

    /// <summary>
    /// Builds the effective visible dependency edges between laid out graph nodes after layout has produced their coordinates.
    /// </summary>
    private List<ExecutionGraphEdgeLayout> BuildDependencyEdges()
    {
        List<ExecutionGraphEdgeLayout> edgeLayouts = new();
        foreach (RuntimeExecutionTaskId targetId in _projection.VisibleTaskIds)
        {
            foreach (RuntimeExecutionTaskId sourceId in _projection.GetVisibleDependencyIds(targetId))
            {
                /* Visible containment already communicates ancestor and descendant structure, so suppress dependency lines
                   inside the same visible branch after hidden-task collapsing remaps internal dependencies. The projection
                   already excludes the target's own subtree, so only its ancestors remain to be checked. */
                if (!_projection.IsVisibleAncestor(sourceId, targetId))
                {
                    edgeLayouts.Add(new ExecutionGraphEdgeLayout(sourceId, targetId, ResolveRoute(GetNodeBounds(sourceId), GetNodeBounds(targetId))));
                }
            }
        }

        return edgeLayouts;
    }

    /// <summary>
    /// Builds the structural layering snapshot so the canvas can interleave whole edges between unrelated groups.
    /// </summary>
    private ExecutionGraphStructureLayeringSnapshot BuildStructureLayeringSnapshot(IReadOnlyList<ExecutionGraphEdgeLayout> edgeLayouts)
    {
        List<(RuntimeExecutionTaskId GroupId, Rect Bounds)> orderedGroups;
        List<RuntimeExecutionTaskId> orderedGroupIds;
        /* Group ordering depends only on final container bounds, so cache those bounds once here and reuse them during
           the later crossed-group scan instead of rematerializing the same layouts inside the hot inner loop. */
        using (PerformanceActivityScope orderGroupsActivity = CorePerformanceTelemetry.StartActivity("ExecutionGraphLayout.BuildStructureLayering.OrderGroups")
            .SetTag("visible.node.count", _projection.VisibleTaskIds.Count))
        {
            orderedGroups = _projection.VisibleTaskIds
                .Where(_projection.HasChildren)
                .Select(taskId => (GroupId: taskId, Bounds: GetNodeBounds(taskId)))
                .OrderByDescending(group => group.Bounds.Width * group.Bounds.Height)
                .ToList();
            orderedGroupIds = orderedGroups.Select(group => group.GroupId).ToList();
            orderGroupsActivity.SetTag("group.count", orderedGroupIds.Count);
        }

        Dictionary<(RuntimeExecutionTaskId SourceId, RuntimeExecutionTaskId TargetId), ExecutionGraphEdgeLayeringConstraints> edgeConstraints;
        /* Edge-constraint resolution compares each visible edge against group ancestry and group intersections, so keep
           it separated from the simpler group-order derivation above and split the batch into the three major phases
           that can dominate larger graphs. */
        using (PerformanceActivityScope edgeConstraintsActivity = CorePerformanceTelemetry.StartActivity("ExecutionGraphLayout.BuildStructureLayering.ResolveEdgeConstraints")
            .SetTag("edge.count", edgeLayouts.Count)
            .SetTag("group.count", orderedGroupIds.Count))
        {
            // Both group lists hold one entry per edge, in the order of the edge layouts.
            List<HashSet<RuntimeExecutionTaskId>> groupsToRenderAboveByEdge = new(edgeLayouts.Count);
            List<List<RuntimeExecutionTaskId>> groupsToRenderBelowByEdge = new(edgeLayouts.Count);
            /* Ancestor collection walks the visible parent chain of each endpoint, so batch it separately from the later
               group-intersection scan and depth ordering. */
            using (PerformanceActivityScope collectAboveActivity = CorePerformanceTelemetry.StartActivity("ExecutionGraphLayout.BuildStructureLayering.ResolveEdgeConstraints.CollectAboveGroups")
                .SetTag("edge.count", edgeLayouts.Count))
            {
                foreach (ExecutionGraphEdgeLayout edge in edgeLayouts)
                {
                    HashSet<RuntimeExecutionTaskId> groupsToRenderAbove = new(_projection.GetVisibleAncestorIds(edge.SourceId));
                    groupsToRenderAbove.UnionWith(_projection.GetVisibleAncestorIds(edge.TargetId));
                    groupsToRenderAboveByEdge.Add(groupsToRenderAbove);
                }

                collectAboveActivity.SetTag("total.above.group.count", groupsToRenderAboveByEdge.Sum(groups => groups.Count));
            }

            /* Crossed-group scanning is the broadest part of the algorithm because every edge tests many unrelated group
               bounds, so expose that batch separately from ancestor collection and final list ordering. */
            using (PerformanceActivityScope scanCrossedGroupsActivity = CorePerformanceTelemetry.StartActivity("ExecutionGraphLayout.BuildStructureLayering.ResolveEdgeConstraints.ScanCrossedGroups")
                .SetTag("edge.count", edgeLayouts.Count)
                .SetTag("group.count", orderedGroupIds.Count))
            {
                int candidateGroupCheckCount = 0;
                foreach ((ExecutionGraphEdgeLayout edge, HashSet<RuntimeExecutionTaskId> groupsToRenderAbove) in edgeLayouts.Zip(groupsToRenderAboveByEdge))
                {
                    Rect edgeScanBounds = BuildEdgeGroupScanBounds(edge.SourceId, edge.TargetId);
                    List<RuntimeExecutionTaskId> groupsToRenderBelow = new();
                    foreach ((RuntimeExecutionTaskId groupId, Rect groupBounds) in orderedGroups)
                    {
                        if (groupsToRenderAbove.Contains(groupId))
                        {
                            continue;
                        }

                        candidateGroupCheckCount++;
                        /* Rect.Intersects also accepts a zero-width rectangle, but an edge between two faces at the same x
                           position has no horizontal extent that can cross a group. */
                        if (edgeScanBounds.Width > 0 && edgeScanBounds.Intersects(groupBounds))
                        {
                            groupsToRenderBelow.Add(groupId);
                        }
                    }

                    groupsToRenderBelowByEdge.Add(groupsToRenderBelow);
                }

                scanCrossedGroupsActivity.SetTag("candidate.group.check.count", candidateGroupCheckCount)
                    .SetTag("total.below.group.count", groupsToRenderBelowByEdge.Sum(groups => groups.Count));
            }

            /* Sorting the constraint lists repeatedly queries visible depth, so keep the final ordering work separate from
               the earlier ancestry and intersection scans. */
            using (PerformanceActivityScope orderConstraintListsActivity = CorePerformanceTelemetry.StartActivity("ExecutionGraphLayout.BuildStructureLayering.ResolveEdgeConstraints.OrderConstraintLists")
                .SetTag("edge.count", edgeLayouts.Count))
            {
                edgeConstraints = new(edgeLayouts.Count);
                for (int index = 0; index < edgeLayouts.Count; index++)
                {
                    ExecutionGraphEdgeLayout edge = edgeLayouts[index];
                    edgeConstraints[(edge.SourceId, edge.TargetId)] = new ExecutionGraphEdgeLayeringConstraints(
                        groupsToRenderAbove: groupsToRenderAboveByEdge[index].OrderBy(_projection.GetVisibleDepth).ToList(),
                        groupsToRenderBelow: groupsToRenderBelowByEdge[index].OrderBy(_projection.GetVisibleDepth).ToList());
                }

                orderConstraintListsActivity.SetTag("total.ordered.above.group.count", edgeConstraints.Values.Sum(constraints => constraints.GroupsToRenderAbove.Count))
                    .SetTag("total.ordered.below.group.count", edgeConstraints.Values.Sum(constraints => constraints.GroupsToRenderBelow.Count));
            }

            edgeConstraintsActivity.SetTag("edge.constraint.count", edgeConstraints.Count);
        }

        return new ExecutionGraphStructureLayeringSnapshot(orderedGroupIds, edgeConstraints);
    }

    /// <summary>
    /// Builds the conservative edge/group scan rectangle used by whole-edge layering.
    /// </summary>
    private Rect BuildEdgeGroupScanBounds(RuntimeExecutionTaskId sourceId, RuntimeExecutionTaskId targetId)
    {
        Rect sourceBounds = GetNodeBounds(sourceId);
        Rect targetBounds = GetNodeBounds(targetId);
        return new Rect(
            new Point(Math.Min(sourceBounds.Right, targetBounds.X), Math.Min(sourceBounds.Y, targetBounds.Y)),
            new Point(Math.Max(sourceBounds.Right, targetBounds.X), Math.Max(sourceBounds.Bottom, targetBounds.Bottom)));
    }

    /// <summary>
    /// Chooses the route between two laid out nodes using the existing straight-line and elbow heuristics.
    /// </summary>
    private static ExecutionGraphEdgeRoute ResolveRoute(Rect source, Rect target)
    {
        RoutedCoordinatePair verticalRoute = ResolveRouteCoordinates(
            GetSafeSpan(source.Y, source.Height, source.Height),
            GetSafeSpan(target.Y, target.Height, target.Height));
        if (verticalRoute.IsShared)
        {
            /* When the safe vertical spans overlap, keep the dependency as one straight horizontal segment through the
               shared band so tiny layout nudges do not jump the route onto unrelated node faces. */
            return new ExecutionGraphEdgeRoute(
            [
                new ExecutionGraphPoint(source.Right, verticalRoute.Source),
                new ExecutionGraphPoint(target.X, verticalRoute.Target)
            ]);
        }

        RoutedCoordinatePair horizontalRoute = ResolveRouteCoordinates(
            GetSafeSpan(source.X, source.Width, source.Height),
            GetSafeSpan(target.X, target.Width, target.Height));
        if (horizontalRoute.IsShared)
        {
            /* When the safe horizontal spans overlap instead, keep the route as one straight vertical segment that touches
               the correct outer faces rather than recentering to a detached midpoint. */
            bool sourceIsAboveTarget = verticalRoute.Source <= verticalRoute.Target;
            return new ExecutionGraphEdgeRoute(
            [
                new ExecutionGraphPoint(horizontalRoute.Source, sourceIsAboveTarget ? source.Bottom : source.Y),
                new ExecutionGraphPoint(horizontalRoute.Target, sourceIsAboveTarget ? target.Y : target.Bottom)
            ]);
        }

        /* When neither axis overlaps, connect the nearest safe endpoints picked by the same interval rule used for the
           straight-line cases. */
        ExecutionGraphPoint elbowStart = new(source.Right, verticalRoute.Source);
        ExecutionGraphPoint elbowEnd = new(target.X, verticalRoute.Target);
        double midpointX = elbowStart.X + Math.Max(ExecutionGraphLayoutSettings.EdgeElbowHorizontalInset, (elbowEnd.X - elbowStart.X) / 2.0);
        return new ExecutionGraphEdgeRoute(
        [
            elbowStart,
            new ExecutionGraphPoint(midpointX, elbowStart.Y),
            new ExecutionGraphPoint(midpointX, elbowEnd.Y),
            elbowEnd
        ]);
    }

    /// <summary>
    /// Returns the safe routing span of one node along one axis after applying the rounded-corner buffer. The buffer shrinks
    /// for short nodes so the span never inverts.
    /// </summary>
    private static SafeSpan GetSafeSpan(double start, double length, double nodeHeight)
    {
        double buffer = Math.Min(ExecutionGraphLayoutSettings.EdgeCornerBuffer, Math.Max(0.0, (nodeHeight / 2.0) - 1.0));
        return new SafeSpan(start + buffer, start + length - buffer);
    }

    /// <summary>
    /// Resolves the pair of coordinates that should be connected along one axis.
    /// </summary>
    private static RoutedCoordinatePair ResolveRouteCoordinates(SafeSpan sourceSpan, SafeSpan targetSpan)
    {
        if (sourceSpan.Overlaps(targetSpan))
        {
            /* Clamping the average of the two natural face centers shortens visible detours for mismatched node sizes while
               still guaranteeing a stable point inside the shared safe span. */
            double shared = Math.Clamp(
                (sourceSpan.Center + targetSpan.Center) / 2.0,
                Math.Max(sourceSpan.Start, targetSpan.Start),
                Math.Min(sourceSpan.End, targetSpan.End));
            return new RoutedCoordinatePair(shared, shared);
        }

        return sourceSpan.End < targetSpan.Start
            ? new RoutedCoordinatePair(sourceSpan.End, targetSpan.Start)
            : new RoutedCoordinatePair(sourceSpan.Start, targetSpan.End);
    }

    /// <summary>
    /// Returns the current rectangle of one visible node that the tree layout has already placed.
    /// </summary>
    private Rect GetNodeBounds(RuntimeExecutionTaskId nodeId)
    {
        return _nodeBounds.TryGetValue(nodeId, out Rect bounds)
            ? bounds
            : throw new InvalidOperationException($"No mutable layout exists for visible node '{nodeId}'.");
    }

    /// <summary>
    /// Creates the immutable node-layout snapshot consumed by view models.
    /// </summary>
    private ExecutionNodeLayout CreateNodeLayout(RuntimeExecutionTaskId nodeId)
    {
        Rect bounds = GetNodeBounds(nodeId);
        return new ExecutionNodeLayout(bounds.X, bounds.Y, bounds.Width, bounds.Height, _projection.HasChildren(nodeId));
    }

    /// <summary>
    /// Represents one buffered face span on a single axis so routing can reason about overlap and nearest endpoints.
    /// </summary>
    private readonly record struct SafeSpan(double Start, double End)
    {
        /// <summary>
        /// Gets the center point of the span.
        /// </summary>
        public double Center => Start + ((End - Start) / 2.0);

        /// <summary>
        /// Returns whether this span overlaps another span.
        /// </summary>
        public bool Overlaps(SafeSpan other)
        {
            return Start <= other.End && other.Start <= End;
        }
    }

    /// <summary>
    /// Carries the source and target coordinates chosen for one routing axis.
    /// </summary>
    private readonly record struct RoutedCoordinatePair(double Source, double Target)
    {
        /// <summary>
        /// Gets whether both ends share the same resolved coordinate.
        /// </summary>
        public bool IsShared => Math.Abs(Source - Target) <= 0.001;
    }
}
