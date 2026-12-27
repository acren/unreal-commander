using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace LocalAutomation.Extensions.Unreal;

/// <summary>
/// Owns the list shapes and the persisted token format that the Unreal selection-list converters share.
/// </summary>
internal static class ListOptionValues
{
    /// <summary>
    /// Returns whether a type is one of the list shapes that options use for a selection of the given item type.
    /// </summary>
    internal static bool IsListOf<T>(Type valueType)
    {
        return valueType == typeof(T[]) || valueType == typeof(List<T>) || valueType == typeof(IReadOnlyList<T>);
    }

    /// <summary>
    /// Reads the nonblank tokens of a persisted list. Settings files supply JSON arrays, while in-memory values are strings.
    /// </summary>
    internal static IEnumerable<string> ReadTokens(object? persistedValue)
    {
        IEnumerable<string?> tokens = persistedValue switch
        {
            JArray jsonArray => jsonArray.Values<string>(),
            IEnumerable<string> rawStrings => rawStrings,
            _ => Array.Empty<string?>()
        };
        return tokens.Where(static token => !string.IsNullOrWhiteSpace(token)).Select(static token => token!);
    }
}
