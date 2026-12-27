using Avalonia.Controls;
using LocalAutomation.Avalonia.ViewModels;

namespace LocalAutomation.Avalonia.Controls;

/// <summary>
/// Centralizes the semantic execution-graph classes used by controls and generated edge paths.
/// </summary>
internal static class ExecutionStatusClasses
{
    /// <summary>
    /// Applies the shared interaction and status classes of one graph node to one of its visual layers.
    /// </summary>
    public static void ApplyNodeClasses(Classes classes, ExecutionNodeViewModel node, bool isHovered, bool isPressed)
    {
        classes.Set("selected", node.IsSelected);
        classes.Set("hover", isHovered);
        classes.Set("pressed", isPressed);
        ApplyStatusClasses(classes, node.Task.DisplayStatus);
    }

    /// <summary>
    /// Applies the shared semantic status classes used by the execution-graph and status-indicator styles.
    /// </summary>
    public static void ApplyStatusClasses(Classes classes, ExecutionTaskDisplayStatus status)
    {
        /* Graph styling keys follow the user-facing semantic outcome. Callers pass lifecycle state separately when they
           need active-running affordances such as animation. Planned/queued, dependency-blocked, explicit lock-waiting, and
           the inactive terminal states each have grouped styling so the graph can distinguish untouched, resource-blocked,
           and inactive work cleanly. */
        classes.Set("pending", status is ExecutionTaskDisplayStatus.Queued or ExecutionTaskDisplayStatus.AwaitingDependency);
        classes.Set("queued", status is ExecutionTaskDisplayStatus.Queued);
        classes.Set("awaiting-dependency", status is ExecutionTaskDisplayStatus.AwaitingDependency);
        classes.Set("awaiting-lock", status is ExecutionTaskDisplayStatus.AwaitingLock);
        classes.Set("planned", status is ExecutionTaskDisplayStatus.Planned);
        classes.Set("skipped", status is ExecutionTaskDisplayStatus.Skipped);
        classes.Set("disabled", status is ExecutionTaskDisplayStatus.Disabled);
        classes.Set("running", status is ExecutionTaskDisplayStatus.Running);
        classes.Set("completed", status is ExecutionTaskDisplayStatus.Completed);
        classes.Set("failed", status is ExecutionTaskDisplayStatus.Failed);
        classes.Set("cancelled", status is ExecutionTaskDisplayStatus.Cancelled);
        classes.Set("interrupted", status is ExecutionTaskDisplayStatus.Interrupted);
    }
}
