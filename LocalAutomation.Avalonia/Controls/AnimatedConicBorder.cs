using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace LocalAutomation.Avalonia.Controls;

/// <summary>
/// Draws an animated border by rotating a conic brush with two opposing highlight wedges.
/// </summary>
public sealed class AnimatedConicBorder : Border
{
    // The number of degrees that the border rotates on each animation tick.
    private const double AngleStep = 6;
    private static readonly TimeSpan AnimationInterval = TimeSpan.FromMilliseconds(33);

    private readonly DispatcherTimer _animationTimer;
    private double _angle;

    /// <summary>
    /// Identifies whether the border animation should be visible and advancing.
    /// </summary>
    public static readonly StyledProperty<bool> IsAnimatedProperty =
        AvaloniaProperty.Register<AnimatedConicBorder, bool>(nameof(IsAnimated));

    /// <summary>
    /// Identifies the conic brush template used to generate the animated border frames. The border stays invisible until
    /// a style or caller supplies one.
    /// </summary>
    public static readonly StyledProperty<ConicGradientBrush?> AnimationBrushProperty =
        AvaloniaProperty.Register<AnimatedConicBorder, ConicGradientBrush?>(nameof(AnimationBrush));

    /// <summary>
    /// Creates the animated border control and prepares its local timer.
    /// </summary>
    public AnimatedConicBorder()
    {
        /* Keep the animation local to the control so callers can opt in anywhere they need an animated conic border
           without introducing any shared animation infrastructure or custom drawing surface. */
        _animationTimer = new DispatcherTimer { Interval = AnimationInterval };
        _animationTimer.Tick += HandleAnimationTick;

        BorderBrush = Brushes.Transparent;
        DetachedFromVisualTree += HandleDetachedFromVisualTree;
    }

    /// <summary>
    /// Gets or sets whether the border animation is active.
    /// </summary>
    public bool IsAnimated
    {
        get => GetValue(IsAnimatedProperty);
        set => SetValue(IsAnimatedProperty, value);
    }

    /// <summary>
    /// Gets or sets the conic brush template used to paint the animated border.
    /// </summary>
    public ConicGradientBrush? AnimationBrush
    {
        get => GetValue(AnimationBrushProperty);
        set => SetValue(AnimationBrushProperty, value);
    }

    /// <summary>
    /// Restarts the timer if the control comes back into view while still animated.
    /// </summary>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateAnimationState();
    }

    /// <summary>
    /// Reacts to configuration changes by refreshing the timer or brush immediately.
    /// </summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == IsAnimatedProperty)
        {
            UpdateAnimationState();
        }
        else if (change.Property == AnimationBrushProperty && IsAnimated)
        {
            BorderBrush = CreateAnimatedBrushFrame();
        }
    }

    /// <summary>
    /// Stops the timer when the border leaves the visual tree so inactive visuals do not keep ticking.
    /// </summary>
    private void HandleDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _animationTimer.Stop();
    }

    /// <summary>
    /// Advances the conic angle in small steady steps so the opposing highlights orbit smoothly.
    /// </summary>
    private void HandleAnimationTick(object? sender, EventArgs e)
    {
        _angle = (_angle + AngleStep) % 360;
        BorderBrush = CreateAnimatedBrushFrame();
    }

    /// <summary>
    /// Starts or stops the animation based on activation and attachment state, restoring a neutral border when inactive.
    /// </summary>
    private void UpdateAnimationState()
    {
        if (!IsAnimated || VisualRoot == null)
        {
            _animationTimer.Stop();
            BorderBrush = Brushes.Transparent;
            return;
        }

        BorderBrush = CreateAnimatedBrushFrame();
        _animationTimer.Start();
    }

    /// <summary>
    /// Clones the configured conic brush template and rotates it by the current animation angle. Without a template there
    /// is no brush, so the border draws nothing.
    /// </summary>
    private IBrush? CreateAnimatedBrushFrame()
    {
        if (AnimationBrush is not { } template)
        {
            return null;
        }

        GradientStops gradientStops = new();
        foreach (GradientStop stop in template.GradientStops)
        {
            gradientStops.Add(new GradientStop(stop.Color, stop.Offset));
        }

        return new ConicGradientBrush
        {
            Center = template.Center,
            Angle = template.Angle + _angle,
            Opacity = template.Opacity,
            SpreadMethod = template.SpreadMethod,
            Transform = template.Transform,
            TransformOrigin = template.TransformOrigin,
            GradientStops = gradientStops
        };
    }
}
