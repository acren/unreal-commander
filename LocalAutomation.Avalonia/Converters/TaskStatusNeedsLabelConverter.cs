using System;
using System.Globalization;
using Avalonia.Data.Converters;

namespace LocalAutomation.Avalonia.Converters;

/// <summary>
/// Decides whether a compact task cell must name its status. Running and completed tasks show their time beside the dot,
/// so a label would only crowd a narrow column. Every other state needs its label to say what the dot means.
/// </summary>
public sealed class TaskStatusNeedsLabelConverter : IValueConverter
{
    /// <summary>
    /// Returns whether the provided display status needs a visible label.
    /// </summary>
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is not (ExecutionTaskDisplayStatus.Running or ExecutionTaskDisplayStatus.Completed);
    }

    /// <summary>
    /// Fails because a label decision cannot be converted back to a status.
    /// </summary>
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
