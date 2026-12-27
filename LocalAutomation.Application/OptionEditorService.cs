using System;
using System.Collections.Generic;
using LocalAutomation.Core;
using LocalAutomation.Extensions.Abstractions;

namespace LocalAutomation.Application;

/// <summary>
/// Resolves extension-provided property-grid adapter targets for runtime option sets while leaving simple option sets
/// bound directly to their raw model objects.
/// </summary>
public sealed class OptionEditorService
{
    private readonly ExtensionCatalog _catalog;
    // Reference equality ties each editor binding to the exact live option-set instance held by the parameter session.
    private readonly Dictionary<object, EditorBinding> _bindings = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Creates an option editor service around the shared extension catalog.
    /// </summary>
    public OptionEditorService(ExtensionCatalog catalog)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    }

    /// <summary>
    /// Returns the property-grid target object for the provided runtime option set.
    /// </summary>
    public object GetEditorTarget(object optionSet)
    {
        ArgumentNullException.ThrowIfNull(optionSet);

        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("GetEditorTarget")
            .SetTag("option_set.type", optionSet.GetType().Name);

        if (_bindings.TryGetValue(optionSet, out EditorBinding? binding))
        {
            activity.SetTag("cache.hit", true)
                .SetTag("adapter.type", binding.Adapter.GetType().Name)
                .SetTag("editor_target.type", binding.EditorTarget.GetType().Name);
            binding.Adapter.RefreshEditorTarget(optionSet, binding.EditorTarget);
            return binding.EditorTarget;
        }

        foreach (IOptionEditorAdapter adapter in _catalog.OptionEditorAdapters)
        {
            if (adapter.CanAdapt(optionSet))
            {
                object editorTarget = adapter.CreateEditorTarget(optionSet);
                _bindings[optionSet] = new EditorBinding(adapter, editorTarget);
                activity.SetTag("cache.hit", false)
                    .SetTag("adapter.type", adapter.GetType().Name)
                    .SetTag("editor_target.type", editorTarget.GetType().Name);
                return editorTarget;
            }
        }

        activity.SetTag("cache.hit", false)
            .SetTag("editor_target.type", optionSet.GetType().Name);
        return optionSet;
    }

    /// <summary>
    /// Stores the adapter/editor-target pair for one live option-set instance so adapter-backed editors can be reused
    /// and refreshed instead of recreated with every UI rebuild.
    /// </summary>
    /// <param name="Adapter">The adapter that created the editor target.</param>
    /// <param name="EditorTarget">The cached editor target bound into the property grid.</param>
    private sealed record EditorBinding(IOptionEditorAdapter Adapter, object EditorTarget);
}
