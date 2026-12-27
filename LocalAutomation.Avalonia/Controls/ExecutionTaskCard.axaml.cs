using System;
using System.ComponentModel;
using Avalonia;
using LocalAutomation.Avalonia.ExecutionGraph;
using LocalAutomation.Avalonia.ViewModels;

namespace LocalAutomation.Avalonia.Controls;

/// <summary>
/// Renders one execution-graph task card so graph canvas code only needs to place it and connect graph interactions.
/// </summary>
public partial class ExecutionTaskCard : ExecutionGraphNodeControlBase
{
    /// <summary>
    /// Identifies the rendered height for the task card.
    /// </summary>
    public static readonly StyledProperty<double> CardHeightProperty =
        AvaloniaProperty.Register<ExecutionTaskCard, double>(nameof(CardHeight));

    /// <summary>
    /// Creates the XAML-backed execution-graph task card control.
    /// </summary>
    public ExecutionTaskCard()
    {
        InitializeComponent();
        InitializeNodeControl(clickSurfaceName: nameof(ClickSurface), intrinsicHostName: nameof(ContentIntrinsicHost));
    }

    /// <summary>
    /// Gets or sets the rendered height for the task card.
    /// </summary>
    public double CardHeight
    {
        get => GetValue(CardHeightProperty);
        set => SetValue(CardHeightProperty, value);
    }

    /// <summary>
    /// Reapplies status-owned visuals whenever the nested task view model changes in a way that affects semantic styling
    /// or the running animation state.
    /// </summary>
    protected override void HandleObservedTaskPropertyChangedCore(string? propertyName)
    {
        if (string.IsNullOrWhiteSpace(propertyName) ||
            string.Equals(propertyName, nameof(ExecutionTaskViewModel.State), StringComparison.Ordinal) ||
            string.Equals(propertyName, nameof(ExecutionTaskViewModel.DisplayStatus), StringComparison.Ordinal))
        {
            ApplySemanticClasses();
        }
    }

    /// <summary>
    /// Applies the task-card semantic classes consumed by the local Avalonia styles and forwards whether the extracted
    /// animated border control should be active for the current task status.
    /// </summary>
    protected override void ApplySemanticClassesCore(ExecutionNodeViewModel observedNode, bool isHovered, bool isPressed)
    {
        /* The outer click surface carries whole-card opacity treatment, while the inner shells still own fill and stroke
           styling. All three layers need the same semantic classes so the styles can compose predictably. */
        ExecutionStatusClasses.ApplyNodeClasses(ClickSurface.Classes, observedNode, isHovered, isPressed);
        ExecutionStatusClasses.ApplyNodeClasses(CardBackgroundShell.Classes, observedNode, isHovered, isPressed);
        ExecutionStatusClasses.ApplyNodeClasses(CardBorderChrome.Classes, observedNode, isHovered, isPressed);
        ExecutionStatusClasses.ApplyStatusClasses(AnimatedBorderChrome.Classes, observedNode.Task.DisplayStatus);

        /* Let the extracted control own the timer and conic brush creation while the task card only forwards whether the
           current task status should display the animated accent treatment. */
        AnimatedBorderChrome.IsAnimated = observedNode.Task.State == global::LocalAutomation.Runtime.ExecutionTaskState.Running;
    }

    /// <summary>
    /// Converts the hosted intrinsic content width into the final intrinsic task-card width consumed by graph layout.
    /// </summary>
    protected override double ComputeIntrinsicNodeWidth(double intrinsicContentWidth)
    {
        return Math.Max(ExecutionGraphLayoutSettings.NodeMinWidth, intrinsicContentWidth);
    }
}
