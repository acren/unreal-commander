using System;
using System.Collections.Generic;
using System.Linq;

namespace LocalAutomation.Avalonia.ExecutionGraph;

/// <summary>
/// Represents one point in execution-graph world space.
/// </summary>
internal readonly record struct ExecutionGraphPoint(double X, double Y);

/// <summary>
/// Carries the routed points for one dependency edge after layout has chosen the actual face-to-face path.
/// </summary>
internal sealed class ExecutionGraphEdgeRoute
{
    /// <summary>
    /// Creates one immutable dependency route from the provided world-space points.
    /// </summary>
    public ExecutionGraphEdgeRoute(IReadOnlyList<ExecutionGraphPoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);

        if (points.Count < 2)
        {
            throw new ArgumentException("An execution-graph edge route requires at least two points.", nameof(points));
        }

        Points = points.ToArray();
    }

    /// <summary>
    /// Gets the ordered route points.
    /// </summary>
    public IReadOnlyList<ExecutionGraphPoint> Points { get; }
}
