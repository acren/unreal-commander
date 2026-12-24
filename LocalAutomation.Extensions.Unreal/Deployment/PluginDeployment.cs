using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using SB.FileMaterialization;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using SB.SystemUtilities.IO;
using SB.UnrealMaterialization;
using SB.UnrealUtilities;

namespace LocalAutomation.Extensions.Unreal.Deployment
{
    /// <summary>Prepares deployment source, isolated Unreal projects, installed plugins and distribution archives.</summary>
    public static class PluginDeployment
    {
        /// <summary>
        /// Gets the DDC graph that validation launches and cooks must select, or null when the engine default is safe.
        /// </summary>
        private static string? GetDeploymentDdcGraph(EngineVersion engineVersion)
        {
            /* An Unreal process restarts the shared Common Zen service when its Zen launch settings differ from those of the
               running service, which breaks concurrent package jobs. UE 5.8 and 5.9 share the same settings. Earlier engines
               differ, so they use the installed-engine graph that skips the local Zen backend. UE 5.9 has no such graph. */
            return engineVersion < new EngineVersion(5, 8) ? "InstalledNoZenLocalFallback" : null;
        }

        /// <summary>
        /// Creates deployment validation flags for one engine version, with secondary-process semantics only for
        /// editor-based launches. The "ddc" argument is present only when the engine must avoid its default DDC graph.
        /// </summary>
        public static Arguments CreateValidationLaunchArguments(EngineVersion engineVersion, bool editorProcess)
        {
            Arguments arguments = new();
            // Deploy validation launches are controlled automation runs, so Unreal messaging stays disabled.
            arguments.SetFlag("NoMessaging");
            // Validation can run while package jobs of other engines are staging data from the Common Zen service.
            if (GetDeploymentDdcGraph(engineVersion) is { } ddcGraph)
            {
                arguments.SetKeyValue("ddc", ddcGraph);
            }

            if (editorProcess)
            {
                // Editor, editor-as-game and commandlet validation all receive Unreal's secondary-process semantics.
                arguments.SetFlag("Multiprocess");
            }

            return arguments;
        }

        /// <summary>
        /// Creates the explicit package-only BuildCookRun request used by prepared deployment branches. Caller-supplied
        /// staging and cook roots keep package artifacts out of persistent project workspaces, while the cooker uses the
        /// same DDC graph as validation processes of that engine version.
        /// </summary>
        public static BuildCookRunProjectRequest CreatePreparedProjectPackageRequest(EngineVersion engineVersion,
            BuildConfiguration configuration, string stagingDirectory, string cookOutputDirectory, bool noDebugInfo = false)
        {
            // A null option leaves the cooker on the engine's default graph.
            string? cookerOptions = GetDeploymentDdcGraph(engineVersion) is { } ddcGraph ? $"-ddc={ddcGraph}" : null;
            return ProjectPackaging.CreatePackageOnlyRequest(configuration, stagingDirectory, cookOutputDirectory,
                noDebugInfo: noDebugInfo, additionalCookerOptions: cookerOptions);
        }

