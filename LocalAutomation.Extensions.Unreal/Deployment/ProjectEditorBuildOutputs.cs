using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using SB.FileMaterialization;
using SB.UnrealUtilities;

namespace LocalAutomation.Extensions.Unreal.Deployment;

/// <summary>
/// Selects a project's built editor files for a copy. BuildCookRun requires them when editor compilation is disabled.
/// </summary>
internal static class ProjectEditorBuildOutputs
{
    /// <summary>
    /// Adds only the root project binaries declared by editor target receipts so cook/package steps can find the
    /// prebuilt editor target without importing another workspace's game executable outputs.
    /// </summary>
    public static void AddTo(FileMaterializationSpec spec, Project project)
    {
        string projectBinariesPath = Path.Combine(project.ProjectPath, "Binaries");
        if (!Directory.Exists(projectBinariesPath))
        {
            return;
        }

        // Collect entries first so multiple editor receipts cannot schedule the same file for concurrent copies.
        HashSet<string> relativePaths = new(StringComparer.OrdinalIgnoreCase);
        foreach (string receiptPath in Directory.GetFiles(projectBinariesPath, "*.target", SearchOption.AllDirectories).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            BuildReceipt receipt = ReadBuildReceipt(receiptPath);
            if (!string.Equals(receipt.TargetType, "Editor", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            AddRequiredProjectRelativePath(relativePaths, project.ProjectPath, Path.GetRelativePath(project.ProjectPath, receiptPath), receiptPath);
            foreach (string receiptOutputPath in receipt.EnumerateOutputPaths())
            {
                if (TryResolveProjectRelativePath(project.ProjectPath, receiptOutputPath, out string relativePath)
                    && IsSameOrDescendantPath(projectBinariesPath, Path.Combine(project.ProjectPath, relativePath)))
                {
                    AddRequiredProjectRelativePath(relativePaths, project.ProjectPath, relativePath, receiptPath);
                }
            }
        }

        foreach (string relativePath in relativePaths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            spec.Add(relativePath, required: true);
        }
    }

    /// <summary>
    /// Reads and deserializes one UBT target receipt from disk.
    /// </summary>
    private static BuildReceipt ReadBuildReceipt(string receiptPath)
    {
        return JsonConvert.DeserializeObject<BuildReceipt>(File.ReadAllText(receiptPath))
            ?? throw new InvalidDataException($"Could not deserialize target receipt: {receiptPath}");
    }

    /// <summary>
    /// Resolves one receipt path and accepts only paths that live under the project root.
    /// </summary>
    private static bool TryResolveProjectRelativePath(string projectPath, string receiptOutputPath, out string relativePath)
    {
        relativePath = string.Empty;
        string? absolutePath = ResolveReceiptPath(projectPath, receiptOutputPath);
        if (absolutePath == null || !IsSameOrDescendantPath(projectPath, absolutePath))
        {
            return false;
        }

        relativePath = Path.GetRelativePath(projectPath, absolutePath);
        if (relativePath == ".")
        {
            throw new InvalidDataException($"Target receipt output cannot refer to the project root: {receiptOutputPath}");
        }

        return true;
    }

    /// <summary>
    /// Adds one project-relative output path after confirming the current receipt still points at existing content.
    /// </summary>
    private static void AddRequiredProjectRelativePath(ISet<string> relativePaths, string projectPath, string relativePath, string receiptPath)
    {
        if (relativePath == ".")
        {
            throw new InvalidDataException($"Target receipt output cannot refer to the project root: {receiptPath}");
        }

        string absolutePath = Path.GetFullPath(Path.Combine(projectPath, relativePath));
        if (!IsSameOrDescendantPath(projectPath, absolutePath))
        {
            throw new InvalidDataException($"Target receipt output must stay inside the project root: {relativePath}");
        }

        if (!File.Exists(absolutePath) && !Directory.Exists(absolutePath))
        {
            throw new FileNotFoundException($"Target receipt '{receiptPath}' lists a project-local output that does not exist: {absolutePath}", absolutePath);
        }

        relativePaths.Add(Path.GetRelativePath(projectPath, absolutePath));
    }

    /// <summary>
    /// Expands the receipt variables needed for project-local build products and rejects engine or unknown locations.
    /// </summary>
    private static string? ResolveReceiptPath(string projectPath, string receiptPath)
    {
        const string projectDirToken = "$(ProjectDir)";
        if (receiptPath.StartsWith(projectDirToken, StringComparison.OrdinalIgnoreCase))
        {
            string relativePath = receiptPath[projectDirToken.Length..].TrimStart('/', '\\');
            return Path.GetFullPath(Path.Combine(projectPath, relativePath));
        }

        if (Path.IsPathRooted(receiptPath))
        {
            return Path.GetFullPath(receiptPath);
        }

        return null;
    }

    /// <summary>
    /// Returns whether a resolved receipt path is the requested root itself or a descendant of that root.
    /// </summary>
    private static bool IsSameOrDescendantPath(string rootPath, string candidatePath)
    {
        string normalizedRootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        string normalizedCandidatePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
        string rootWithSeparator = normalizedRootPath + Path.DirectorySeparatorChar;
        return string.Equals(normalizedRootPath, normalizedCandidatePath, StringComparison.OrdinalIgnoreCase)
            || normalizedCandidatePath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Represents the subset of a UBT target receipt needed for exact generated-output materialization.
    /// </summary>
    private sealed class BuildReceipt
    {
        /// <summary>
        /// Gets or sets the Unreal target type, such as Editor or Game.
        /// </summary>
        public string TargetType { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the files UBT declared as direct build products.
        /// </summary>
        public List<BuildReceiptPathEntry>? BuildProducts { get; set; }

        /// <summary>
        /// Gets or sets the files UAT may need at runtime when staging the target.
        /// </summary>
        public List<BuildReceiptPathEntry>? RuntimeDependencies { get; set; }

        /// <summary>
        /// Enumerates every non-empty output path declared by product and runtime-dependency sections.
        /// </summary>
        public IEnumerable<string> EnumerateOutputPaths()
        {
            IEnumerable<BuildReceiptPathEntry> buildProducts = BuildProducts ?? Enumerable.Empty<BuildReceiptPathEntry>();
            IEnumerable<BuildReceiptPathEntry> runtimeDependencies = RuntimeDependencies ?? Enumerable.Empty<BuildReceiptPathEntry>();
            foreach (BuildReceiptPathEntry entry in buildProducts.Concat(runtimeDependencies))
            {
                if (!string.IsNullOrWhiteSpace(entry.Path))
                {
                    yield return entry.Path;
                }
            }
        }
    }

    /// <summary>
    /// Represents one path-bearing entry inside a UBT target receipt.
    /// </summary>
    private sealed class BuildReceiptPathEntry
    {
        /// <summary>
        /// Gets or sets the path string exactly as serialized by UBT.
        /// </summary>
        public string Path { get; set; } = string.Empty;
    }
}
