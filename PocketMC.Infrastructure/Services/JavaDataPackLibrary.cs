using System.IO.Compression;
using System.Text.Json;
using PocketMC.Core.Models;
using PocketMC.Infrastructure.Marketplace;

namespace PocketMC.Infrastructure.Services;

public sealed record JavaDataPack(string Name, bool Enabled, bool IsDirectory)
{
    public string State => Enabled ? "Enabled" : "Disabled";
    public string ToggleText => Enabled ? "Disable" : "Enable";
}

// "datapacks.disabled" is a sibling of "datapacks", matching the Windows client.
public static class JavaDataPackLibrary
{
    private const string Active = "datapacks", Disabled = "datapacks.disabled";
    public static bool Supports(EngineType type) =>
        type is EngineType.VanillaJava or EngineType.Paper or EngineType.Fabric or EngineType.Forge or EngineType.NeoForge;

    public static IReadOnlyList<JavaDataPack> List(ServerInstance instance)
    {
        string world = World(instance);
        var packs = new List<JavaDataPack>();
        foreach (var (dir, enabled) in new[] { (Active, true), (Disabled, false) })
        {
            string root = Check(Path.Combine(world, dir));
            if (!Directory.Exists(root)) continue;
            foreach (var p in Directory.EnumerateFileSystemEntries(root))
            {
                var name = Path.GetFileName(p);
                if (name.StartsWith('.') || PathSafety.HasReparsePoint(p)) continue;
                bool folder = Directory.Exists(p);
                if (folder ? File.Exists(Path.Combine(p, "pack.mcmeta")) : name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    packs.Add(new(name, enabled, folder));
            }
        }
        return packs.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenByDescending(p => p.Enabled).ToArray();
    }

    public static (DataPackLocalMetadata Meta, DataPackInnerIdentity Identity, DataPackCompatibilityResult Compatibility) Describe(ServerInstance server,JavaDataPack pack)
    {
        string path=Target(World(server),pack.Enabled?Active:Disabled,pack.Name);
        var meta=DataPackMetadataReader.Read(path,pack.IsDirectory);
        return(meta,DataPackMetadataReader.ReadInnerIdentity(path,pack.IsDirectory),DataPackMetadataReader.CheckCompatibility(meta,server.EngineVersion));
    }

    public static async Task ImportAsync(ServerInstance instance, string source, CancellationToken ct = default)
    {
        using var gate = await new InstanceOperationCoordinator().AcquireAsync(instance.Path, requiresStopped: true, ct);
        string world = World(instance);
        string name = Path.GetFileName(source);
        if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Choose a Java data pack ZIP.");
        string destination = Target(world, Active, name);
        if (Exists(destination) || Exists(Target(world, Disabled, name))) throw new IOException("A data pack with this name is already installed.");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string stage = Path.Combine(Path.GetDirectoryName(destination)!, ".import-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var input = File.OpenRead(source))
            await using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                await input.CopyToAsync(output, ct);
            await ValidateArchiveAsync(stage, ct);
            DisallowDuplicateIdentity(instance, stage);
            ct.ThrowIfCancellationRequested();
            File.Move(stage, destination);
        }
        finally { if (File.Exists(stage)) File.Delete(stage); }
    }

    internal static void DisallowDuplicateIdentity(ServerInstance instance, string candidate, string? exceptFile = null)
    {
        var source = DataPackMetadataReader.ReadInnerIdentity(candidate, false);
        string world = World(instance);
        foreach (var installed in List(instance))
        {
            string path = Target(world, installed.Enabled ? Active : Disabled, installed.Name);
            if (path == exceptFile) continue;
            var identity = DataPackMetadataReader.ReadInnerIdentity(path, installed.IsDirectory);
            if (DataPackMetadataReader.AreSamePackIdentity(source, identity, out var why))
                throw new IOException($"This pack already exists as “{installed.Name}” ({why}). Nothing was overwritten.");
        }
    }

    internal static async Task ValidateArchiveAsync(string path, CancellationToken ct)
    {
        using (var archive = ZipFile.OpenRead(path))
            {
                LocalWorldArchive.CheckZip(archive);
                var metadata = archive.GetEntry("pack.mcmeta");
                if (metadata == null || metadata.Length > 1024 * 1024 || !archive.Entries.Any(e => e.FullName.StartsWith("data/", StringComparison.Ordinal) && e.Name.Length != 0))
                    throw new InvalidDataException("Expected pack.mcmeta and data/ at the root of a Java data pack.");
                using var stream = metadata.Open();
                using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                if (!json.RootElement.TryGetProperty("pack", out var pack) || pack.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Invalid pack.mcmeta: missing pack object.");
            }
    }

    public static async Task SetEnabledAsync(ServerInstance instance, JavaDataPack entry, bool enable)
    {
        using var gate = await new InstanceOperationCoordinator().AcquireAsync(instance.Path, requiresStopped: true);
        string world = World(instance);
        if (enable == entry.Enabled) return;
        string from = Target(world, entry.Enabled ? Active : Disabled, entry.Name);
        string to = Target(world, enable ? Active : Disabled, entry.Name);
        if (!Exists(from)) throw new FileNotFoundException("Data pack not found.", entry.Name);
        if (Exists(to)) throw new IOException("A data pack with this name already exists in the destination.");
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to);
    }

    public static async Task RemoveAsync(ServerInstance instance, JavaDataPack entry)
    {
        using var gate = await new InstanceOperationCoordinator().AcquireAsync(instance.Path, requiresStopped: true);
        // Remove only the explicitly selected active/inactive copy.
        string from = Target(World(instance), entry.Enabled ? Active : Disabled, entry.Name);
        await PackProvenance.RemoveAsync(instance,World(instance),entry.Name,from,default);
    }

    private static bool Exists(string p) => Directory.Exists(p) || File.Exists(p);
    internal static string World(ServerInstance instance)
    {
        if (!Supports(instance.EngineType)) throw new InvalidOperationException("Java data packs aren't supported on this server engine.");
        string root = Check(instance.Path);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("The selected instance directory no longer exists.");
        return WorldManager.ResolveWorldDirectory(root, instance.EngineType);
    }
    internal static string Target(string world, string dir, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.StartsWith('.') || name.IndexOfAny(new[] { '/', '\\', ':', '\0' }) >= 0 || name.Any(char.IsControl))
            throw new InvalidDataException("Invalid data pack name.");
        string root = Check(Path.Combine(world, dir));
        return Check(PathSafety.ValidateContainedPath(root, name) ?? throw new InvalidDataException("Invalid data pack path."));
    }
    private static string Check(string p)
    {
        if (PathSafety.HasReparsePoint(p) || new FileInfo(p).LinkTarget != null)
            throw new InvalidDataException("Linked data pack paths are not supported.");
        return p;
    }
}
