using Avalonia;
using Avalonia.Controls;

namespace LocalAutomation.Avalonia.Controls;

/// <summary>
/// Hosts visible node content and exposes the child's unconstrained intrinsic width alongside the normal arranged layout
/// pass so parent controls can react to real XAML width changes without creating detached duplicate controls.
/// </summary>
public class IntrinsicSizeHost : Decorator
{
    private double _intrinsicWidth;

    /// <summary>
    /// Identifies the most recent intrinsic width computed from the hosted content.
    /// </summary>
    public static readonly DirectProperty<IntrinsicSizeHost, double> IntrinsicWidthProperty =
        AvaloniaProperty.RegisterDirect<IntrinsicSizeHost, double>(
            nameof(IntrinsicWidth),
            host => host.IntrinsicWidth);

    /// <summary>
    /// Gets the latest unconstrained intrinsic width reported by the hosted content.
    /// </summary>
    public double IntrinsicWidth
    {
        get => _intrinsicWidth;
        private set => SetAndRaise(IntrinsicWidthProperty, ref _intrinsicWidth, value);
    }

    /// <summary>
    /// Measures the child twice: once unconstrained to capture its intrinsic desired width, then again with the real
    /// available size so the visible control tree still participates in Avalonia layout normally.
    /// </summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child == null)
        {
            return default;
        }

        Child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        IntrinsicWidth = Child.DesiredSize.Width;
        Child.Measure(availableSize);
        return Child.DesiredSize;
    }

    /// <summary>
    /// Arranges the hosted content inside the slot chosen by the parent layout container.
    /// </summary>
    protected override Size ArrangeOverride(Size finalSize)
    {
        Child?.Arrange(new Rect(finalSize));
        return finalSize;
    }
}
