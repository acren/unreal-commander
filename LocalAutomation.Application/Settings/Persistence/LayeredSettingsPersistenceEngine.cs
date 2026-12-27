using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LocalAutomation.Core;
using LocalAutomation.Extensions.Abstractions;
using LocalAutomation.Persistence;
using LocalAutomation.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LocalAutomation.Application;

/// <summary>
/// Executes generic persisted settings mechanics over caller-supplied ordered layer definitions and descriptors.
/// </summary>
internal sealed class LayeredSettingsPersistenceEngine
{
    // Value converters are supplied by the application systems so token conversion stays independent of descriptor discovery policy.
    private readonly IReadOnlyList<ISettingValueConverter> _valueConverters;

    /// <summary>
    /// Represents one materialized persisted settings layer in low-to-high precedence order.
    /// </summary>
    /// <param name="Definition">The definition that produced this loaded layer.</param>
    /// <param name="Values">The loaded values for this layer.</param>
    private readonly record struct LoadedLayer(LayerDefinition Definition, PersistedSettingValueCollection Values);

    /// <summary>
    /// Defines one concrete persisted settings file layer in an ordered operation stack.
    /// </summary>
    public readonly record struct LayerDefinition
    {
        /// <summary>
        /// Creates one layer definition in the persisted layer precedence list.
        /// </summary>
        public LayerDefinition(PersistenceScope scope, string name, string filePath)
        {
            Scope = scope;
            Name = string.IsNullOrWhiteSpace(name) ? throw new ArgumentException("Layer name must be provided.", nameof(name)) : name;
            FilePath = string.IsNullOrWhiteSpace(filePath) ? throw new ArgumentException("Layer file path must be provided.", nameof(filePath)) : filePath;
        }

        /// <summary>
        /// Gets the persistence scope represented by this definition.
        /// </summary>
        public PersistenceScope Scope { get; }

        /// <summary>
        /// Gets the stable diagnostic name used for telemetry tags after the layer is loaded.
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// Gets the concrete persisted settings file path for this materialized layer.
        /// </summary>
        public string FilePath { get; }
    }

    /// <summary>
    /// Creates the persistence engine from generic value conversion dependencies.
    /// </summary>
    public LayeredSettingsPersistenceEngine(IReadOnlyList<ISettingValueConverter> valueConverters)
    {
        _valueConverters = valueConverters?.ToList() ?? throw new ArgumentNullException(nameof(valueConverters));
    }

    /// <summary>
    /// Resolves the effective persisted values available across the caller-supplied ordered layer stack.
    /// </summary>
    public IReadOnlyDictionary<string, JToken> ResolveEffectiveValues(IReadOnlyList<LayerDefinition> layerDefinitions)
    {
        ArgumentNullException.ThrowIfNull(layerDefinitions);

        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("ResolveEffectiveValues");
        Dictionary<string, JToken> values = new(StringComparer.Ordinal);
        foreach (LoadedLayer layer in LoadLayers(layerDefinitions))
        {
            // Values from later stack entries override values from earlier entries.
            foreach ((string key, JToken value) in layer.Values.Values)
            {
                values[key] = value.DeepClone();
            }

            activity.SetTag(layer.Definition.Name + "_value.count", layer.Values.Values.Count);
        }

        activity.SetTag("resolved_value.count", values.Count);
        return values;
    }

    /// <summary>
    /// Applies already-resolved persisted values to one reflected settings owner through caller-supplied descriptors.
    /// </summary>
    public void ApplyValues(object owner, IReadOnlyList<PersistedSettingDescriptor> descriptors, IReadOnlyDictionary<string, JToken> resolvedValues)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(descriptors);
        ArgumentNullException.ThrowIfNull(resolvedValues);

