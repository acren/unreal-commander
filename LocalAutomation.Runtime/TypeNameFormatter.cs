using System.Linq;

namespace LocalAutomation.Runtime;

/// <summary>
/// Formats runtime type names as user-facing labels.
/// </summary>
internal static class TypeNameFormatter
{
    /// <summary>
    /// Expands PascalCase identifiers into space-separated words.
    /// </summary>
    internal static string SplitWordsByUppercase(string value)
    {
        return string.Concat(value.Select((character, index) =>
            index > 0 && char.IsUpper(character) ? $" {character}" : character.ToString()));
    }
}
