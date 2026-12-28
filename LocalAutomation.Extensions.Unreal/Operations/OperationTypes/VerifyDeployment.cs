using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LocalAutomation.Commands;
using LocalAutomation.Extensions.Abstractions;
using LocalAutomation.Extensions.Unreal.Deployment;
using LocalAutomation.Extensions.Unreal.Operations.BaseOperations;
using LocalAutomation.Extensions.Unreal.Operations.OperationOptionTypes;
using LocalAutomation.Extensions.Unreal.Unreal;
using Microsoft.Extensions.Logging;
using SB.UnrealUtilities;
using Package = LocalAutomation.Extensions.Unreal.Targets.Package;
using Plugin = LocalAutomation.Extensions.Unreal.Targets.Plugin;
using Project = LocalAutomation.Extensions.Unreal.Targets.Project;

namespace LocalAutomation.Extensions.Unreal.Operations.OperationTypes
{
    [Operation(SortOrder = 11)]
    public class VerifyDeployment : UnrealOperation<Plugin>
    {
        private sealed class VerificationState
        {
            public VerificationState(Plugin sourcePlugin, Engine engine, global::LocalAutomation.Runtime.Workspace preparedWorkspace, Project exampleProject, string tempPath, string packageOutputPath)
            {
                SourcePlugin = sourcePlugin ?? throw new ArgumentNullException(nameof(sourcePlugin));
                Engine = engine ?? throw new ArgumentNullException(nameof(engine));
                PreparedWorkspace = preparedWorkspace ?? throw new ArgumentNullException(nameof(preparedWorkspace));
                ExampleProject = exampleProject ?? throw new ArgumentNullException(nameof(exampleProject));
                TempPath = tempPath ?? throw new ArgumentNullException(nameof(tempPath));
                PackageOutputPath = packageOutputPath ?? throw new ArgumentNullException(nameof(packageOutputPath));
            }

            /// <summary>
            /// Gets the source plugin whose installed engine copy is being verified.
            /// </summary>
            public Plugin SourcePlugin { get; }

            /// <summary>
            /// Gets the Unreal Engine installation used for this verification branch.
            /// </summary>
            public Engine Engine { get; }

            /// <summary>
            /// Gets the persistent workspace that owns the prepared verification project root and its mutation locks.
            /// </summary>
            public global::LocalAutomation.Runtime.Workspace PreparedWorkspace { get; }

            /// <summary>
            /// Gets the prepared persistent workspace project used by editor, standalone, and package steps.
            /// </summary>
            public Project ExampleProject { get; }

            /// <summary>
            /// Gets the session-scoped temporary root for disposable source extraction and transient launch outputs.
            /// </summary>
            public string TempPath { get; }

            /// <summary>
            /// Gets the session-scoped root for staged package output and cooked package data.
            /// </summary>
            public string PackageOutputPath { get; }
        }

        // Each selected engine gets its own verification branch.
        protected override bool SupportsMultipleEngines => true;

        /// <summary>
        /// Validates that the selected engines are available and that deployment verification has a concrete
        /// example-project archive root before any authored tasks are allowed to run.
        /// </summary>
        protected override string? CheckRequirementsSatisfied(global::LocalAutomation.Runtime.ValidatedOperationParameters operationParameters)
        {
            string exampleProjectsPath = GetNormalizedExampleProjectsPath(operationParameters);
            if (string.IsNullOrWhiteSpace(exampleProjectsPath))
            {
                return "Example Projects Path is required.";
            }

            if (!Directory.Exists(exampleProjectsPath))
            {
                return $"Example Projects Path does not exist: {exampleProjectsPath}";
            }

            return base.CheckRequirementsSatisfied(operationParameters)
                ?? GetMissingEngineValidationMessage(operationParameters);
        }

