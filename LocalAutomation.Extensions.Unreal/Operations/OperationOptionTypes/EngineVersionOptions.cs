using System;
using System.Collections.Generic;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using LocalAutomation.Extensions.Unreal.Operations.OptionChoiceSources;
using LocalAutomation.Runtime;
using SB.UnrealUtilities;


namespace LocalAutomation.Extensions.Unreal.Operations.OperationOptionTypes
{
    [PersistedSettings("engineVersion")]
    public partial class EngineVersionOptions : OperationOptions
    {
        public override int SortIndex => 10;

        /// <summary>
        /// Gets the explicitly selected engines. Most operations use zero or one explicit selection and then fall back
        /// to the target's engine when the list is empty. The selection holds engines because several installations can
        /// report the same version.
        /// </summary>
        [ObservableProperty]
        [property: DisplayName("Enabled Engines")]
        [property: Description("Selects which installed engines an operation should target; leaving the list empty falls back to the target's resolved engine.")]
        [property: ChoiceCollectionSource(typeof(InstalledEngineChoiceSource))]
        private IReadOnlyList<Engine> enabledEngines = Array.Empty<Engine>();
    }
}
