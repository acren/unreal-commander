using System.Collections;
using LocalAutomation.Runtime;
using SB.UnrealUtilities;

namespace LocalAutomation.Extensions.Unreal.Operations.OptionChoiceSources;

/// <summary>
/// Supplies the installed launcher engines used by Unreal option editors.
/// </summary>
public sealed class InstalledEngineChoiceSource : IChoiceCollectionSource
{
    /// <summary>
    /// Returns the installed launcher engines that can be selected for an operation, oldest version first.
    /// </summary>
    public IEnumerable GetChoices(object? component, string propertyName)
    {
        return EngineFinder.GetLauncherEngineInstalls();
    }
}