        /// <summary>
        /// Describes the deployment-verification subtree beneath the framework-owned root task.
        /// </summary>
        protected override void DescribeExecutionPlan(global::LocalAutomation.Runtime.ValidatedOperationParameters operationParameters, global::LocalAutomation.Runtime.ExecutionTaskBuilder root)
        {
            AutomationOptions automationOptions = operationParameters.GetOptions<AutomationOptions>();

            // Each engine branch prepares its own persistent workspace and uses per-engine UAT locks, so branches can
            // start independently while direct UBT builds still serialize on the shared Unreal build lock when needed.
            root.Children(global::LocalAutomation.Runtime.ExecutionChildMode.Parallel, engines =>
            {
                foreach (Engine engine in GetBranchEngines(operationParameters))
                {
                    /* Each branch captures its own state because Verify Deployment authors every engine branch under one
                       operation root. Root-scoped operation data would let the last prepared branch overwrite sibling
                       branches while they run. */
                    VerificationState? preparedState = null;

                    // Fails when a dependent task starts before the Prepare task of this branch completes.
                    VerificationState GetState()
                    {
                        return preparedState
                            ?? throw new InvalidOperationException($"Verification state for UE {engine.Version.MajorMinorString} is not available. The Prepare task must complete before dependent verification tasks run.");
                    }

                    engines
                        .Task($"UE {engine.Version.MajorMinorString}", "Per-engine verification scope")
                        .ShowAsColumn()
                        .Children(steps => steps
                            .Task("Prepare")
                                .Describe("Permanently delete the deployed plugin copy if a store copy exists, resolve the installed plugin, and extract the matching example project archive")
                                .Run(context =>
                                {
                                    preparedState = PrepareVerificationState(context, engine);
                                    return Task.CompletedTask;
                                })
                            .Then("Build Editor Target")
                                .Describe("Build the prepared verification project editor target before launch and package-only UAT")
                                .WithExecutionLocks(_ => GetState().PreparedWorkspace.MutationLocks.Append(UnrealExecutionLocks.GlobalBuild))
                                .Run(context => BuildEditorTargetAsync(context, GetState()))
                            .Then("Test Editor")
                                .Describe("Run the editor verification pass")
                                .WithExecutionLocks(_ => GetState().PreparedWorkspace.MutationLocks)
                                .When(automationOptions.RunTests, "Run Tests is off.")
                                .Run(context => TestEditorAsync(context, GetState()))
                            .Then("Test Standalone")
                                .Describe("Run the standalone verification pass")
                                .WithExecutionLocks(_ => GetState().PreparedWorkspace.MutationLocks)
                                .When(automationOptions.RunTests, "Run Tests is off.")
                                .Run(context => TestStandaloneAsync(context, GetState()))
                            .Then("Build Package Target")
                                .Describe("Build the prepared verification project target before the package-only UAT pass")
                                .WithExecutionLocks(_ => GetState().PreparedWorkspace.MutationLocks.Append(UnrealExecutionLocks.GlobalBuild))
                                .Run(context => BuildPackageTargetAsync(context, GetState()))
                            .Then("Package Project")
                                .Describe("Cook, stage, pak, and package the prepared verification project without holding the Unreal build lock")
                                .WithExecutionLocks(_ => GetState().PreparedWorkspace.MutationLocks.Append(UnrealExecutionLocks.GetAutomationToolLock(engine)))
                                .Run(context => PackageProjectAsync(context, GetState()))
                            .Then("Test Package")
                                .Describe("Run the packaged project verification pass")
                                .When(automationOptions.RunTests, "Run Tests is off.")
                                .Run(context => TestPackageAsync(context, GetState())));
                }
            });
        }

        /// <summary>
        /// Deployment verification always needs engine-version selection, automation toggles, and example-project
        /// settings to know which builds to verify and how deeply to test them.
        /// </summary>
        protected override System.Collections.Generic.IEnumerable<System.Type> GetDeclaredOptionSetTypes(global::LocalAutomation.Runtime.IOperationTarget target)
        {
            return base.GetDeclaredOptionSetTypes(target)
                .Concat(new[]
                {
                    typeof(EngineVersionOptions),
                    typeof(AutomationOptions),
                    typeof(VerifyDeploymentOptions)
                });
        }

