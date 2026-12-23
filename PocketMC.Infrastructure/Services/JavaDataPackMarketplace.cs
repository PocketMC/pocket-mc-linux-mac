using System.Text.Json;
using PocketMC.Core.Models;
using PocketMC.Core.Services;

namespace PocketMC.Infrastructure.Services;

public sealed record ManagedDataPack(string Provider, string Project, string Version, string FileName, string Hash, string HashType);

// Resolve and stage the entire data pack dependency tree before changing the world.
// Do not silently install server plugins or external resource packs as data packs.
public sealed class JavaDataPackMarketplace(HttpClient http)
{
    private const string Provenance = ".pocketmc-datapack-sources.json";
    public async Task<int> InstallAsync(ServerInstance instance, IAddonProvider provider, string projectId, CancellationToken ct = default)
    {
        string world = JavaDataPackLibrary.World(instance);
        string worldRelative = Path.GetRelativePath(instance.Path, world);
        var graph = new Dictionary<string, MarketplaceVersion>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var incompatible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requirements = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        async Task Visit(string project, string? version, int depth)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(project) && !string.IsNullOrWhiteSpace(version) && provider.Name == "Modrinth")
                project = (await provider.GetVersionByIdAsync(version))?.ProjectId ?? "";
            if (string.IsNullOrWhiteSpace(project) || depth > 32 || graph.Count >= 128) throw new InvalidDataException("Invalid or overly large data pack dependency graph.");
            if (!string.IsNullOrWhiteSpace(version))
            {
                if (requirements.TryGetValue(project, out var pinned) && pinned != version)
                    throw new InvalidDataException("Data packs require conflicting versions of " + project);
                requirements[project] = version;
            }
            if (graph.TryGetValue(project, out var installed))
            {
                if (!string.IsNullOrWhiteSpace(version) && installed.Id != version) throw new InvalidDataException("Dependency version conflict for " + project);
                return;
            }
            if (!visiting.Add(project)) throw new InvalidDataException("Data pack dependency cycle detected.");
            MarketplaceVersion? v = version == null
                ? await provider.GetLatestVersionAsync(project, instance.EngineVersion, new[] { "datapack" })
                : await provider.GetVersionByIdAsync(provider.Name == "CurseForge" ? project + ":" + version : version);
            if (v == null || !string.Equals(v.ProjectId, project, StringComparison.OrdinalIgnoreCase) ||
                (version != null && v.Id != version) || string.IsNullOrWhiteSpace(v.Id) ||
                (!string.IsNullOrWhiteSpace(instance.EngineVersion) && instance.EngineVersion != "*" &&
                 !v.GameVersions.Contains(instance.EngineVersion, StringComparer.OrdinalIgnoreCase)) ||
                (provider.Name == "Modrinth" && !v.Loaders.Contains("datapack", StringComparer.OrdinalIgnoreCase)))
                throw new InvalidDataException($"Could not confirm a data-pack release of {project} for this Minecraft version. No files changed.");
            if (!v.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || v.FileName != MarketplaceFileNameSanitizer.RequireSafeFileName(v.FileName) ||
                !Uri.TryCreate(v.DownloadUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                string.IsNullOrWhiteSpace(v.Hash) || string.IsNullOrWhiteSpace(v.HashType) || !string.Equals(v.ReleaseType, "release", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"No stable, verified data pack ZIP for {project}. Check its project page for companion resource packs or mods.");
            foreach (var dep in v.Dependencies)
                if (dep.Type == DependencyType.Required) await Visit(dep.ProjectId, dep.VersionId, depth + 1);
                else if (dep.Type == DependencyType.Incompatible) incompatible.Add(dep.ProjectId);
            graph[project] = v;
            visiting.Remove(project);
        }

        await Visit(projectId, null, 0);
        using var operation = await new InstanceOperationCoordinator().AcquireAsync(instance.Path, true, ct);
        string provenancePath = Path.Combine(world, Provenance);
        if (new FileInfo(provenancePath).LinkTarget != null) throw new InvalidDataException("Linked pack registry.");
        List<ManagedDataPack> known = File.Exists(provenancePath)
            ? JsonSerializer.Deserialize<List<ManagedDataPack>>(await File.ReadAllTextAsync(provenancePath, ct)) ?? throw new InvalidDataException("Invalid data pack registry.")
            : new();
        if (incompatible.Overlaps(graph.Keys) || known.Any(p => p.Provider == provider.Name && incompatible.Contains(p.Project)))
            throw new InvalidDataException("A requested data pack declares an incompatible installed dependency.");
        string staging = Path.Combine(instance.Path, ".pocketmc-pack-install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var transfers = new List<InstanceFileTransaction.Replacement>();
            var filenames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var downloader = new DownloaderService(http);
            foreach (var pair in graph)
            {
                var v = pair.Value;
                string target = JavaDataPackLibrary.Target(world, "datapacks", v.FileName);
                string disabled = JavaDataPackLibrary.Target(world, "datapacks.disabled", v.FileName);
                if (!filenames.Add(v.FileName)) throw new IOException("Two requested packs share a file name.");
                var record = known.Find(p => p.Provider == provider.Name && p.Project == pair.Key);
                if (record != null && record.Version == v.Id && File.Exists(target) && record.FileName == v.FileName)
                {
                    // Compare actual bytes; a file may have been edited or replaced outside PocketMC.
                    using var stream = File.OpenRead(target);
                    using var hash = v.HashType!.ToUpperInvariant().Replace("-", "") switch {
                        "SHA1" => (System.Security.Cryptography.HashAlgorithm)System.Security.Cryptography.SHA1.Create(),
                        "SHA256" => System.Security.Cryptography.SHA256.Create(),
                        "SHA512" => System.Security.Cryptography.SHA512.Create(),
                        _ => throw new InvalidDataException("Unsupported pack checksum.")
                    };
                    if (Convert.ToHexString(await hash.ComputeHashAsync(stream, ct)).Equals(v.Hash, StringComparison.OrdinalIgnoreCase)) continue;
                }
                if (File.Exists(disabled) || Directory.Exists(disabled) || File.Exists(target) || Directory.Exists(target) ||
                    (record != null && (File.Exists(JavaDataPackLibrary.Target(world, "datapacks", record.FileName)) ||
                    File.Exists(JavaDataPackLibrary.Target(world, "datapacks.disabled", record.FileName)))))
                    throw new IOException($"Pack {v.FileName} conflicts with an existing copy. Remove or enable it first; nothing has been overwritten.");

                string temp = Path.Combine(staging, v.FileName);
                await downloader.DownloadFileAsync(v.DownloadUrl, temp, v.Hash, v.HashType, cancellationToken: ct);
                await JavaDataPackLibrary.ValidateArchiveAsync(temp, ct);
                transfers.Add(new(temp, Path.GetRelativePath(instance.Path, target)));
                known.RemoveAll(p => p.Provider == provider.Name && p.Project == pair.Key);
                known.Add(new(provider.Name, pair.Key, v.Id, v.FileName, v.Hash!, v.HashType!));
            }
            if (transfers.Count == 0) return 0;
            int count = transfers.Count;
            string registry = Path.Combine(staging, Provenance);
            await File.WriteAllTextAsync(registry, JsonSerializer.Serialize(known), ct);
            transfers.Add(new(registry, Path.Combine(worldRelative, Provenance)));
            InstanceFileTransaction.Commit(instance.Path, transfers, ct);
            return count;
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
    }
}
