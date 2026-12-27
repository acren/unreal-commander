using System;
using System.Collections.Generic;
using System.Linq;
using RuntimeExecutionTask = LocalAutomation.Runtime.ExecutionTask;
using RuntimeExecutionTaskId = LocalAutomation.Runtime.ExecutionTaskId;

namespace LocalAutomation.Avalonia.ExecutionGraph;

/// <summary>
/// Represents the visible execution-graph hierarchy after hidden tasks have optionally been collapsed out of the UI.
/// </summary>
internal sealed class ExecutionGraphProjection
{
    /// <summary>
    /// Gets the empty projection used before a task snapshot has been loaded.
    /// </summary>
    public static ExecutionGraphProjection Empty { get; } = new(Array.Empty<RuntimeExecutionTask>(), revealHiddenTasks: false);

    private readonly Dictionary<RuntimeExecutionTaskId, RuntimeExecutionTask> _rawTasksById = new();
    private readonly Dictionary<RuntimeExecutionTaskId, List<RuntimeExecutionTaskId>> _childrenByParentId = new();
    private readonly Dictionary<RuntimeExecutionTaskId, RuntimeExecutionTaskId> _visibleTaskIdByRawTaskId = new();
    private readonly Dictionary<RuntimeExecutionTaskId, List<RuntimeExecutionTaskId>> _ownedRawTaskIdsByVisibleNodeId = new();
    // Has one entry for every visible task, so its keys also tell which tasks are visible.
    private readonly Dictionary<RuntimeExecutionTaskId, RuntimeExecutionTaskId[]> _visibleAncestorIdsByTaskId = new();

