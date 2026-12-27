using System;
using System.Collections.Generic;
using System.Linq;
using LocalAutomation.Extensions.Abstractions;
using SB.UnrealUtilities;

namespace LocalAutomation.Extensions.Unreal;

/// <summary>
/// Persists engine lists as stable installation directories instead of live runtime objects.
/// </summary>
public sealed class EngineListOptionValueConverter : ISettingValueConverter
{
    /// <summary>
    /// Gets the stable converter identifier.
    /// </summary>
    public string Id => "unreal.option-values.engine-list";

    /// <summary>
    /// Returns whether the provided value type is a list of engines.
    /// </summary>
    public bool CanConvert(Type valueType)
    {
        return ListOptionValues.IsListOf<Engine>(valueType);
    }

    /// <summary>
    /// Converts engines into installation-directory tokens.
    /// </summary>
    public object? Serialize(Type valueType, object? value)
    {
        // The directory identifies one engine, while several installations can report the same version.
        return value is IEnumerable<Engine> engines
            ? engines.Select(engine => engine.TargetPath).ToList()
            : new List<string>();
    }

    /// <summary>
    /// Rehydrates engines from persisted installation directories, including directories that no longer exist.
    /// </summary>
    public object? Deserialize(Type valueType, object? persistedValue)
    {
        /* Missing installations stay selected so that operation validation can report them. Dropping them could empty the
           selection, which means "use the target's engine". The array is the immutable selection shape that the runtime
           option model exposes. */
        return ListOptionValues.ReadTokens(persistedValue).Select(static path => new Engine(path)).ToArray();
    }
}
