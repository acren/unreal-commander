using System;
using System.Collections.Generic;
using System.Linq;
using RuntimeExecutionTask = LocalAutomation.Runtime.ExecutionTask;
using RuntimeExecutionTaskId = LocalAutomation.Runtime.ExecutionTaskId;

namespace LocalAutomation.Avalonia.ExecutionGraph;

/// <summary>
/// Owns the persistent measured-width cache that survives across graph refreshes and subsequent layout passes.
/// </summary>
internal sealed class ExecutionGraphLayoutState
{
    private readonly Dictionary<RuntimeExecutionTaskId, double> _measuredNodeWidths = new();

    /// <summary>
    /// Keeps only the measured widths of nodes that are visible in the provided projection.
    /// </summary>
    public void RetainVisibleWidths(ExecutionGraphProjection projection)
    {
        ArgumentNullException.ThrowIfNull(projection);

        /* Width reuse should follow the next visible graph shape rather than the raw authored hierarchy. This keeps cached
           widths aligned with hidden-task collapsing rules for both leaf cards and retained group containers, so
           structural refreshes can keep stable widths on the first layout pass. */
        foreach (RuntimeExecutionTaskId taskId in _measuredNodeWidths.Keys.Where(taskId => !projection.HasVisibleTask(taskId)).ToList())
        {
            _measuredNodeWidths.Remove(taskId);
        }
    }

    /// <summary>
    /// Imports reusable measured widths from another layout state for the visible nodes in the provided snapshot.
    /// </summary>
    public void ImportRetainedVisibleWidths(ExecutionGraphLayoutState? sourceState, IReadOnlyList<RuntimeExecutionTask>? tasks, bool revealHiddenTasks)
    {
        if (sourceState == null || tasks == null)
        {
            return;
        }

        ExecutionGraphProjection projection = ExecutionGraphProjection.Create(tasks, revealHiddenTasks);
        foreach ((RuntimeExecutionTaskId taskId, double width) in sourceState._measuredNodeWidths)
        {
            if (projection.HasVisibleTask(taskId))
            {
                _measuredNodeWidths[taskId] = width;
            }
        }
    }

    /// <summary>
    /// Stores the measured natural width for one rendered graph control.
    /// </summary>
    public bool TrySetMeasuredNodeWidth(RuntimeExecutionTaskId taskId, double width)
    {
        double measuredWidth = Math.Max(ExecutionGraphLayoutSettings.NodeMinWidth, width);
        if (_measuredNodeWidths.TryGetValue(taskId, out double existingWidth) &&
            Math.Abs(existingWidth - measuredWidth) <= ExecutionGraphLayoutSettings.WidthChangeThreshold)
        {
            return false;
        }

        _measuredNodeWidths[taskId] = measuredWidth;
        return true;
    }

    /// <summary>
    /// Returns the measured width for one node, falling back to the graph minimum width before any control measurement.
    /// </summary>
    public double GetMeasuredNodeWidth(RuntimeExecutionTaskId taskId)
    {
        return _measuredNodeWidths.TryGetValue(taskId, out double width)
            ? width
            : ExecutionGraphLayoutSettings.NodeMinWidth;
    }
}