        /// <summary>
        /// Extracts the selected example archive into a session source copy and refreshes the persistent verification
        /// workspace project that every later project operation uses.
        /// </summary>
        private VerificationState PrepareVerificationState(global::LocalAutomation.Runtime.ExecutionTaskContext context, Engine engine)
        {
            global::LocalAutomation.Runtime.ValidatedOperationParameters operationParameters = context.ValidatedOperationParameters;
            Plugin plugin = GetRequiredTarget(operationParameters);
            EngineVersion engineVersion = engine.Version;
            context.Logger.LogInformation($"Verifying plugin {plugin.Name} for {engineVersion.MajorMinorString}");

            DeploymentVerification.RemoveDeployedCopyIfStoreCopyExists(engine, plugin.Name, context.Logger);
            SB.UnrealUtilities.Plugin installedPlugin = DeploymentVerification.ValidateInstalledPlugin(plugin.Model, engine);
            string pluginVersionName = plugin.Model.PluginDescriptor.VersionName;
            context.Logger.LogInformation($"Source plugin version: {pluginVersionName}");
            string installedPluginVersionName = (installedPlugin.PluginDescriptor ?? throw new Exception("Installed plugin descriptor is not loaded")).VersionName;
            context.Logger.LogInformation($"Installed plugin version: {installedPluginVersionName}");

            string exampleProjects = GetNormalizedExampleProjectsPath(operationParameters);
            string exampleProjectZip = DeploymentVerification.FindExampleProjectZip(plugin.Model, exampleProjects, engine);

            context.Logger.LogInformation($"Identified {exampleProjectZip} as best example project");

            // Parallel engine branches must never share disposable session paths because archive extraction and package
            // cleanup delete and recreate branch-owned files while sibling branches are running.
            string temp = GetEngineBranchTempPath(context, engineVersion);
            string exampleProjectSourcePath = Path.Combine(temp, "ExampleProjectSource");

            // Archive inspection supplies a standalone model; only the prepared operation target needs a watcher.
            SB.UnrealUtilities.Project sourceProject = DeploymentVerification.ExtractExampleProject(
                exampleProjectZip, exampleProjectSourcePath, context.Logger, context.CancellationToken);

            global::LocalAutomation.Runtime.Workspace preparedWorkspace = global::LocalAutomation.Runtime.Workspaces.Persistent(UnrealWorkspaceKeys.ProjectWorkspace(
                engine,
                sourceProject,
                compileSettings: (BuildConfiguration.Development, UbtCompiler.Default, UbtCppStandard.Default)));

            preparedWorkspace.EnsureReady(context.Logger);
            Project exampleProject = new(DeploymentVerification.PrepareProject(
                sourceProject, preparedWorkspace.RootPath, context.Logger, context.CancellationToken));

            return new VerificationState(plugin, engine, preparedWorkspace, exampleProject, temp, Path.Combine(temp, "Package"));
        }

        /// <summary>
        /// Returns the session-scoped temp root owned by one engine branch in a parallel verification run.
        /// </summary>
        private string GetEngineBranchTempPath(global::LocalAutomation.Runtime.ExecutionTaskContext context, EngineVersion engineVersion)
        {
            // Major/minor engine labels are stable, filesystem-safe branch identifiers for one Verify Deployment session.
            return Path.Combine(GetOperationTempPath(context), $"UE_{engineVersion.MajorMinorString}");
        }

        /// <summary>
        /// Launches the prepared verification project in the editor and runs the configured automation checks.
        /// </summary>
        private Task TestEditorAsync(global::LocalAutomation.Runtime.ExecutionTaskContext context, VerificationState state)
        {
            context.Logger.LogInformation("Launching and testing example project editor");
            return RunExampleProjectOperationAsync(state, context, new LaunchProjectEditor(), "Failed to launch example project",
                automationOptions: context.ValidatedOperationParameters.GetOptions<AutomationOptions>());
        }

        /// <summary>
        /// Launches the prepared verification project as a standalone game and runs the configured automation checks.
        /// </summary>
        private Task TestStandaloneAsync(global::LocalAutomation.Runtime.ExecutionTaskContext context, VerificationState state)
        {
            context.Logger.LogInformation("Launching and testing standalone");
            return RunExampleProjectOperationAsync(state, context, new LaunchStandalone(), "Failed to launch standalone",
                automationOptions: context.ValidatedOperationParameters.GetOptions<AutomationOptions>());
        }

        /// <summary>
        /// Builds the editor target directly so launch validation and package-only UAT have an editor receipt available.
        /// </summary>
        private Task BuildEditorTargetAsync(global::LocalAutomation.Runtime.ExecutionTaskContext context, VerificationState state)
        {
            // BuildEditorTarget uses Build.bat, so this step refreshes editor binaries without entering UAT.
            return RunExampleProjectOperationAsync(state, context, new BuildEditorTarget(), "Failed to build example project editor target",
                outputPath: Path.Combine(state.TempPath, "BuildEditorTarget"));
        }

        /// <summary>
        /// Builds the game target directly so package-only BuildCookRun can hold only the AutomationTool lock.
        /// </summary>
        private Task BuildPackageTargetAsync(global::LocalAutomation.Runtime.ExecutionTaskContext context, VerificationState state)
        {
            // BuildProjectTarget uses Build.bat, so this step acquires the shared Unreal build lock without entering UAT.
            return RunExampleProjectOperationAsync(state, context, new BuildProjectTarget(), "Failed to build example project package target",
                outputPath: Path.Combine(state.TempPath, "BuildPackageTarget"), additionalArguments: "-nocompileeditor");
        }

