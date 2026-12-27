using System;
using System.Globalization;
using Avalonia.Data.Converters;

namespace LocalAutomation.Avalonia.Converters;

/// <summary>
/// Decides whether a compact task cell must name its status. Planned, running, and completed are the expected states and
/// need only their dot, so the remaining states stand out in a large table.
/// </summary>
public sealed class TaskStatusNeedsLabelConverter : IValueConverter
{
    /// <summary>
    /// Returns whether the provided display status needs a visible label.
    /// </summary>
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is not (ExecutionTaskDisplayStatus.Planned or ExecutionTaskDisplayStatus.Running or ExecutionTaskDisplayStatus.Completed);
    }

    /// <summary>
    /// Fails because a label decision cannot be converted back to a status.
    /// </summary>
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
