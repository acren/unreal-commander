using System;
using System.Linq;
using Avalonia.Data.Converters;
using LocalAutomation.Avalonia.ViewModels;

namespace LocalAutomation.Avalonia.Converters;

/// <summary>
/// Decides what a narrow task cell shows. A cell has room for one value beside its warning and error counts, so it shows
/// the time of a running or completed task and the status of every other task.
/// </summary>
public static class TaskCellConverters
{
    /// <summary>
    /// Returns whether a cell shows the time. The time of a waiting task is mostly waiting, so its status says more.
    /// </summary>
    public static IValueConverter ShowsTime { get; } = new FuncValueConverter<ExecutionTaskDisplayStatus, bool>(HasTime);

    /// <summary>
    /// Returns whether a cell names the status, which it does whenever it does not show the time.
    /// </summary>
    public static IValueConverter ShowsStatus { get; } = new FuncValueConverter<ExecutionTaskDisplayStatus, bool>(status => !HasTime(status));

    /// <summary>
    /// Combines a status and an optional duration into the full description for the cell tooltip.
    /// </summary>
    public static IMultiValueConverter Description { get; } = new FuncMultiValueConverter<object?, string>(values =>
    {
        object?[] parts = values.ToArray();
        // Bindings report placeholder values until the cell has its task.
        if (parts is not [ExecutionTaskDisplayStatus status, _])
        {
            return string.Empty;
        }

        string label = ExecutionTaskStatusDisplay.GetLabel(status);
        return parts[1] is TimeSpan duration ? $"{label}, {ExecutionGraphViewModel.FormatDuration(duration)}" : label;
    });

    /// <summary>
    /// Returns whether the time is the more useful value for a status.
    /// </summary>
    private static bool HasTime(ExecutionTaskDisplayStatus status)
    {
        return status is ExecutionTaskDisplayStatus.Running or ExecutionTaskDisplayStatus.Completed;
    }
}
