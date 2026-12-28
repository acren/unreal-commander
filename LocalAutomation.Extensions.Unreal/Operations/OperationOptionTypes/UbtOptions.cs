using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using LocalAutomation.Runtime;
using SB.UnrealUtilities;

namespace LocalAutomation.Extensions.Unreal.Operations.OperationOptionTypes
{
    /// <summary>
    /// Provides command-line switches that control UnrealBuildTool compilation.
    /// </summary>
    [PersistedSettings("build")]
    public partial class UbtOptions : OperationOptions
    {
        public override int SortIndex => 25;

        /// <summary>
        /// Keeps the tool's acronym intact in the options heading.
        /// </summary>
        public override string Name => "UBT";

        [ObservableProperty]
        [property: DisplayName("No Hot Reload")]
        [property: Description("Disables UnrealBuildTool hot reload.")]
        private bool noHotReload = false;

        // Regeneration is opt-in because forcing UHT adds work even when generated headers are up to date.
        [ObservableProperty]
        [property: DisplayName("Force Header Generation")]
        [property: Description("Forces UnrealHeaderTool to regenerate headers, even when they appear up to date.")]
        private bool forceHeaderGeneration = false;

        // Off by default because the shared header makes most builds faster when compiled files are not in the cache.
        [ObservableProperty]
        [property: DisplayName("No Shared PCH")]
        [property: Description("Builds without Unreal's shared precompiled header, so the UBA build cache can reuse more compiled files. Usually faster for small plugins and slower for large projects. Missing includes that the shared header hides cause build errors.")]
        private bool noSharedPch = false;

        /// <summary>
        /// Returns one command-line flag for each enabled option.
        /// </summary>
        public Arguments CreateArguments()
        {
            Arguments arguments = new();
            if (NoHotReload)
            {
                arguments.SetFlag("NoHotReload");
            }

            if (ForceHeaderGeneration)
            {
                arguments.SetFlag("ForceHeaderGeneration");
            }

            if (NoSharedPch)
            {
                arguments.SetFlag("NoSharedPCH");
            }

            return arguments;
        }
    }
}
