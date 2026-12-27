using System;
using LocalAutomation.Extensions.Abstractions;
using LocalAutomation.Runtime;
using SB.UnrealUtilities;
using Engine = LocalAutomation.Extensions.Unreal.Targets.Engine;
using Package = LocalAutomation.Extensions.Unreal.Targets.Package;
using Plugin = LocalAutomation.Extensions.Unreal.Targets.Plugin;
using Project = LocalAutomation.Extensions.Unreal.Targets.Project;

namespace LocalAutomation.Extensions.Unreal;

/// <summary>
/// Creates Unreal target instances from filesystem paths by reusing the existing target-detection helpers.
/// </summary>
public sealed class UnrealPathTargetFactory : ITargetFactory
{
    /// <summary>
    /// Gets the stable identifier for the Unreal path-based target factory.
    /// </summary>
    public string Id => "unreal.path-target-factory";

    /// <summary>
    /// Attempts to create a supported Unreal target instance from the provided path.
    /// </summary>
    public bool TryCreateTarget(string source, out IOperationTarget? target)
    {
        // The first matching layout decides the target type, so the order of the checks is part of the detection.
        target = string.IsNullOrWhiteSpace(source) ? null
            : ProjectPaths.Instance.IsTargetDirectory(source) ? new Project(source)
            : PluginPaths.Instance.IsTargetDirectory(source) ? new Plugin(source)
            : PackagePaths.Instance.IsTargetDirectory(source) ? new Package(source)
            : EnginePaths.Instance.IsTargetDirectory(source) ? new Engine(source)
            : null;
        return target != null;
    }
}