        /// <summary>Requires host enablement and stamps plugin integer version, source copyright and project version.</summary>
        public static void PrepareSharedSource(Plugin plugin, Project hostProject, ILogger logger, CancellationToken cancellationToken = default)
        {
            PluginDescriptor pluginDescriptor = plugin.PluginDescriptor;
            if (!hostProject.ProjectDescriptor.HasPluginEnabled(plugin.Name))
            {
                throw new Exception("Host project must have plugin enabled");
            }

            int version = pluginDescriptor.SemVersion.ToInt();
            logger.LogInformation($"Version '{pluginDescriptor.VersionName}' -> {version}");
            bool updated = plugin.UpdateVersionInteger();
            logger.LogInformation(updated ? "Updated .uplugin version from name" : ".uplugin already has correct version");

            string? copyrightNotice = hostProject.GetCopyrightNotice();
            if (copyrightNotice == null)
            {
                throw new Exception("Project should have a copyright notice");
            }

            // Each source file uses the project notice as its first line; an existing leading comment is replaced.
            string sourcePath = Path.Combine(plugin.PluginPath, "Source");
            string expectedComment = $"// {copyrightNotice}";
            foreach (string file in Directory.EnumerateFiles(sourcePath, "*.*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? firstLine;
                using (StreamReader reader = new(file))
                {
                    firstLine = reader.ReadLine();
                }

                if (firstLine == expectedComment)
                {
                    continue;
                }

                List<string> lines = File.ReadAllLines(file).ToList();
                if (firstLine != null && firstLine.StartsWith("//", StringComparison.Ordinal))
                {
                    lines[0] = expectedComment;
                }
                else
                {
                    lines.Insert(0, expectedComment);
                }

                File.WriteAllLines(file, lines);
                string relativePath = Path.GetRelativePath(sourcePath, file);
                logger.LogInformation($"Updated copyright notice: {relativePath}");
            }

            hostProject.SetProjectVersion(plugin.PluginDescriptor.VersionName);
            logger.LogInformation($"Updated project version to {plugin.PluginDescriptor.VersionName}");
        }

        /// <summary>Materializes selected host inputs and the target plugin, validates the layout and stamps engine association.</summary>
        public static Project PrepareWorkspace(Plugin plugin, Project hostProject, Engine engine, string workspaceProjectPath,
            bool includeOtherPlugins, string excludePlugins, ILogger logger, CancellationToken cancellationToken = default)
        {
            if (!Directory.Exists(hostProject.PluginsPath))
            {
                throw new DirectoryNotFoundException($"Host project is missing required Plugins directory: {hostProject.PluginsPath}");
            }

            logger.LogInformation($"Source Plugins directory: {hostProject.PluginsPath}");
            IReadOnlySet<string> includedSiblingPluginNames = GetIncludedSiblingPluginNames(hostProject, plugin.Name, includeOtherPlugins, excludePlugins);
            logger.LogInformation($"Copying host project to workspace: {workspaceProjectPath}");
            FileMaterializer.MaterializeDirectory(hostProject.ProjectPath, workspaceProjectPath,
                UnrealMaterializationSpecs.CreateProject(hostProject.UProjectPath, GetPluginDirectories(hostProject, includedSiblingPluginNames)),
                message => logger.LogInformation("{Message}", message), cancellationToken);

            // The target plugin is always included, independently of sibling selection.
            string workspacePluginsPath = Path.Combine(workspaceProjectPath, "Plugins");
            string workspacePluginPath = Path.Combine(workspacePluginsPath, plugin.Name);
            Directory.CreateDirectory(workspacePluginsPath);
            logger.LogInformation($"Materializing target plugin into workspace: {workspacePluginPath}");
            FileMaterializer.MaterializeDirectory(plugin.PluginPath, workspacePluginPath, UnrealMaterializationSpecs.CreatePlugin(plugin.PluginPath),
                message => logger.LogInformation("{Message}", message), cancellationToken);
            logger.LogInformation($"Finished copying host project to workspace: {workspaceProjectPath}");
            if (!Directory.Exists(workspacePluginsPath))
            {
                throw new DirectoryNotFoundException($"Workspace project copy is missing Plugins directory after copy: {workspacePluginsPath}");
            }

            logger.LogInformation($"Workspace Plugins directory: {workspacePluginsPath}");
            if (!ProjectPaths.Instance.IsTargetDirectory(workspaceProjectPath))
            {
                throw new InvalidOperationException($"Workspace project copy is not valid after copy: {workspaceProjectPath}");
            }
            if (!PluginPaths.Instance.IsTargetDirectory(workspacePluginPath))
            {
                throw new InvalidOperationException($"Could not find the target plugin inside the workspace project: {workspacePluginPath}");
            }

            Project workspaceProject = new(workspaceProjectPath);
            Plugin workspacePlugin = new(workspacePluginPath);
            logger.LogInformation($"Resolved workspace plugin: {workspacePlugin.PluginPath}");
            UpdateProjectDescriptorForArchive(workspaceProject, engine.Version);
            logger.LogInformation("Updated workspace project descriptor for archive output");
            return workspaceProject;
        }

        /// <summary>Stages and stamps the target plugin, flattens resolved inputs and returns merged sibling names.</summary>
        public static IReadOnlySet<string> StagePlugin(Plugin sourcePlugin, Plugin workspacePlugin, Engine engine,
            string stagingPluginPath, string packageInputPluginPath,
            IReadOnlyList<SB.UnrealPluginFlattening.MergePlugin> mergePlugins, ILogger logger, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(mergePlugins);
            FileUtils.DeleteDirectoryIfExists(stagingPluginPath);
            FileMaterializer.MaterializeDirectory(workspacePlugin.PluginPath, stagingPluginPath, UnrealMaterializationSpecs.CreatePlugin(workspacePlugin.PluginPath),
                message => logger.LogInformation("{Message}", message), cancellationToken);
            logger.LogInformation($"Copied plugin to staging destination: {stagingPluginPath}");
            if (!PluginPaths.Instance.IsTargetDirectory(stagingPluginPath))
            {
                throw new InvalidOperationException($"Staged plugin was not created successfully: {stagingPluginPath}");
            }

            Plugin stagingPlugin = new(stagingPluginPath);
            UpdatePluginDescriptorForArchive(sourcePlugin.PluginDescriptor, stagingPlugin, engine.Version);
            logger.LogInformation("Refreshing BuildPlugin host plugin input from '{StagingPluginPath}' to '{PackageInputPluginPath}'.", stagingPlugin.PluginPath, packageInputPluginPath);
            if (mergePlugins.Count > 0)
            {
                logger.LogInformation("Flattening {MergePluginCount} merge plugin(s) into staged plugin '{PluginName}'.", mergePlugins.Count, stagingPlugin.Name);
            }

            // The flattener owns source validation and rewriting; its generated output is the persistent BuildPlugin input.
            SB.UnrealPluginFlattening.PluginFlattener.Flatten(stagingPlugin.UPluginPath, mergePlugins, packageInputPluginPath,
                message => logger.LogInformation("{Message}", message), cancellationToken);
            /* Archive creation needs an isolated source-only snapshot, while the persistent package input retains generated
               build directories across runs. Mirror only the generated output for that archive-facing staging role. */
            FileMaterializer.MaterializeDirectory(packageInputPluginPath, stagingPlugin.PluginPath,
                UnrealMaterializationSpecs.CreatePlugin(packageInputPluginPath), message => logger.LogInformation("{Message}", message), cancellationToken, mirrorDirectories: true);
            stagingPlugin.LoadDescriptor();
            logger.LogInformation($"Updated plugin descriptor for staging: {stagingPlugin.PluginDescriptor.VersionName}");
            return mergePlugins
                .Select(mergePlugin => Path.GetFileNameWithoutExtension(mergePlugin.DescriptorPath))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Builds the distribution filename prefix using plugin version, engine version and nonstandard branch suffix.</summary>
        public static string BuildArchivePrefix(Plugin plugin, EngineVersion engineVersion, string? branchName)
        {
            PluginDescriptor pluginDescriptor = plugin.PluginDescriptor;
            bool standardBranch = true;
            if (!string.IsNullOrEmpty(branchName))
            {
                string[] standardBranchNames = { "master", "develop", "development" };
                string[] standardBranchPrefixes = { "version/", "release/", "hotfix/" };
                standardBranch = standardBranchNames.Contains(branchName, StringComparer.InvariantCultureIgnoreCase) ||
                                 standardBranchPrefixes.Any(prefix => branchName.StartsWith(prefix, StringComparison.InvariantCultureIgnoreCase));
            }

            string archivePrefix = plugin.Name;
            if (pluginDescriptor.IsBetaVersion)
            {
                archivePrefix += "_beta";
            }

            string pluginVersionString = pluginDescriptor.VersionName;
            string fullPluginVersionString = pluginVersionString;
            if (!string.IsNullOrEmpty(branchName) &&
                !pluginDescriptor.VersionName.Contains(branchName) &&
                !engineVersion.ToString().Contains(branchName) &&
                !standardBranch)
            {
                fullPluginVersionString = $"{pluginVersionString}-{branchName.Replace("/", "-")}";
            }

            archivePrefix += $"_{fullPluginVersionString}";
            archivePrefix += $"_UE{engineVersion.MajorMinorString}";
            archivePrefix += "_";
            return archivePrefix;
        }

        /// <summary>Prepares the project-plugin base with selected unmerged siblings, engine association and deployment version.</summary>
        public static Project MaterializeProjectPluginBase(Plugin sourcePlugin, Project hostProject, Project workspaceProject,
            Engine engine, string exampleProjectPath, bool includeOtherPlugins, string excludePlugins,
            IReadOnlySet<string> mergedPluginNames, ILogger logger, CancellationToken cancellationToken = default)
        {
            IReadOnlySet<string> includedSiblingPluginNames = GetIncludedSiblingPluginNames(hostProject, sourcePlugin.Name, includeOtherPlugins, excludePlugins, mergedPluginNames);
            FileMaterializer.MaterializeDirectory(workspaceProject.ProjectPath, exampleProjectPath,
                UnrealMaterializationSpecs.CreateProject(workspaceProject.UProjectPath, GetPluginDirectories(workspaceProject, includedSiblingPluginNames)),
                message => logger.LogInformation("{Message}", message), cancellationToken, mirrorDirectories: true);
            if (!ProjectPaths.Instance.IsTargetDirectory(exampleProjectPath))
            {
                throw new InvalidOperationException($"Project-plugin base was not materialized successfully: {exampleProjectPath}");
            }

            Project exampleProject = new(exampleProjectPath);
            UpdateProjectDescriptorForArchive(exampleProject, engine.Version);
            logger.LogInformation($"Updated project descriptor for archive: EngineAssociation = {engine.Version}");
            string exampleProjectVersion = ProjectConfig.BuildVersionWithEnginePrefix(sourcePlugin.PluginDescriptor.VersionName, engine.Version);
            exampleProject.SetProjectVersion(exampleProjectVersion);
            logger.LogInformation($"Updated project version to {exampleProjectVersion}");
            return exampleProject;
        }

        /// <summary>Installs packaged plugin outputs into a prepared project so validation exercises the distributable payload.</summary>
        public static Plugin InstallDistributablePluginIntoProject(Plugin builtPlugin, Project project, ILogger logger, CancellationToken cancellationToken = default)
        {
            string installedPluginPath = Path.Combine(project.PluginsPath, builtPlugin.Name);
            Directory.CreateDirectory(project.PluginsPath);
            FileMaterializer.MaterializeDirectory(builtPlugin.PluginPath, installedPluginPath, UnrealMaterializationSpecs.CreatePlugin(builtPlugin.PluginPath, includeBuildOutputs: true),
                message => logger.LogInformation("{Message}", message), cancellationToken, mirrorDirectories: true);
            if (!PluginPaths.Instance.IsTargetDirectory(installedPluginPath))
            {
                throw new InvalidOperationException($"Built plugin was not installed into the project-plugin base successfully: {installedPluginPath}");
            }

            Plugin installedPlugin = new(installedPluginPath);
            logger.LogInformation("Installed distributable plugin into project-plugin base: {InstalledPluginPath}", installedPlugin.PluginPath);
            return installedPlugin;
        }

        /// <summary>Copies prebuilt project/plugin inputs for Clang validation while preserving destination project build caches.</summary>
        public static Project PrepareClangVariant(Project sourceProject, string destinationPath, ILogger logger, CancellationToken cancellationToken = default)
        {
            Project variant = MaterializePrebuiltProjectVariant(sourceProject, destinationPath, "Clang validation variant was not created successfully", logger, cancellationToken);
            logger.LogInformation($"Prepared Clang validation variant: {variant.ProjectPath}");
            return variant;
        }

        /// <summary>Copies prebuilt inputs and removes the project plugin so packaging resolves its engine installation.</summary>
        public static Project PrepareEnginePluginVariant(Project sourceProject, string destinationPath, string pluginName, ILogger logger, CancellationToken cancellationToken = default)
        {
            Project variant = MaterializePrebuiltProjectVariant(sourceProject, destinationPath, "Engine-plugin variant was not created successfully", logger, cancellationToken);
            variant.RemovePlugin(pluginName);
            logger.LogInformation($"Prepared engine-plugin variant: {variant.ProjectPath}");
            return variant;
        }

        /// <summary>Copies prebuilt inputs, removes the project plugin and converts to blueprint-only while retaining siblings.</summary>
        public static Project PrepareBlueprintDemoVariant(Project sourceProject, string destinationPath, string pluginName, ILogger logger, CancellationToken cancellationToken = default)
        {
            Project variant = MaterializePrebuiltProjectVariant(sourceProject, destinationPath, "Blueprint/demo variant was not created successfully", logger, cancellationToken);
            variant.RemovePlugin(pluginName);
            variant.ConvertToBlueprintOnly();
            // Return descriptor state matching the prepared files so callers can immediately use blueprint-only metadata.
            variant.LoadDescriptor();
            logger.LogInformation($"Prepared blueprint/demo variant: {variant.ProjectPath}");
            return variant;
        }

        /// <summary>Materializes editor and plugin outputs while preserving each variant's own root project build-output cache.</summary>
        private static Project MaterializePrebuiltProjectVariant(Project sourceProject, string destinationPath, string failureMessage, ILogger logger, CancellationToken cancellationToken)
        {
            List<string> pluginDirectories = sourceProject.Plugins.Select(plugin => plugin.PluginPath).ToList();
            FileMaterializationSpec variantSpec = UnrealMaterializationSpecs.CreateProject(sourceProject.UProjectPath, pluginDirectories, includePluginBuildOutputs: true);
            // Editor receipts are required by BuildCookRun when editor compilation is disabled, but game executable
            // outputs remain owned by each destination project workspace so persistent variant caches stay isolated.
            ProjectEditorBuildOutputs.AddTo(variantSpec, sourceProject);
            FileMaterializer.MaterializeDirectory(sourceProject.ProjectPath, destinationPath, variantSpec,
                message => logger.LogInformation("{Message}", message), cancellationToken, mirrorDirectories: true);
            if (!ProjectPaths.Instance.IsTargetDirectory(destinationPath))
            {
                throw new InvalidOperationException($"{failureMessage}: {destinationPath}");
            }

            return new Project(destinationPath);
        }

        /// <summary>
        /// Permanently deletes every copy of the named plugin from the engine's Marketplace folder, at any depth. Plugins
        /// shipped with the engine are not affected.
        /// </summary>
        public static void RemoveExistingEnginePluginInstall(Engine engine, string pluginName, ILogger logger, CancellationToken cancellationToken = default)
        {
            // An empty name would resolve to the Marketplace folder itself and delete every installed plugin.
            ArgumentException.ThrowIfNullOrWhiteSpace(pluginName);
            cancellationToken.ThrowIfCancellationRequested();

            /* The direct install folder counts as a copy even without a descriptor, so incomplete installs are removed too.
               Folders behind a link belong to another location, so the plugins inside them must not be deleted.
               Materialize the matches first because deletion changes the tree being enumerated. */
            List<string> installedPluginPaths = PluginSearch.FindPluginDirectories(
                    engine.GetMarketplacePluginsPath(), pluginName, includeLinkedGroupingFolders: false)
                .Append(engine.GetMarketplacePluginPath(pluginName))
                .Where(Directory.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (installedPluginPaths.Count == 0)
            {
                logger.LogInformation("No existing engine plugin install found for {PluginName}.", pluginName);
                return;
            }

            // UBT chooses one descriptor for duplicate plugin names while compiling the command-line plugin, so a stale
            // engine install with the same name must be hidden before the distributable package build begins.
            foreach (string installedPluginPath in installedPluginPaths)
            {
                logger.LogInformation("Removing existing engine plugin install: {EnginePluginPath}", installedPluginPath);
                FileUtils.DeleteDirectory(installedPluginPath);
            }
        }

        /// <summary>Replaces the engine Marketplace plugin directory with the complete built payload.</summary>
        public static Plugin InstallBuiltPluginToEngine(Plugin builtPlugin, Engine engine, ILogger logger, CancellationToken cancellationToken = default)
        {
            string installedPluginPath = engine.GetMarketplacePluginPath(builtPlugin.Name);
            logger.LogInformation($"Copying plugin to {installedPluginPath}");
            FileUtils.DeleteDirectoryIfExists(installedPluginPath);
            DirectoryMaterializer.Copy(builtPlugin.PluginPath, installedPluginPath, cancellationToken: cancellationToken);
            return new Plugin(installedPluginPath);
        }

        /// <summary>Resets an explicit project path and creates a descriptor-only project enabling the engine plugin.</summary>
        public static Project CreateEmptyEnginePluginProject(string projectPath, string projectName, Engine engine, string pluginName, ILogger logger, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Each validation starts from a descriptor-only project shell.
            FileUtils.DeleteDirectoryIfExists(projectPath, logger);
            Project project = Project.CreateEmpty(projectPath, projectName, engine.Version);
            project.SetPluginEnabled(pluginName, true);
            return project;
        }

        /// <summary>Archives a dedicated project copy, retaining sibling plugin outputs and pruning root outputs and PDB files.</summary>
        public static void CreateExampleProjectArchive(Project blueprintVariant, string archiveProjectPath, string exampleProjectZipPath, ILogger logger, CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(exampleProjectZipPath))!);
            FileUtils.DeleteDirectoryIfExists(archiveProjectPath, logger);
            // Source example archives omit root project binaries but must keep each code plugin's packaged module outputs.
            List<string> pluginDirectories = blueprintVariant.Plugins.Select(plugin => plugin.PluginPath).ToList();
            FileMaterializationSpec archiveProjectSpec = UnrealMaterializationSpecs.CreateProject(blueprintVariant.UProjectPath, pluginDirectories, includePluginBuildOutputs: true);
            FileMaterializer.MaterializeDirectory(blueprintVariant.ProjectPath, archiveProjectPath, archiveProjectSpec,
                message => logger.LogInformation("{Message}", message), cancellationToken, mirrorDirectories: true);
            if (!ProjectPaths.Instance.IsTargetDirectory(archiveProjectPath))
            {
                throw new InvalidOperationException($"Example-project archive copy is not available: {archiveProjectPath}");
            }

            Project archiveProject = new(archiveProjectPath);
            string[] allowedExampleProjectSubDirectoryNames = { "Content", "Config", "Plugins" };
            FileUtils.DeleteOtherSubdirectories(archiveProject.ProjectPath, allowedExampleProjectSubDirectoryNames);
            FileUtils.DeleteFilesWithExtension(archiveProject.ProjectPath, new[] { ".pdb" }, SearchOption.AllDirectories);
            FileUtils.DeleteFileIfExists(exampleProjectZipPath);
            FileUtils.CreateZipFromDirectory(archiveProject.ProjectPath, exampleProjectZipPath, false, logger);
        }

        /// <summary>Resolves siblings that remain separate project plugins during deployment validation.</summary>
        private static IReadOnlySet<string> GetIncludedSiblingPluginNames(Project referenceProject, string targetPluginName,
            bool includeOtherPlugins, string excludePlugins, IReadOnlySet<string>? additionallyExcludedPluginNames = null)
        {
            HashSet<string> excludedPluginNames = GetExcludedPluginNames(excludePlugins);
            if (additionallyExcludedPluginNames != null)
            {
                excludedPluginNames.UnionWith(additionallyExcludedPluginNames);
            }

            if (!includeOtherPlugins)
            {
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            // Name selection reads standalone plugin models; runtime target lifetime belongs to operation entry points.
            return referenceProject.Plugins
                .Where(plugin => !plugin.Name.Equals(targetPluginName, StringComparison.OrdinalIgnoreCase))
                .Where(plugin => !excludedPluginNames.Contains(plugin.Name))
                .Select(plugin => plugin.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Resolves plugin names to directories of one project, because names can be selected from a different project copy.
        /// </summary>
        private static List<string> GetPluginDirectories(Project project, IReadOnlySet<string> pluginNames)
        {
            return project.Plugins
                .Where(plugin => pluginNames.Contains(plugin.Name))
                .Select(plugin => plugin.PluginPath)
                .ToList();
        }

        /// <summary>Parses comma-delimited sibling exclusions into case-insensitive plugin names.</summary>
        private static HashSet<string> GetExcludedPluginNames(string excludePlugins)
        {
            return excludePlugins.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Stamps archive plugin and engine versions while retaining unmodeled descriptor fields.</summary>
        private static void UpdatePluginDescriptorForArchive(PluginDescriptor sourceDescriptor, Plugin plugin, EngineVersion engineVersion)
        {
            JObject pluginDescriptor = JObject.Parse(File.ReadAllText(plugin.UPluginPath));
            bool modified = false;
            // Check version name - use same format as example project
            string desiredVersionName = ProjectConfig.BuildVersionWithEnginePrefix(sourceDescriptor.VersionName, engineVersion);
            modified |= pluginDescriptor.Set("VersionName", desiredVersionName);
            // Check engine version
            EngineVersion desiredEngineMajorMinorVersion = engineVersion.WithPatch(0);
            modified |= pluginDescriptor.Set("EngineVersion", desiredEngineMajorMinorVersion.ToString());
            if (modified)
            {
                File.WriteAllText(plugin.UPluginPath, pluginDescriptor.ToString());
            }
        }

        /// <summary>Stamps major/minor engine association while retaining unmodeled project descriptor fields.</summary>
        private static void UpdateProjectDescriptorForArchive(Project project, EngineVersion engineVersion)
        {
            JObject projectDescriptor = JObject.Parse(File.ReadAllText(project.UProjectPath));
            bool modified = false;
            // Check engine association - use major.minor format
            string desiredEngineAssociation = engineVersion.MajorMinorString;
            modified |= projectDescriptor.Set("EngineAssociation", desiredEngineAssociation);
            if (modified)
            {
                File.WriteAllText(project.UProjectPath, projectDescriptor.ToString());
                project.LoadDescriptor();
            }
        }
    }
}
