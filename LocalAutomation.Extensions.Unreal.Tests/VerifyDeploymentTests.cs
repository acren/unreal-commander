using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using LocalAutomation.Core;
using LocalAutomation.Extensions.Unreal.Operations.OperationOptionTypes;
using LocalAutomation.Extensions.Unreal.Operations.OperationTypes;
using LocalAutomation.Runtime;
using SB.UnrealUtilities;
using TestUtilities;
using Xunit;
using OutputPaths = LocalAutomation.Runtime.OutputPaths;
using Plugin = LocalAutomation.Extensions.Unreal.Targets.Plugin;

namespace LocalAutomation.Extensions.Unreal.Tests;

/// <summary>
/// Covers how deployment verification treats the plugin copies installed in an engine.
/// </summary>
public sealed class VerifyDeploymentTests
{
    /*
     * Invariant: Verification leaves the store-installed copy as the only copy of the plugin in the engine.
     * Why: Unreal cannot build a project when an engine contains two copies of one plugin, and the store copy is the
     *      release that customers receive.
     * Origin: Bug; Verify Deployment failed with duplicate Tether build rules after a deploy and a Fab install.
     */
    [Fact]
    public async Task StoreInstalledCopyReplacesDeployedCopy()
    {
        string root = Directory.CreateTempSubdirectory("VerifyDeployment").FullName;
        string originalTempRoot = OutputPaths.TempRoot();
        OutputPaths.SetTempRoot(Path.Combine(root, "Temp"));
        try
        {
            // The engine has only the files that identify it. Its build script fails, which stops the operation at the first build.
            string engineRoot = Path.Combine(root, "Engine");
            WriteFile(Path.Combine(engineRoot, "Engine", "Binaries", "Win64", "UnrealEditor.exe"), string.Empty);
            WriteFile(Path.Combine(engineRoot, "Engine", "Build", "Build.version"), """{ "MajorVersion": 5, "MinorVersion": 7 }""");
            WriteFile(Path.Combine(engineRoot, "Engine", "Build", "BatchFiles", "Build.bat"), "@exit /b 1");

            // Deploy Plugin names its folder after the plugin, while a store install adds a suffix to that name.
            const string descriptor = """{ "VersionName": "1.0.0" }""";
            string marketplacePath = Path.Combine(engineRoot, "Engine", "Plugins", "Marketplace");
            WriteFile(Path.Combine(marketplacePath, "Sample", "Sample.uplugin"), descriptor);
            WriteFile(Path.Combine(marketplacePath, "SampleStore", "Sample.uplugin"), descriptor);

            // Verification selects the example project by the plugin and engine versions in the archive name.
            string archivesPath = Path.Combine(root, "Archives");
            Directory.CreateDirectory(archivesPath);
            using (ZipArchive archive = ZipFile.Open(Path.Combine(archivesPath, "Sample_1.0.0_UE5.7_ExampleProject.zip"), ZipArchiveMode.Create))
            using (StreamWriter project = new(archive.CreateEntry("SampleProject.uproject").Open()))
            {
                project.Write("{}");
            }

            string sourcePluginPath = Path.Combine(root, "Source", "Sample");
            WriteFile(Path.Combine(sourcePluginPath, "Sample.uplugin"), descriptor);
            using Plugin sourcePlugin = new(sourcePluginPath);

            VerifyDeployment operation = new();
            OperationParameters parameters = operation.CreateParameters();
            parameters.Target = sourcePlugin;
            parameters.GetOptions<EngineVersionOptions>().EnabledEngines = new[] { new Engine(engineRoot) };
            parameters.GetOptions<VerifyDeploymentOptions>().ExampleProjectsPath = archivesPath;

            ExecutionPlan plan = ExecutionPlanFactory.BuildPlan(operation, parameters)!;
            ExecutionSession session = new(new BufferedLogStream(), plan);
            await new ExecutionPlanScheduler(TestLoggingBootstrap.LoggerFactory.CreateLogger("VerifyDeployment"), session)
                .ExecuteAsync(default);

            Assert.Equal(new[] { "SampleStore" }, Directory.GetDirectories(marketplacePath).Select(Path.GetFileName));
        }
        finally
        {
            // The temp root is process-wide, so later tests must not inherit this deleted folder.
            OutputPaths.SetTempRoot(originalTempRoot);
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Writes a text file and creates its parent folders.
    /// </summary>
    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
