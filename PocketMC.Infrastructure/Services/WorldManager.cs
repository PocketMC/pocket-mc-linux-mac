using System;
using System.IO;
using System.IO.Compression;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMC.Core.Models;
using PocketMC.Infrastructure.Utils;

namespace PocketMC.Infrastructure.Services;

/// <summary>
/// Manages world archive extraction (.zip / .mcworld), world folder discovery, size reporting, and wiping.
/// </summary>
public sealed class WorldManager
{
    private readonly ILogger<WorldManager> _logger;
    private readonly InstanceOperationCoordinator _operations;

    public WorldManager(ILogger<WorldManager>? logger = null, InstanceOperationCoordinator? operations = null)
    {
        _logger = logger ?? NullLogger<WorldManager>.Instance;
        _operations = operations ?? new InstanceOperationCoordinator();
    }

    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
        { "worlds", "plugins", "mods", "libraries", "config", "backups", "runtime", "logs", "versions",
          "cache", "crash-reports", "resourcepacks", "datapacks", "bin", "behavior_packs", "resource_packs" };

    public static string DefaultName(EngineType engine) => engine == EngineType.Bedrock ? "Bedrock level" : "world";
    private static bool WorldsParent(EngineType engine) => engine is EngineType.Bedrock or EngineType.PocketMine;

    public static string ConfiguredName(string serverDir, EngineType engine)
    {
        var path = Path.Combine(serverDir, "server.properties");
        CheckLink(path);
        string name = DefaultName(engine);
        if (File.Exists(path))
            foreach (var line in File.ReadLines(path))
            {
                var parts = line.Split('=', 2);
                if (parts.Length == 2 && string.Equals(parts[0].Trim(), "level-name", StringComparison.OrdinalIgnoreCase))
                    name = parts[1].Trim();
            }
        return name;
    }

    public static string ResolveWorldDirectory(string serverDir, EngineType engineType, string? levelName = null)
    {
        if (string.IsNullOrWhiteSpace(serverDir)) throw new InvalidDataException("No instance directory.");
        var name = levelName?.Trim() ?? ConfiguredName(serverDir, engineType);
        string root = Path.GetFullPath(serverDir);
        string parent = WorldsParent(engineType) ? Path.Combine(root, "worlds") : root;
        CheckName(name);
        CheckLink(root);
        CheckLink(parent);
        string path = Path.Combine(parent, name);
        CheckLink(path);
        return path;
    }

