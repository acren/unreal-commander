using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using LocalAutomation.Runtime;

namespace LocalAutomation.Extensions.Unreal.Operations.OperationOptionTypes
{
    [PersistedSettings("pluginBuild")]
    public partial class PluginBuildOptions : OperationOptions
    {
        public override int SortIndex => 45;

        [ObservableProperty]
        [property: DisplayName("Build Win64")]
        [property: Description("Builds the plugin for the Win64 target platform.")]
        private bool buildWin64 = true;

        [ObservableProperty]
        [property: DisplayName("Build Linux")]
        [property: Description("Builds the plugin for the Linux target platform.")]
        private bool buildLinux = true;

        [ObservableProperty]
        [property: DisplayName("Strict Includes")]
        [property: Description("Enables Unreal's stricter include validation during plugin builds.")]
        private bool strictIncludes = true;

        [ObservableProperty]
        [property: DisplayName("No Shared PCH")]
        [property: Description("Packages the plugin without Unreal's shared precompiled header, so the UBA build cache can reuse compiled files. Usually faster for small plugins. Missing includes that the shared header hides cause build errors.")]
        private bool noSharedPch;
    }
}
