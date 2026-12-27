using System;
using System.Collections.Generic;
using LocalAutomation.Runtime;
using Newtonsoft.Json.Linq;

namespace LocalAutomation.Application;

/// <summary>
/// Applies and captures context-free application settings through the shared persistence primitives.
/// </summary>
internal sealed class ApplicationSettingsPersistence
{
    // Descriptors are created once from the declared or implicit application owner segment because their metadata is stable at runtime.
    private readonly IReadOnlyList<PersistedSettingDescriptor> _descriptors = PersistedSettingDescriptor.CreateForOwner(
        typeof(ApplicationSettings),
        PersistedSettingDescriptor.ResolveOwnerSegment(typeof(ApplicationSettings)));
    // The engine reads supplied layers and captures sparse writes for supplied descriptors.
    private readonly LayeredSettingsPersistenceEngine _engine;
    // Layer definitions are materialized by application policy before the generic engine reads or writes settings files.
    private readonly SettingsLayerDefinitionProvider _layerDefinitions;
    // Host-created defaults are captured before persisted values are applied so user-authored defaults remain meaningful.
    private readonly Dictionary<string, JToken> _ownerDefaultValues = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates the application-settings interaction boundary for the shared persistence engine.
    /// </summary>
    internal ApplicationSettingsPersistence(LayeredSettingsPersistenceEngine engine, SettingsLayerDefinitionProvider layerDefinitions)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _layerDefinitions = layerDefinitions ?? throw new ArgumentNullException(nameof(layerDefinitions));
    }

    /// <summary>
    /// Applies context-free persisted values to a live application settings owner.
    /// </summary>
    public void Apply(ApplicationSettings settingsOwner)
    {
        ArgumentNullException.ThrowIfNull(settingsOwner);

        _engine.AddMissingValueTokens(settingsOwner, _descriptors, _ownerDefaultValues);
        IReadOnlyDictionary<string, JToken> resolvedValues = _engine.ResolveEffectiveValues(_layerDefinitions.CreateApplicationLayers());
        _engine.ApplyValues(settingsOwner, _descriptors, resolvedValues);
    }

    /// <summary>
    /// Captures application settings into a detached sparse write batch using the host-default baseline.
    /// </summary>
    public PersistedSettingsWriteBatch Capture(ApplicationSettings settingsOwner)
    {
        ArgumentNullException.ThrowIfNull(settingsOwner);

        PersistedSettingsWriteBatch batch = new();
        _engine.CaptureValues(batch, settingsOwner, _descriptors, _ownerDefaultValues, _layerDefinitions.CreateApplicationLayers());
        return batch;
    }

    /// <summary>
    /// Returns application descriptor sets for startup key validation without exposing application policy to the host.
    /// </summary>
    internal IEnumerable<(string OwnerLabel, IReadOnlyList<PersistedSettingDescriptor> Descriptors)> GetGeneratedKeyDescriptors()
    {
        Type settingsType = typeof(ApplicationSettings);
        yield return (settingsType.FullName ?? settingsType.Name, _descriptors);
    }
}
