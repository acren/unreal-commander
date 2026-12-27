using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LocalAutomation.Extensions.Unreal.Operations.OperationOptionTypes;
using LocalAutomation.Runtime;
using SB.UnrealUtilities;

namespace LocalAutomation.Extensions.Unreal.Unreal
{
    /// <summary>
    /// Builds stable persistent-workspace key parts for Unreal workflows that preserve reusable generated artifacts.
    /// </summary>
    internal static class UnrealWorkspaceKeys
    {
        /// <summary>
        /// Builds identity parts for a persistent project root from explicit purpose dimensions rather than copied source
        /// layout. Source and plugin directory changes are refreshed by materialization before the workspace is used.
        /// </summary>
        internal static PersistentWorkspaceKey ProjectWorkspace(
            Engine engine,
            Project sourceProject,
            string? workspaceNamespace = null,
            (BuildConfiguration Configuration, UbtCompiler Compiler, UbtCppStandard CppStandard)? compileSettings = null)
        {
            ArgumentNullException.ThrowIfNull(sourceProject);

            // All project workspaces are scoped by engine install and source project name; optional dimensions describe why
            // the root exists without turning refreshed source layout into a cache-busting key input.
            List<KeyValuePair<string, string>> components = CreateComponents("ProjectWorkspace", engine);
            components.Add(new("ProjectName", sourceProject.Name));
            if (workspaceNamespace != null)
            {
                // Namespace is the caller-owned string partition for persistent roots that share the same engine/project.
                components.Add(new("Namespace", RequireText(workspaceNamespace, nameof(workspaceNamespace), "Workspace namespace is required when provided for a persistent project workspace.")));
            }

            if (compileSettings is { } settings)
            {
                components.Add(new("Configuration", settings.Configuration.ToString()));
                components.Add(new("Compiler", settings.Compiler.ToString()));
                components.Add(new("CppStandard", settings.CppStandard.ToString()));
            }

            return CreateKey(components);
        }

        /// <summary>
        /// Builds identity parts for a BuildPlugin-style package workspace with a generated host project.
        /// </summary>
        internal static PersistentWorkspaceKey PluginPackage(
            Engine engine,
            string workspaceNamespace,
            string pluginName)
        {
            List<KeyValuePair<string, string>> components = CreateComponents("PluginPackage", engine);
            components.Add(new("Namespace", RequireText(workspaceNamespace, nameof(workspaceNamespace), "Workspace namespace is required for persistent plugin packaging.")));
            components.Add(new("PluginName", RequireText(pluginName, nameof(pluginName), "Plugin name is required for persistent plugin packaging.")));
            return CreateKey(components);
        }

        /// <summary>
        /// Starts the labeled key components with the dimensions that every Unreal workspace shares.
        /// </summary>
        private static List<KeyValuePair<string, string>> CreateComponents(string workspaceType, Engine engine)
        {
            return new()
            {
                new("Domain", "Unreal"),
                new("WorkspaceType", workspaceType),
                new("EnginePath", NormalizeEnginePath(engine)),
                new("EngineVersion", engine.Version.MajorMinorString)
            };
        }

        /// <summary>
        /// Creates a key whose hash uses the component values in order. A change to the values or to their order moves the
        /// workspace to a new root, which discards its reusable build artifacts.
        /// </summary>
        private static PersistentWorkspaceKey CreateKey(List<KeyValuePair<string, string>> components)
        {
            return new PersistentWorkspaceKey(components.Select(component => component.Value), components);
        }

        /// <summary>
        /// Returns non-empty configuration text or throws with a parameter-specific message.
        /// </summary>
        private static string RequireText(string value, string parameterName, string message)
        {
            return string.IsNullOrWhiteSpace(value)
                ? throw new ArgumentException(message, parameterName)
                : value;
        }

        /// <summary>
        /// Normalizes engine install paths so equivalent Windows paths share the same workspace and lock identity.
        /// </summary>
        internal static string NormalizeEnginePath(Engine engine)
        {
            ArgumentNullException.ThrowIfNull(engine);
            return Path.GetFullPath(engine.TargetPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToUpperInvariant();
        }
    }
}
