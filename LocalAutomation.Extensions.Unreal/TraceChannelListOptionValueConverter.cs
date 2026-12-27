using System;
using System.Collections.Generic;
using System.Linq;
using LocalAutomation.Extensions.Abstractions;
using SB.UnrealUtilities;

namespace LocalAutomation.Extensions.Unreal;

/// <summary>
/// Persists trace-channel selections as stable channel keys instead of live binding-list objects.
/// </summary>
public sealed class TraceChannelListOptionValueConverter : ISettingValueConverter
{
    /// <summary>
    /// Gets the stable converter identifier.
    /// </summary>
    public string Id => "unreal.option-values.trace-channel-list";

    /// <summary>
    /// Returns whether the provided value type is a trace-channel selection list.
    /// </summary>
    public bool CanConvert(Type valueType)
    {
        return ListOptionValues.IsListOf<TraceChannel>(valueType);
    }

    /// <summary>
    /// Converts trace channels into their stable keys.
    /// </summary>
    public object? Serialize(Type valueType, object? value)
    {
        return value is IEnumerable<TraceChannel> channels
            ? channels.Select(channel => channel.Key).ToList()
            : new List<string>();
    }

    /// <summary>
    /// Rehydrates a trace-channel selection list from persisted channel keys.
    /// </summary>
    public object? Deserialize(Type valueType, object? persistedValue)
    {
        // Keys without a known channel are dropped from the restored selection.
        return ListOptionValues.ReadTokens(persistedValue)
            .Select(key => TraceChannels.Channels.FirstOrDefault(channel => string.Equals(channel.Key, key, StringComparison.OrdinalIgnoreCase)))
            .OfType<TraceChannel>()
            .ToArray();
    }
}