    public static IReadOnlyList<string> ListWorlds(string root, EngineType engine)
    {
        string container = WorldsParent(engine) ? Path.Combine(root, "worlds") : root;
        CheckLink(root);
        CheckLink(container);
        if (!Directory.Exists(container)) return Array.Empty<string>();
        var names = new List<string>();
        foreach (var dir in Directory.EnumerateDirectories(container))
        {
            string name = Path.GetFileName(dir);
            if (name.StartsWith('.') || Protected.Contains(name) || IsLink(dir) || !File.Exists(Path.Combine(dir, "level.dat"))) continue;
            // Paper may give the two companion dimensions their own level.dat.
            if (!WorldsParent(engine) && (name.EndsWith("_nether") || name.EndsWith("_the_end")) &&
                (Directory.Exists(Path.Combine(dir, "DIM-1")) || Directory.Exists(Path.Combine(dir, "DIM1")))) continue;
            names.Add(name);
        }
        return names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool IsLink(string path) => PathSafety.HasReparsePoint(path) || new FileInfo(path).LinkTarget != null;
    private static void CheckLink(string path)
    { if (IsLink(path)) throw new InvalidDataException("Linked world paths cannot be modified."); }
    private static void CheckName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.StartsWith('.') || name.Any(char.IsControl) || Protected.Contains(name))
            throw new InvalidDataException("Choose a world folder name, not a server or hidden directory.");
        BackupService.ValidateBedrockLevelName(name);
    }

    private static void CheckTarget(string root, string target)
    {
        string relative = Path.GetRelativePath(root, target).Replace(Path.DirectorySeparatorChar, '/');
        var parts = relative.Split('/');
        if ((parts.Length != 1 && (parts.Length != 2 || parts[0] != "worlds")) ||
            PathSafety.ValidateContainedPath(root, relative) == null)
            throw new InvalidDataException("Not a world folder in this instance.");
        CheckName(parts[^1]);
        string current = root;
        CheckLink(current);
        foreach (var part in parts) { current = Path.Combine(current, part); CheckLink(current); }
        if (File.Exists(target) || (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any() &&
            !File.Exists(Path.Combine(target,"level.dat")) && !File.Exists(Path.Combine(target,"level.dat_old"))))
            throw new InvalidDataException("Existing folder is not a recognizable Minecraft world. Nothing was changed.");
    }

    public static (bool Exists, string StatusText, string SizeText) InspectWorld(string worldPath)
    {
        if (string.IsNullOrWhiteSpace(worldPath) || !Directory.Exists(worldPath))
        {
            return (false, "Not generated yet", "0 B (will generate on start)");
        }

        try
        {
            long totalBytes = Directory.EnumerateFiles(worldPath, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
                .Sum(path =>
                {
                    try { return new FileInfo(path).Length; }
                    catch { return 0L; }
                });

            string sizeText = totalBytes switch
            {
                >= 1024L * 1024L * 1024L => $"{totalBytes / (1024.0 * 1024.0 * 1024.0):F2} GB",
                >= 1024L * 1024L => $"{totalBytes / (1024.0 * 1024.0):F1} MB",
                >= 1024L => $"{totalBytes / 1024.0:F1} KB",
                _ => $"{totalBytes} B"
            };

            return (true, "Active World Ready", $"Location: {Path.GetFileName(worldPath)} ({sizeText})");
        }
        catch
        {
            return (true, "Active World Ready", $"Location: {Path.GetFileName(worldPath)}");
        }
    }

    public async Task ImportWorldZipAsync(
        string archivePath,
        string targetWorldPath,
        Action<double, string>? onDetailedProgress = null,
        CancellationToken cancellationToken = default, string? knownInstanceRoot = null, EngineType? expectedEngine = null)
    {
        ValidateArchiveExtension(archivePath);
        string instanceRoot = knownInstanceRoot ?? InstanceOperationCoordinator.FindInstanceRoot(targetWorldPath);
        using var operation = await _operations.AcquireAsync(instanceRoot, requiresStopped: true, cancellationToken);
        InstanceFileTransaction.Recover(instanceRoot);
        CheckTarget(instanceRoot, targetWorldPath);

        string tempDir = Path.Combine(Path.GetTempPath(), "PocketMC", $"WorldExtract-{Guid.NewGuid():N}");
        try
        {
            onDetailedProgress?.Invoke(10, "Extracting world archive...");
            using (var zip = ZipFile.OpenRead(archivePath))
            {
                LocalWorldArchive.CheckZip(zip);
                if (zip.GetEntry(".pocketmc-worlds.json") != null)
                    throw new InvalidDataException("Use Restore Backup for PocketMC multiworld archives.");
            }
            await SafeZipExtractor.ExtractAsync(archivePath, tempDir, (_, _) => cancellationToken.ThrowIfCancellationRequested());

            onDetailedProgress?.Invoke(65, "Scanning for level.dat...");
            string? worldRoot = await Task.Run(() => FindWorldRoot(tempDir), cancellationToken);
            if (worldRoot == null)
            {
                throw new InvalidOperationException(
                    "Could not find level.dat in the archive. This does not appear to be a valid Minecraft world.");
            }

            if (expectedEngine != null)
            {
                bool isBedrock = Directory.Exists(Path.Combine(worldRoot, "db"));
                bool javaRegion = Directory.Exists(Path.Combine(worldRoot, "region"));
                if ((expectedEngine != EngineType.Bedrock && expectedEngine != EngineType.PocketMine && isBedrock) ||
                    (expectedEngine == EngineType.Bedrock && javaRegion && !isBedrock))
                    throw new InvalidDataException("The map is for a different Minecraft edition; no world was changed.");
            }

            string? parentDir = Path.GetDirectoryName(targetWorldPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            string staged = Path.Combine(instanceRoot, $".world-import-{Guid.NewGuid():N}");
            try
            {
                onDetailedProgress?.Invoke(80, "Preparing replacement world...");
                await FileUtils.CopyDirectoryAsync(worldRoot, staged, cancellationToken);

                onDetailedProgress?.Invoke(90, "Installing world...");
                string relative = Path.GetRelativePath(instanceRoot, targetWorldPath);
                InstanceFileTransaction.Commit(
                    instanceRoot,
                    new[] { new InstanceFileTransaction.Replacement(staged, relative) },
                    cancellationToken);
            }
            finally
            {
                if (Directory.Exists(staged))
                {
                    await FileUtils.CleanDirectoryAsync(staged, cancellationToken);
                }
            }

            _logger.LogInformation("Imported world from {Archive} to {TargetWorld}.", archivePath, targetWorldPath);
            onDetailedProgress?.Invoke(100, "World imported successfully.");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, true); }
                catch { }
            }
        }
    }

    public Task ImportWorldZipAsync(string archivePath, string targetWorldPath, Action<string>? onProgress)
        => ImportWorldZipAsync(archivePath, targetWorldPath, (_, msg) => onProgress?.Invoke(msg));

    public async Task WipeWorldAsync(string instanceRoot, string targetWorldPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(targetWorldPath) || !Directory.Exists(targetWorldPath))
        {
            return;
        }

        using var operation = await _operations.AcquireAsync(instanceRoot, requiresStopped: true, cancellationToken);
        CheckTarget(instanceRoot, targetWorldPath);
        InstanceFileTransaction.Commit(instanceRoot, new[] { new InstanceFileTransaction.Replacement(null, Path.GetRelativePath(instanceRoot, targetWorldPath)) }, cancellationToken);
    }

    private static void ValidateArchiveExtension(string archivePath)
    {
        string ext = Path.GetExtension(archivePath);
        if (!ext.Equals(".zip", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".mcworld", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException($"Unsupported archive format '{ext}'. Expected .zip or .mcworld.");
        }
    }

    private static string? FindWorldRoot(string searchDir)
    {
        var roots = Directory.EnumerateFiles(searchDir, "level.dat", SearchOption.AllDirectories)
            .Select(Path.GetDirectoryName).Where(p => p != null).Take(2).ToArray();
        if (roots.Length > 1) throw new InvalidDataException("The archive contains multiple worlds. Select a single-world archive or use Restore Backup.");
        return roots.FirstOrDefault();
    }
}
