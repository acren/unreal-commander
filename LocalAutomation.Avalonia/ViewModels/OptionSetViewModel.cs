using System;
using LocalAutomation.Runtime;

namespace LocalAutomation.Avalonia.ViewModels;

/// <summary>
/// Adapts an operation option set into a property-grid-backed card for the Avalonia parity shell.
/// </summary>
public class OptionSetViewModel : ViewModelBase
{
    /// <summary>
    /// Creates an option set view model around a runtime operation options instance.
    /// </summary>
    public OptionSetViewModel(OperationOptions options, object? propertyGridTarget = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        Name = options.Name;
        PropertyGridTarget = propertyGridTarget ?? options;
    }

    /// <summary>
    /// Gets the object currently presented to the property grid for this option set.
    /// </summary>
    public object PropertyGridTarget { get; }

    /// <summary>
    /// Gets the title shown by the shell.
    /// </summary>
    public string Name { get; }

}
