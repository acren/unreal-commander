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

            // The receipt is itself a file under Binaries, so it needs no resolution or containment check.
            AddRequiredOutput(relativePaths, project.ProjectPath, Path.GetRelativePath(project.ProjectPath, receiptPath), receiptPath);
            foreach (string receiptOutputPath in receipt.EnumerateOutputPaths())
            {
                string? outputPath = ResolveReceiptPath(project.ProjectPath, receiptOutputPath);
                if (outputPath == null)
                {
                    continue;
                }

                string relativePath = Path.GetRelativePath(project.ProjectPath, outputPath);
                if (relativePath == ".")
                {
                    throw new InvalidDataException($"Target receipt output cannot refer to the project root: {receiptOutputPath}");
                }

                if (IsSameOrDescendantPath(projectBinariesPath, outputPath))
                {
                    AddRequiredOutput(relativePaths, project.ProjectPath, relativePath, receiptPath);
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
    /// Adds one project-relative output path after confirming the current receipt still points at existing content.
    /// </summary>
    private static void AddRequiredOutput(HashSet<string> relativePaths, string projectPath, string relativePath, string receiptPath)
    {
        string absolutePath = Path.GetFullPath(Path.Combine(projectPath, relativePath));
        if (!Path.Exists(absolutePath))
        {
            throw new FileNotFoundException($"Target receipt '{receiptPath}' lists a project-local output that does not exist: {absolutePath}", absolutePath);
        }

        relativePaths.Add(relativePath);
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
        // The same ending on both paths makes the root match itself but not a sibling whose name starts with the root name.
        return WithEndingSeparator(candidatePath).StartsWith(WithEndingSeparator(rootPath), StringComparison.OrdinalIgnoreCase);

        static string WithEndingSeparator(string path)
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar;
        }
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
            return (BuildProducts ?? new())
                .Concat(RuntimeDependencies ?? new())
                .Select(entry => entry.Path)
                .Where(path => !string.IsNullOrWhiteSpace(path));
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