    /// <summary>
    /// Creates one projection from the provided raw task snapshot and hidden-task visibility policy.
    /// </summary>
    public static ExecutionGraphProjection Create(IReadOnlyList<RuntimeExecutionTask> tasks, bool revealHiddenTasks)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        return new ExecutionGraphProjection(tasks, revealHiddenTasks);
    }

    /// <summary>
    /// Gets the visible node ids in deterministic source-task order.
    /// </summary>
    public IReadOnlyList<RuntimeExecutionTaskId> VisibleTaskIds { get; }

    /// <summary>
    /// Gets the visible root node ids.
    /// </summary>
    public IReadOnlyList<RuntimeExecutionTaskId> RootTaskIds { get; }

    /// <summary>
    /// Returns whether the provided task id is currently visible in the projected graph.
    /// </summary>
    public bool HasVisibleTask(RuntimeExecutionTaskId taskId)
    {
        return _visibleAncestorIdsByTaskId.ContainsKey(taskId);
    }

    /// <summary>
    /// Returns the raw task for the provided visible task id.
    /// </summary>
    public RuntimeExecutionTask GetRawTask(RuntimeExecutionTaskId taskId)
    {
        return _rawTasksById.TryGetValue(taskId, out RuntimeExecutionTask? task)
            ? task
            : throw new InvalidOperationException($"No raw execution task exists for '{taskId}'.");
    }

    /// <summary>
    /// Returns the direct visible child ids for one visible parent or for the root level when the parent id is null.
    /// </summary>
    public IReadOnlyList<RuntimeExecutionTaskId> GetDirectChildIds(RuntimeExecutionTaskId? parentId)
    {
        if (parentId == null)
        {
            return RootTaskIds;
        }

        return _childrenByParentId.TryGetValue(parentId.Value, out List<RuntimeExecutionTaskId>? childIds)
            ? childIds
            : Array.Empty<RuntimeExecutionTaskId>();
    }

    /// <summary>
    /// Returns whether the provided visible task currently owns any direct visible child nodes.
    /// </summary>
    public bool HasChildren(RuntimeExecutionTaskId taskId)
    {
        return GetDirectChildIds(taskId).Count > 0;
    }

    /// <summary>
    /// Returns the visible nodes that this visible node effectively depends on after descendant raw-task dependencies are
    /// rolled up to visible owners. Dependencies that remain inside the same visible subtree are excluded because they do
    /// not affect sibling staging or inter-node edges outside that subtree.
    /// </summary>
    public IReadOnlyList<RuntimeExecutionTaskId> GetVisibleDependencyIds(RuntimeExecutionTaskId visibleNodeId)
    {
        HashSet<RuntimeExecutionTaskId> dependencyIds = new();
        foreach (RuntimeExecutionTaskId rawTaskId in EnumerateOwnedTaskSubtreeIds(visibleNodeId))
        {
            foreach (RuntimeExecutionTaskId dependencyId in GetRawTask(rawTaskId).Dependencies)
            {
                /* Rolled-up dependencies should only represent constraints outside the current visible subtree. When one
                   descendant depends on another descendant that is still rendered inside the same container, containment
                   already communicates that relationship and the parent container must not look externally blocked by its
                   own children. */
                if (ResolveVisibleTaskId(dependencyId) is RuntimeExecutionTaskId visibleDependencyId &&
                    visibleDependencyId != visibleNodeId &&
                    !IsVisibleAncestor(visibleNodeId, visibleDependencyId))
                {
                    dependencyIds.Add(visibleDependencyId);
                }
            }
        }

        return dependencyIds.ToList();
    }

    /// <summary>
    /// Resolves one raw task id to the visible node that currently represents it in the collapsed graph: the task itself
    /// or its nearest visible ancestor. Returns null when neither is in the projection.
    /// </summary>
    public RuntimeExecutionTaskId? ResolveVisibleTaskId(RuntimeExecutionTaskId rawTaskId)
    {
        return _visibleTaskIdByRawTaskId.TryGetValue(rawTaskId, out RuntimeExecutionTaskId visibleTaskId)
            ? visibleTaskId
            : null;
    }

    /// <summary>
    /// Returns whether one visible task currently sits in the ancestor chain of another visible task.
    /// </summary>
    public bool IsVisibleAncestor(RuntimeExecutionTaskId ancestorId, RuntimeExecutionTaskId descendantId)
    {
        return GetVisibleAncestorIds(descendantId).Contains(ancestorId);
    }

    /// <summary>
    /// Returns the cached visible ancestor chain for one visible node id ordered from the direct parent upward.
    /// </summary>
    public IReadOnlyList<RuntimeExecutionTaskId> GetVisibleAncestorIds(RuntimeExecutionTaskId nodeId)
    {
        return _visibleAncestorIdsByTaskId.TryGetValue(nodeId, out RuntimeExecutionTaskId[]? ancestorIds)
            ? ancestorIds
            : Array.Empty<RuntimeExecutionTaskId>();
    }

    /// <summary>
    /// Returns the visible hierarchy depth for the provided visible node id.
    /// </summary>
    public int GetVisibleDepth(RuntimeExecutionTaskId nodeId)
    {
        return GetVisibleAncestorIds(nodeId).Count;
    }

    /// <summary>
    /// Returns the selected task id plus every descendant raw task id owned by that visible subtree.
    /// </summary>
    public IReadOnlyList<RuntimeExecutionTaskId> GetTaskSubtreeIds(RuntimeExecutionTaskId rootId)
    {
        return EnumerateOwnedTaskSubtreeIds(rootId).ToList();
    }

    /// <summary>
    /// Creates one immutable projection instance from a complete task snapshot, where every parent id refers to a task in
    /// the same snapshot.
    /// </summary>
    private ExecutionGraphProjection(IReadOnlyList<RuntimeExecutionTask> tasks, bool revealHiddenTasks)
    {
        // Ancestry can refer to tasks later in the snapshot, so index all tasks before any parent chain is climbed.
        foreach (RuntimeExecutionTask task in tasks)
        {
            _rawTasksById[task.Id] = task;
        }

        List<RuntimeExecutionTaskId> visibleTaskIds = new();
        List<RuntimeExecutionTaskId> rootTaskIds = new();
        foreach (RuntimeExecutionTask task in tasks)
        {
            RuntimeExecutionTaskId[] visibleAncestorIds = EnumerateVisibleAncestorIds(task, revealHiddenTasks).ToArray();
            RuntimeExecutionTaskId? visibleParentId = visibleAncestorIds.Length > 0 ? visibleAncestorIds[0] : null;
            bool isVisible = ShouldRenderTask(task, revealHiddenTasks);

            // The nearest visible ancestor represents a hidden task. A hidden task without one stays unmapped.
            if ((isVisible ? task.Id : visibleParentId) is RuntimeExecutionTaskId visibleOwnerId)
            {
                _visibleTaskIdByRawTaskId[task.Id] = visibleOwnerId;
                AddToList(_ownedRawTaskIdsByVisibleNodeId, visibleOwnerId, task.Id);
            }

            if (!isVisible)
            {
                continue;
            }

            visibleTaskIds.Add(task.Id);
            _visibleAncestorIdsByTaskId[task.Id] = visibleAncestorIds;
            if (visibleParentId is RuntimeExecutionTaskId parentId)
            {
                AddToList(_childrenByParentId, parentId, task.Id);
            }
            else
            {
                rootTaskIds.Add(task.Id);
            }
        }

        VisibleTaskIds = visibleTaskIds;
        RootTaskIds = rootTaskIds;
    }

    /// <summary>
    /// Enumerates one visible subtree's owned raw ids without exposing the internal ownership dictionary directly.
    /// </summary>
    private IEnumerable<RuntimeExecutionTaskId> EnumerateOwnedTaskSubtreeIds(RuntimeExecutionTaskId rootId)
    {
        if (_ownedRawTaskIdsByVisibleNodeId.TryGetValue(rootId, out List<RuntimeExecutionTaskId>? ownedTaskIds))
        {
            foreach (RuntimeExecutionTaskId taskId in ownedTaskIds)
            {
                yield return taskId;
            }
        }

        foreach (RuntimeExecutionTaskId childId in GetDirectChildIds(rootId))
        {
            foreach (RuntimeExecutionTaskId descendantId in EnumerateOwnedTaskSubtreeIds(childId))
            {
                yield return descendantId;
            }
        }
    }

    /// <summary>
    /// Climbs raw ancestry and enumerates the visible ancestors from the direct visible parent upward.
    /// </summary>
    private IEnumerable<RuntimeExecutionTaskId> EnumerateVisibleAncestorIds(RuntimeExecutionTask task, bool revealHiddenTasks)
    {
        while (task.ParentId is RuntimeExecutionTaskId parentId && _rawTasksById.TryGetValue(parentId, out RuntimeExecutionTask? parentTask))
        {
            if (ShouldRenderTask(parentTask, revealHiddenTasks))
            {
                yield return parentId;
            }

            task = parentTask;
        }
    }

    /// <summary>
    /// Appends one id to the list stored under the provided key and creates that list on first use.
    /// </summary>
    private static void AddToList(
        Dictionary<RuntimeExecutionTaskId, List<RuntimeExecutionTaskId>> listsByKey,
        RuntimeExecutionTaskId key,
        RuntimeExecutionTaskId value)
    {
        if (!listsByKey.TryGetValue(key, out List<RuntimeExecutionTaskId>? list))
        {
            list = new List<RuntimeExecutionTaskId>();
            listsByKey[key] = list;
        }

        list.Add(value);
    }

    /// <summary>
    /// Returns whether one raw task should appear as a visible node.
    /// </summary>
    private static bool ShouldRenderTask(RuntimeExecutionTask task, bool revealHiddenTasks)
    {
        return revealHiddenTasks || !task.IsHiddenInGraph;
    }
}
