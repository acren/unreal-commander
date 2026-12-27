using System;
using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;

namespace LocalAutomation.Avalonia.Converters;

/// <summary>
/// Converts a tree depth into the left indent of its row title.
/// </summary>
public sealed class DepthToIndentConverter : IValueConverter
{
    // Wide enough to show nesting without using much of the title column.
    private const double IndentPerLevel = 16;

    /// <summary>
    /// Returns the left margin for the provided depth.
    /// </summary>
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is int depth
            ? new Thickness(depth * IndentPerLevel, 0, 0, 0)
            : throw new ArgumentException("A tree depth is required.", nameof(value));
    }

    /// <summary>
    /// Fails because an indent is never edited.
    /// </summary>
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