        /// <summary>
        /// Runs a package-only BuildCookRun pass for the prepared verification project with session-scoped package outputs.
        /// </summary>
        private Task PackageProjectAsync(global::LocalAutomation.Runtime.ExecutionTaskContext context, VerificationState state)
        {
            // Package and cook outputs are owned by this execution session; clearing them before UAT starts makes package
            // discovery represent the current verification run only.
            ProjectPackaging.PreparePackageOutputs(state.ExampleProject.Model, state.PackageOutputPath,
                context.Logger, context.CancellationToken);

            // UAT appends the platform beneath -stagingdirectory, while -CookOutputDir names the final platform folder.
            string stagingRootPath = ProjectPackaging.GetStagingRootPath(state.PackageOutputPath);
            string cookOutputPath = ProjectPackaging.GetCookOutputPath(state.PackageOutputPath, state.Engine);

            // The target build runs before this task, so BuildCookRun can skip compilation and keep UAT serialization
            // independent from the shared Unreal build lock.
            BuildCookRunProjectRequest request = ProjectPackaging.CreatePackageOnlyRequest(
                BuildConfiguration.Development, stagingRootPath, cookOutputPath);
            return RunExampleProjectOperationAsync(state, context, new ConfiguredBuildCookRunProjectOperation("Package Example Project", request), "Failed to package example project",
                outputPath: state.PackageOutputPath, additionalArguments: "-nocompileeditor");
        }

        /// <summary>
        /// Launches the packaged build produced in the current session-scoped staging root.
        /// </summary>
        private async Task TestPackageAsync(global::LocalAutomation.Runtime.ExecutionTaskContext context, VerificationState state)
        {
            AutomationOptions automationOptions = context.ValidatedOperationParameters.GetOptions<AutomationOptions>();

            // The package target points at the session staging output instead of the persistent project Saved directory so
            // launch validation cannot accidentally discover a package from a previous workspace use.
            using Package package = new(ProjectPackaging.GetRequiredPackagePath(
                state.PackageOutputPath, state.Engine, "Package output is not available for launch"));
            global::LocalAutomation.Runtime.OperationParameters packageParameters = CreateParameters();
            packageParameters.Target = package;
            packageParameters.OutputPathOverride = Path.Combine(state.TempPath, "PackageLaunch");
            packageParameters.GetOptions<EngineVersionOptions>().EnabledEngines = new[] { state.Engine };
            packageParameters.SetOptions(automationOptions);
            await RunChildOperationAsync<LaunchPackage>(packageParameters, context, required: true, failureMessage: "Launch and test package failed", hideChildOperationRootInGraph: true);

            context.Logger.LogInformation($"Finished verifying plugin {state.SourcePlugin.Name} for {state.Engine.Version.MajorMinorString}");
        }

        /// <summary>
        /// Runs one required child operation against the prepared verification project.
        /// </summary>
        private Task RunExampleProjectOperationAsync(
            VerificationState state,
            global::LocalAutomation.Runtime.ExecutionTaskContext context,
            global::LocalAutomation.Runtime.Operation operation,
            string failureMessage,
            string? outputPath = null,
            AutomationOptions? automationOptions = null,
            string? additionalArguments = null)
        {
            global::LocalAutomation.Runtime.OperationParameters parameters = CreateParameters();
            parameters.Target = state.ExampleProject;
            parameters.OutputPathOverride = outputPath;
            parameters.GetOptions<EngineVersionOptions>().EnabledEngines = new[] { state.Engine };
            // Every step must use the configuration that the persistent workspace key names.
            parameters.GetOptions<BuildConfigurationOptions>().Configuration = BuildConfiguration.Development;
            if (automationOptions != null)
            {
                parameters.SetOptions(automationOptions);
            }

            if (additionalArguments != null)
            {
                parameters.GetOptions<AdditionalArgumentsOptions>().Arguments = additionalArguments;
            }

            return RunChildOperationAsync(operation, parameters, context, required: true, failureMessage: failureMessage, hideChildOperationRootInGraph: true);
        }

        /// <summary>
        /// Returns the trimmed example-project archive root so requirement checks and task execution interpret the same
        /// user-provided path.
        /// </summary>
        private static string GetNormalizedExampleProjectsPath(global::LocalAutomation.Runtime.ValidatedOperationParameters operationParameters)
        {
            return operationParameters.GetOptions<VerifyDeploymentOptions>().ExampleProjectsPath.Trim();
        }

    }
}
