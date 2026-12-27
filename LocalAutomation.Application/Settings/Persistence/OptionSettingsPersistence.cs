using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using LocalAutomation.Core;
using LocalAutomation.Extensions.Abstractions;
using LocalAutomation.Runtime;
using Newtonsoft.Json.Linq;

namespace LocalAutomation.Application;

/// <summary>
/// Applies and captures target-scoped option-set owners through the shared persistence primitives.
/// </summary>
internal sealed class OptionSettingsPersistence
{
    // Descriptor lists are cached by owner type because reflected metadata and generated owner prefixes are stable at runtime.
    private readonly Dictionary<Type, IReadOnlyList<PersistedSettingDescriptor>> _descriptorCache = new();
    // The catalog supplies operation descriptors and extension ownership for option-generated key prefixes.
    private readonly ExtensionCatalog _catalog;
    // The engine reads supplied layers and captures sparse writes for supplied descriptors.
    private readonly LayeredSettingsPersistenceEngine _engine;
    // Layer definitions are materialized outside the engine so target file policy stays in application code.
    private readonly SettingsLayerDefinitionProvider _layerDefinitions;

    /// <summary>
    /// Creates the option interaction boundary for the shared application persistence engine. The service container
    /// needs this constructor to be public.
    /// </summary>
    public OptionSettingsPersistence(
        LayeredSettingsPersistenceEngine engine,
        SettingsLayerDefinitionProvider layerDefinitions,
        ExtensionCatalog catalog)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _layerDefinitions = layerDefinitions ?? throw new ArgumentNullException(nameof(layerDefinitions));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    }

    /// <summary>
    /// Applies effective target-scoped persisted values to the provided live option-set owners.
    /// </summary>
    public void ApplyOptionValues(IEnumerable<object> optionSets, IOperationTarget? target)
    {
        if (!_layerDefinitions.TryCreateTargetLayers(target, out TargetTypeId targetTypeId, out IReadOnlyList<LayeredSettingsPersistenceEngine.LayerDefinition> layers))
        {
            return;
        }

        List<object> optionSetList = optionSets?.ToList() ?? throw new ArgumentNullException(nameof(optionSets));
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ApplyOptionValues")
            .SetTag("target.type", targetTypeId.Value)
            .SetTag("count", optionSetList.Count);

        IReadOnlyDictionary<string, JToken> resolvedValues = _engine.ResolveEffectiveValues(layers);
        int descriptorCount = 0;
        foreach (object optionSet in optionSetList)
        {
            IReadOnlyList<PersistedSettingDescriptor> descriptors = GetOptionSetDescriptors(optionSet.GetType());
            descriptorCount += descriptors.Count;
            _engine.ApplyValues(optionSet, descriptors, resolvedValues);
        }

        activity.SetTag("resolved_value.count", resolvedValues.Count)
            .SetTag("descriptor.count", descriptorCount);
    }

    /// <summary>
    /// Captures target-scoped option-set values into a detached sparse write batch.
    /// </summary>
    public PersistedSettingsWriteBatch CaptureOptionValues(IEnumerable<object> optionSets, IOperationTarget? target)
    {
        PersistedSettingsWriteBatch batch = new();
        if (!_layerDefinitions.TryCreateTargetLayers(target, out _, out IReadOnlyList<LayeredSettingsPersistenceEngine.LayerDefinition> layers))
        {
            return batch;
        }

        ArgumentNullException.ThrowIfNull(optionSets);

        foreach (object optionSet in optionSets)
        {
            IReadOnlyList<PersistedSettingDescriptor> descriptors = GetOptionSetDescriptors(optionSet.GetType());
            object defaultOwner = CreateDefaultOwner(optionSet.GetType());
            Dictionary<string, JToken> defaultValues = _engine.CaptureValueTokens(defaultOwner, descriptors);
            _engine.CaptureValues(batch, optionSet, descriptors, defaultValues, layers);
        }

        return batch;
    }

    /// <summary>
    /// Returns option descriptor sets for startup key validation without exposing option policy outside the option system.
    /// </summary>
    internal IEnumerable<(string OwnerLabel, IReadOnlyList<PersistedSettingDescriptor> Descriptors)> GetGeneratedKeyDescriptors()
    {
        foreach (Assembly assembly in GetKnownOptionSettingsAssemblies())
        {
            foreach (Type optionSetType in assembly.GetTypes().Where(type => typeof(OperationOptions).IsAssignableFrom(type) && !type.IsAbstract))
            {
                yield return (optionSetType.FullName ?? optionSetType.Name, GetOptionSetDescriptors(optionSetType));
            }
        }
    }

    /// <summary>
    /// Returns descriptors for one option-set owner using the option system's generated owner prefix.
    /// </summary>
    private IReadOnlyList<PersistedSettingDescriptor> GetOptionSetDescriptors(Type optionSetType)
    {
        if (!_descriptorCache.TryGetValue(optionSetType, out IReadOnlyList<PersistedSettingDescriptor>? descriptors))
        {
            descriptors = PersistedSettingDescriptor.CreateForOwner(optionSetType, GetOptionSetOwnerPrefix(optionSetType));
            _descriptorCache[optionSetType] = descriptors;
        }

        return descriptors;
    }

    /// <summary>
    /// Creates a default option-set owner so sparse captures can remove values that match owner defaults.
    /// </summary>
    private static object CreateDefaultOwner(Type ownerType)
    {
        return Activator.CreateInstance(ownerType)
            ?? throw new InvalidOperationException($"Settings owner '{ownerType.FullName}' must have a public parameterless constructor.");
    }

    /// <summary>
    /// Produces the stable generated-key owner prefix for an option-set type from extension ownership and the option-set
    /// owner segment.
    /// </summary>
    private string GetOptionSetOwnerPrefix(Type optionSetType)
    {
        // The catalog knows the owning extension only when it recorded one during module registration.
        string? extensionId = _catalog.GetOwningModuleId(optionSetType.Assembly);
        string ownerSegment = PersistedSettingDescriptor.ResolveOwnerSegment(optionSetType);
        return string.IsNullOrWhiteSpace(extensionId)
            ? ownerSegment
            : extensionId + "." + ownerSegment;
    }

    /// <summary>
    /// Returns assemblies that can contain option-set owners referenced by registered operations.
    /// </summary>
    private IEnumerable<Assembly> GetKnownOptionSettingsAssemblies()
    {
        HashSet<Assembly> assemblies = new();
        foreach (OperationDescriptor descriptor in _catalog.OperationDescriptors)
        {
            assemblies.Add(descriptor.OperationType.Assembly);
        }

        foreach (TargetDescriptor descriptor in _catalog.TargetDescriptors)
        {
            assemblies.Add(descriptor.TargetType.Assembly);
        }

        // Command-owned option sets participate in startup key validation even though runtime has no command dependency.
        assemblies.Add(typeof(LocalAutomation.Commands.AdditionalArgumentsOptions).Assembly);
        assemblies.Add(typeof(ApplicationSettings).Assembly);
        return assemblies;
    }
}
