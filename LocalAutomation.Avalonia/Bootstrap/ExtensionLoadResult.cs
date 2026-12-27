using System;
using System.Collections.Generic;
using LocalAutomation.Extensions.Abstractions;

namespace LocalAutomation.Avalonia.Bootstrap;

/// <summary>
/// Captures the outcome of bundled extension discovery so startup can continue with partial success while still
/// surfacing actionable diagnostics.
/// </summary>
public sealed class ExtensionLoadResult
{
    /// <summary>
    /// Gets the successfully created extension modules in discovery order.
    /// </summary>
    public List<IExtensionModule> Modules { get; } = new();

    /// <summary>
    /// Gets the human-readable startup warnings collected while scanning bundled extensions.
    /// </summary>
    public List<string> Warnings { get; } = new();

    /// <summary>
    /// Gets the human-readable startup errors collected while scanning bundled extensions.
    /// </summary>
    public List<string> Errors { get; } = new();
}
