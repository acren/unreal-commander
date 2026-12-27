using System;
using System.IO;
using LocalAutomation.Extensions.Abstractions;
using LocalAutomation.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Xunit;

namespace LocalAutomation.Application.Tests;

public sealed class TargetSettingsPersistenceTests
{
    /// <summary>
    /// Confirms that directory-backed targets load target-local settings from the target directory itself.
    /// </summary>
    [Fact]
    public void TargetLocalSettingsAreLoadedFromTargetDirectory()
    {
        string testRoot = Path.Combine(Path.GetTempPath(), "LocalAutomation.Application.Tests", Guid.NewGuid().ToString("N"));
        string targetDirectory = Path.Combine(testRoot, "target");
        string appDataRoot = Path.Combine(testRoot, "app-data");
        string outputRoot = Path.Combine(testRoot, "output");
        string tempRoot = Path.Combine(testRoot, "temp");
        string targetSettingsFileName = "target-settings.json";
        string persistedValue = "from-target-local";
        string originalOutputRoot = OutputPaths.Root();
        string originalTempRoot = OutputPaths.TempRoot();

        try
        {
            // Write the target-local file inside the target directory because directory-backed targets use that path as identity.
            Directory.CreateDirectory(targetDirectory);
            File.WriteAllText(
                Path.Combine(targetDirectory, targetSettingsFileName),
                CreatePersistedSettingsJson("test.value", persistedValue));

            // Register the fake target through the same catalog path used by DI-backed application startup.
            ExtensionCatalog catalog = new();
            catalog.RegisterTarget(new TargetDescriptor(new TargetTypeId("test-target"), "Test Target", typeof(DirectoryBackedTestTarget)));
            using ServiceProvider services = new ServiceCollection()
                .AddLocalAutomationApplication(
                    catalog,
                    new LocalAutomationHostOptions(
                        appDataRoot,
                        targetSettingsFileName,
                        defaultOutputRootPath: outputRoot,
                        defaultTempRootPath: tempRoot))
                .BuildLocalAutomationServiceProvider();

            // Apply target settings through the public option persistence flow rather than inspecting layer internals.
            DirectoryBackedTestTarget target = new(targetDirectory);
            TargetLocalTestOptions optionSet = new();

            services.GetRequiredService<OperationSessionService>().ApplyOptionValues(new[] { optionSet }, target);

            // The persisted value should replace the option default when the target-local file is in the target directory.
            Assert.Equal(persistedValue, optionSet.Value);
        }
        finally
        {
            // Restore process-wide output paths because application settings apply host defaults during service resolution.
            OutputPaths.SetRoot(originalOutputRoot);
            OutputPaths.SetTempRoot(originalTempRoot);

            // Clean the isolated filesystem state even when the red assertion fails.
            if (Directory.Exists(testRoot))
            {
                Directory.Delete(testRoot, recursive: true);
            }
        }
    }

    /// <summary>
    /// Creates the minimal persisted settings file shape consumed by the application persistence engine.
    /// </summary>
    private static string CreatePersistedSettingsJson(string key, string value)
    {
        JObject values = new()
        {
            [key] = value
        };

        JObject state = new()
        {
            ["Version"] = 1,
            ["Values"] = values
        };

        return state.ToString();
    }

    /// <summary>
    /// Minimal directory-backed target whose stable target path is the target directory itself.
    /// </summary>
    private sealed class DirectoryBackedTestTarget : OperationTarget
    {
        /// <summary>
        /// Creates a fake target that follows the same directory-backed target-path contract as real target types.
        /// </summary>
        public DirectoryBackedTestTarget(string targetDirectory)
        {
            TargetPath = targetDirectory;
        }

        /// <summary>
        /// Gets a stable test display name for target-key construction and diagnostics.
        /// </summary>
        public override string Name => "Directory Backed Test Target";

        /// <summary>
        /// The fake target has no descriptor-backed state to reload.
        /// </summary>
        public override void LoadDescriptor()
        {
        }
    }

    /// <summary>
    /// Minimal option set with one target-local value under an explicit stable key.
    /// </summary>
    private sealed class TargetLocalTestOptions : OperationOptions
    {
        /// <summary>
        /// Gets or sets the value loaded from the target-local settings layer.
        /// </summary>
        [PersistedValue(PersistenceScope.TargetLocal, "test.value")]
        public string Value { get; set; } = "default";
    }
}