        foreach (PersistedSettingDescriptor descriptor in descriptors)
        {
            // Properties without a stored or restorable value keep their current value.
            if (!resolvedValues.TryGetValue(descriptor.Key, out JToken? token)
                || !TryDeserializeValue(descriptor.ValueType, token, out object? restoredValue))
            {
                continue;
            }

            // Read-only properties can only receive items through their existing collection instance.
            if (descriptor.Property.CanWrite)
            {
                descriptor.Property.SetValue(owner, restoredValue);
            }
            else
            {
                ApplyToExistingCollection(descriptor.Property.GetValue(owner), restoredValue);
            }
        }
    }

    /// <summary>
    /// Captures one owner as sparse writes and removals using caller-supplied descriptors and default tokens.
    /// </summary>
    public void CaptureValues(
        PersistedSettingsWriteBatch batch,
        object owner,
        IReadOnlyList<PersistedSettingDescriptor> descriptors,
        IReadOnlyDictionary<string, JToken> defaultValues,
        IReadOnlyList<LayerDefinition> layerDefinitions)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(descriptors);
        ArgumentNullException.ThrowIfNull(defaultValues);
        ArgumentNullException.ThrowIfNull(layerDefinitions);

        List<LoadedLayer> layers = LoadLayers(layerDefinitions);
        foreach (PersistedSettingDescriptor descriptor in descriptors)
        {
            if (!TryReadValueToken(owner, descriptor, out JToken? token))
            {
                continue;
            }

            // The first stack entry with the owner's configured write scope receives the edit.
            int writeLayerIndex = layers.FindIndex(layer => layer.Definition.Scope == descriptor.WriteScope);
            if (writeLayerIndex < 0)
            {
                throw new InvalidOperationException($"Persisted setting '{descriptor.Key}' cannot be written because scope '{descriptor.WriteScope}' is not available in the current layer stack.");
            }

            // A value equal to the inherited value is removed so the write layer stays sparse.
            string filePath = layers[writeLayerIndex].Definition.FilePath;
            if (TryResolveInheritedToken(descriptor, defaultValues, layers, writeLayerIndex, out JToken? inheritedToken)
                && JToken.DeepEquals(token, inheritedToken))
            {
                batch.RemoveValue(filePath, descriptor.Key);
            }
            else
            {
                batch.WriteValue(filePath, descriptor.Key, token!);
            }
        }
    }

    /// <summary>
    /// Captures persisted tokens for one reflected owner through caller-supplied descriptors.
    /// </summary>
    public Dictionary<string, JToken> CaptureValueTokens(object owner, IReadOnlyList<PersistedSettingDescriptor> descriptors)
    {
        Dictionary<string, JToken> values = new(StringComparer.Ordinal);
        AddMissingValueTokens(owner, descriptors, values);
        return values;
    }

    /// <summary>
    /// Adds missing persisted tokens to an existing map without replacing keys the caller already captured.
    /// </summary>
    public void AddMissingValueTokens(object owner, IReadOnlyList<PersistedSettingDescriptor> descriptors, IDictionary<string, JToken> values)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(descriptors);
        ArgumentNullException.ThrowIfNull(values);

        foreach (PersistedSettingDescriptor descriptor in descriptors)
        {
            if (!values.ContainsKey(descriptor.Key) && TryReadValueToken(owner, descriptor, out JToken? token))
            {
                values[descriptor.Key] = token!.DeepClone();
            }
        }
    }

    /// <summary>
    /// Loads caller-materialized persisted layer definitions into stack entries from lowest to highest priority.
    /// </summary>
    private static List<LoadedLayer> LoadLayers(IReadOnlyList<LayerDefinition> layerDefinitions)
    {
        return layerDefinitions
            .Select(definition => new LoadedLayer(definition, LoadCollection(definition.FilePath, definition.Name)))
            .ToList();
    }

    /// <summary>
    /// Applies a detached batch of persisted setting writes to disk by loading the current files and patching only the
    /// provided keys.
    /// </summary>
    public void SaveCapturedSettings(PersistedSettingsWriteBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);

        IEnumerable<string> affectedFilePaths = batch.FileRemovals.Keys
            .Concat(batch.FileWrites.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (string filePath in affectedFilePaths)
        {
            PersistedSettingValueCollection existingValues = LoadCollection(filePath);
            if (batch.FileRemovals.TryGetValue(filePath, out HashSet<string>? fileRemovals))
            {
                foreach (string key in fileRemovals)
                {
                    existingValues.Values.Remove(key);
                }
            }

            if (batch.FileWrites.TryGetValue(filePath, out PersistedSettingValueCollection? fileWrites))
            {
                foreach ((string key, JToken value) in fileWrites.Values)
                {
                    existingValues.Values[key] = value.DeepClone();
                }
            }

            SaveCollection(filePath, existingValues);
        }
    }

    /// <summary>
    /// Resolves the value a layer inherits from lower stack entries before its own write is applied.
    /// </summary>
    private static bool TryResolveInheritedToken(
        PersistedSettingDescriptor descriptor,
        IReadOnlyDictionary<string, JToken> defaultValues,
        IReadOnlyList<LoadedLayer> layers,
        int writeLayerIndex,
        out JToken? inheritedToken)
    {
        for (int layerIndex = writeLayerIndex - 1; layerIndex >= 0; layerIndex--)
        {
            if (layers[layerIndex].Values.Values.TryGetValue(descriptor.Key, out inheritedToken))
            {
                return true;
            }
        }

        return defaultValues.TryGetValue(descriptor.Key, out inheritedToken);
    }

    /// <summary>
    /// Loads one persisted value collection from disk while recording a tracing span for the storage layer involved.
    /// </summary>
    private static PersistedSettingValueCollection LoadCollection(string filePath, string layerName = "")
    {
        using PerformanceActivityScope activity = PerformanceTelemetry.StartActivity("LoadSettingsFile");
        FileInfo file = new(filePath);
        activity.SetTag("layer.name", layerName)
            .SetTag("file.exists", file.Exists);

        // FileInfo reads existence and length in one snapshot, so the length read does no further file access that can fail.
        if (file.Exists)
        {
            activity.SetTag("file.length", file.Length);
        }

        PersistedSettingValueCollection state = CreateStore(filePath).Load();
        activity.SetTag("value.count", state.Values.Count);
        return state;
    }

    /// <summary>
    /// Creates the JSON store that reads and writes one persisted settings file.
    /// </summary>
    private static JsonFileStateStore<PersistedSettingValueCollection> CreateStore(string filePath)
    {
        return new JsonFileStateStore<PersistedSettingValueCollection>(
            filePath: filePath,
            createSerializer: static () => new JsonSerializer());
    }

    /// <summary>
    /// Saves one persisted value collection to disk.
    /// </summary>
    private static void SaveCollection(string filePath, PersistedSettingValueCollection state)
    {
        if (state.Values.Count == 0)
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
                ApplicationLogger.Logger.LogInformation("Deleted empty settings file '{SettingsFilePath}'.", filePath);
            }

            return;
        }

        CreateStore(filePath).Save(state);
        // Log after the write completes so settings diagnostics describe files that were actually saved successfully.
        ApplicationLogger.Logger.LogInformation("Saved settings file '{SettingsFilePath}' with {SettingCount} value(s).", filePath, state.Values.Count);
    }

    /// <summary>
    /// Reads and serializes one reflected property value.
    /// </summary>
    private bool TryReadValueToken(object owner, PersistedSettingDescriptor descriptor, out JToken? token)
    {
        object? value = descriptor.Property.GetValue(owner);
        return TrySerializeValue(descriptor.ValueType, value, out token);
    }

    /// <summary>
    /// Converts one runtime value into a persisted token using registered converters when available.
    /// </summary>
    private bool TrySerializeValue(Type valueType, object? value, out JToken? token)
    {
        ISettingValueConverter? converter = _valueConverters.FirstOrDefault(item => item.CanConvert(valueType));
        object? serializableValue = converter != null ? converter.Serialize(valueType, value) : SerializeSimpleValue(valueType, value);
        if (serializableValue == null && value != null)
        {
            token = null;
            return false;
        }

        token = JToken.FromObject(serializableValue ?? JValue.CreateNull());
        return true;
    }

    /// <summary>
    /// Restores one runtime value from a persisted token using registered converters when available.
    /// </summary>
    private bool TryDeserializeValue(Type valueType, JToken token, out object? value)
    {
        ISettingValueConverter? converter = _valueConverters.FirstOrDefault(item => item.CanConvert(valueType));
        if (converter != null)
        {
            value = converter.Deserialize(valueType, token);
            return true;
        }

        return TryDeserializeSimpleValue(valueType, token, out value);
    }

    /// <summary>
    /// Serializes primitive and collection values without requiring custom converters.
    /// </summary>
    private static object? SerializeSimpleValue(Type valueType, object? value)
    {
        if (value == null)
        {
            return null;
        }

        Type nonNullableType = Nullable.GetUnderlyingType(valueType) ?? valueType;
        if (nonNullableType.IsEnum)
        {
            return value.ToString();
        }

        if (nonNullableType == typeof(string) || nonNullableType.IsPrimitive || nonNullableType == typeof(decimal))
        {
            return value;
        }

        // Null marks a value with an unsupported type.
        return (value is IEnumerable enumerable and not string) ? enumerable.Cast<object?>().ToList() : null;
    }

    /// <summary>
    /// Restores primitive and collection values without requiring custom converters.
    /// </summary>
    private static bool TryDeserializeSimpleValue(Type valueType, JToken token, out object? value)
    {
        Type nonNullableType = Nullable.GetUnderlyingType(valueType) ?? valueType;
        if (token.Type == JTokenType.Null)
        {
            value = null;
            return true;
        }

        if (nonNullableType.IsEnum)
        {
            value = Enum.Parse(nonNullableType, token.Value<string>()!, ignoreCase: true);
            return true;
        }

        if (nonNullableType == typeof(string))
        {
            value = token.Value<string>() ?? string.Empty;
            return true;
        }

        if (nonNullableType == typeof(bool))
        {
            value = token.Value<bool>();
            return true;
        }

        if (nonNullableType.IsPrimitive || nonNullableType == typeof(decimal))
        {
            value = token.ToObject(nonNullableType, JsonSerializer.CreateDefault());
            return true;
        }

        if (typeof(IList).IsAssignableFrom(nonNullableType))
        {
            value = token.ToObject(nonNullableType, JsonSerializer.CreateDefault());
            return value != null;
        }

        value = null;
        return false;
    }

    /// <summary>
    /// Applies restored items into an existing collection-backed property.
    /// </summary>
    private static void ApplyToExistingCollection(object? existingValue, object? restoredValue)
    {
        if (existingValue is not IList existingList || restoredValue is not IEnumerable restoredEnumerable)
        {
            return;
        }

        existingList.Clear();
        foreach (object? item in restoredEnumerable)
        {
            existingList.Add(item);
        }
    }

}
