using System;
using Avalonia;
using Avalonia.Controls;

namespace LocalAutomation.Avalonia.Controls;

/// <summary>
/// Arranges three children in one row: the start content, a message, and the end content. The message is next to the end
/// content when it fits there on one line. Otherwise it gets the full width below the row.
/// </summary>
public sealed class MessageRow : Panel
{
    // The gap between the children, both in the row and above a message below it.
    private const double Spacing = 12;

    // The result of the last measure pass, because the final size of the message no longer shows if it fits on one line.
    private bool _isMessageBelow;

    /// <summary>
    /// Selects the position of the message and returns the size that this position needs.
    /// </summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        // Without a width limit, the message reports the width of its text on one line.
        foreach (Control child in Children)
        {
            child.Measure(Size.Infinity);
        }

        (Control start, Control message, Control end) = (Children[0], Children[1], Children[2]);
        double rowWidth = start.DesiredSize.Width + message.DesiredSize.Width + end.DesiredSize.Width + 2 * Spacing;
        double rowHeight = GetRowHeight();

        _isMessageBelow = rowWidth > availableSize.Width;
        if (!_isMessageBelow)
        {
            return new Size(rowWidth, Math.Max(rowHeight, message.DesiredSize.Height));
        }

        // The text wraps at the full width.
        message.Measure(availableSize.WithHeight(double.PositiveInfinity));
        return new Size(availableSize.Width, rowHeight + Spacing + message.DesiredSize.Height);
    }

    /// <summary>
    /// Puts the start and end content at the two sides and the message at its measured position.
    /// </summary>
    protected override Size ArrangeOverride(Size finalSize)
    {
        (Control start, Control message, Control end) = (Children[0], Children[1], Children[2]);
        double rowHeight = _isMessageBelow ? GetRowHeight() : finalSize.Height;
        double endLeft = finalSize.Width - end.DesiredSize.Width;

        start.Arrange(new Rect(0, 0, start.DesiredSize.Width, rowHeight));
        end.Arrange(new Rect(endLeft, 0, end.DesiredSize.Width, rowHeight));
        message.Arrange(_isMessageBelow
            ? new Rect(0, rowHeight + Spacing, finalSize.Width, message.DesiredSize.Height)
            : new Rect(endLeft - Spacing - message.DesiredSize.Width, 0, message.DesiredSize.Width, rowHeight));
        return finalSize;
    }

    /// <summary>
    /// Returns the height that the start and end content need.
    /// </summary>
    private double GetRowHeight()
    {
        return Math.Max(Children[0].DesiredSize.Height, Children[2].DesiredSize.Height);
    }
}
