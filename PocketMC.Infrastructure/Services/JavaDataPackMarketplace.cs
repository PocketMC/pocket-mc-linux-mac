using System.Text.Json;
using System.Security.Cryptography;
using PocketMC.Core.Models;
using PocketMC.Core.Services;

namespace PocketMC.Infrastructure.Services;

public sealed record ManagedDataPack(string Provider, string Project, string Version, string FileName, string Hash, string HashType);

// Resolve and stage the entire data pack dependency tree before changing the world.
// Do not silently install server plugins or external resource packs as data packs.
public sealed class JavaDataPackMarketplace(HttpClient http)
{
    private const string Provenance = ".pocketmc-datapack-sources.json";
    public async Task<int> InstallAsync(ServerInstance instance, IAddonProvider provider, string projectId, CancellationToken ct = default,
        string? approvedVersion = null, Func<IReadOnlyList<PackCompanion>,Task<bool>>? approveCompanions = null)
    {
        string world = JavaDataPackLibrary.World(instance);
        string worldRelative = Path.GetRelativePath(instance.Path, world);
        var graph = new Dictionary<string, MarketplaceVersion>(StringComparer.OrdinalIgnoreCase);
        var kinds = new Dictionary<string, PackComponent>(StringComparer.OrdinalIgnoreCase);
        var engine = new EngineCompatibility(instance.EngineType.ToString());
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
            var info = await provider.GetProjectInfoAsync(project);
            var kind = info?.ProjectType switch { "resourcepack" => PackComponent.ResourcePack, "plugin" => PackComponent.Plugin, _ => PackComponent.DataPack };
            MarketplaceVersion? v = version == null ? null : await provider.GetVersionByIdAsync(provider.Name == "CurseForge" ? project + ":" + version : version);
            if (kind == PackComponent.DataPack && (info?.ProjectType == "mod" || info?.ProjectType == "modpack"))
            {
                // Modrinth lists some dual-loader data packs as "mod"; prefer a true data pack release.
                v ??= version == null && provider.Name == "Modrinth" ? await provider.GetLatestVersionAsync(project,instance.EngineVersion,new[] { "datapack" }) : null;
                if (v?.Loaders.Contains("datapack",StringComparer.OrdinalIgnoreCase)!=true)
                { kind=engine.SupportsPlugins ? PackComponent.Plugin : PackComponent.Mod; if (version == null) v=null; }
            }
            if (depth==0 && kind!=PackComponent.DataPack) throw new InvalidDataException("The selected project is not a data pack.");
            if ((kind==PackComponent.Plugin && !engine.SupportsPlugins) || (kind==PackComponent.Mod && !engine.SupportsMods))
                throw new InvalidDataException($"Required companion {project} is incompatible with this server engine.");
            if (v == null && version == null)
                v = kind == PackComponent.ResourcePack && provider is ModrinthService mr ? await mr.FindResourcePackAsync(project,instance.EngineVersion)
                    : await provider.GetLatestVersionAsync(project, instance.EngineVersion, kind switch { PackComponent.DataPack => new[]{"datapack"}, PackComponent.ResourcePack => new[]{""}, _ => engine.CompatibleLoaderNames });
            if (v == null || !string.Equals(v.ProjectId, project, StringComparison.OrdinalIgnoreCase) ||
                (version != null && v.Id != version) || string.IsNullOrWhiteSpace(v.Id) ||
                (!string.IsNullOrWhiteSpace(instance.EngineVersion) && instance.EngineVersion != "*" &&
                 !v.GameVersions.Contains(instance.EngineVersion, StringComparer.OrdinalIgnoreCase)) ||
                (provider.Name == "Modrinth" && kind==PackComponent.DataPack && !v.Loaders.Contains("datapack", StringComparer.OrdinalIgnoreCase)) ||
                ((kind is PackComponent.Mod or PackComponent.Plugin) && (v.ServerSide=="unsupported" ||
                 !engine.CompatibleLoaderNames.Intersect(v.Loaders.Append(v.SelectedLoader ?? ""),StringComparer.OrdinalIgnoreCase).Any())))
                throw new InvalidDataException($"Could not confirm a compatible {kind} release of {project}. No files changed.");
            string ext = kind is PackComponent.Mod or PackComponent.Plugin ? ".jar" : ".zip";
            if (!v.FileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase) || v.FileName != MarketplaceFileNameSanitizer.RequireSafeFileName(v.FileName) ||
                !Uri.TryCreate(v.DownloadUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length!=0 ||
                string.IsNullOrWhiteSpace(v.Hash) || string.IsNullOrWhiteSpace(v.HashType) || !string.Equals(v.ReleaseType,"release",StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"No stable, verified file for {project}.");
            kinds[project] = kind;
            foreach (var dep in v.Dependencies)
                if (dep.Type == DependencyType.Required) await Visit(dep.ProjectId, dep.VersionId, depth + 1);
                else if (dep.Type == DependencyType.Incompatible) incompatible.Add(dep.ProjectId);
            graph[project] = v;
            visiting.Remove(project);
        }

        await Visit(projectId, null, 0);
        if (approvedVersion != null && graph[projectId].Id != approvedVersion)
            throw new InvalidOperationException("The available version changed. Check for updates again.");
        var companions = graph.Where(g=>kinds[g.Key]!=PackComponent.DataPack).Select(g=>new PackCompanion(kinds[g.Key],g.Value.ProjectTitle,g.Value.FileName)).ToArray();
        if (companions.Length>0 && (approveCompanions==null || !await approveCompanions(companions)))
            throw new OperationCanceledException("Companion components were not approved. Nothing changed.");
        using var operation = await new InstanceOperationCoordinator().AcquireAsync(instance.Path, true, ct);
        string provenancePath = Path.Combine(world, Provenance);
        if (new FileInfo(provenancePath).LinkTarget != null) throw new InvalidDataException("Linked pack registry.");
        List<ManagedDataPack> known = File.Exists(provenancePath)
            ? JsonSerializer.Deserialize<List<ManagedDataPack>>(await File.ReadAllTextAsync(provenancePath, ct)) ?? throw new InvalidDataException("Invalid data pack registry.")
            : new();
        if (incompatible.Overlaps(graph.Keys) || known.Any(p => p.Provider == provider.Name && incompatible.Contains(p.Project)))
            throw new InvalidDataException("A requested data pack declares an incompatible installed dependency.");
        string staging = Path.Combine(instance.Path, ".pocketmc-pack-install-" + Guid.NewGuid().ToString("N"));
        var manifestLock = companions.Length == 0 ? null : AddonManifestService.GetLock(instance.Path);
        if(manifestLock!=null) await manifestLock.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(staging);
            var transfers = new List<InstanceFileTransaction.Replacement>();
            var filenames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var downloader = new DownloaderService(http);
            var plan = companions.Length == 0 ? null : new PackCompanionPlan(instance,provider.Name,staging,downloader);
            if(plan!=null && plan.Installed.Any(e=>e.Provider==provider.Name && incompatible.Contains(e.ProjectId)))
                throw new InvalidDataException("A companion conflicts with an installed add-on.");
            foreach (var pair in graph)
            {
                var v = pair.Value;
                if (kinds[pair.Key] != PackComponent.DataPack)
                {
                    if (!filenames.Add(kinds[pair.Key] + "/" + v.FileName)) throw new IOException("Two companion projects share a filename.");
                    await plan!.StageAsync(kinds[pair.Key],v,transfers,ct);
                    continue;
                }
                string target = JavaDataPackLibrary.Target(world, "datapacks", v.FileName);
                string disabled = JavaDataPackLibrary.Target(world, "datapacks.disabled", v.FileName);
                if (!filenames.Add(v.FileName)) throw new IOException("Two requested packs share a file name.");
                var record = known.Find(p => p.Provider == provider.Name && p.Project == pair.Key);
                string? oldPath = null;
                if (record != null)
                {
                    string wasActive = JavaDataPackLibrary.Target(world, "datapacks", record.FileName);
                    string wasDisabled = JavaDataPackLibrary.Target(world, "datapacks.disabled", record.FileName);
                    if (File.Exists(wasActive) && File.Exists(wasDisabled)) throw new IOException("Two copies of this tracked data pack exist.");
                    if (File.Exists(wasActive)) oldPath = wasActive;
                    if (File.Exists(wasDisabled)) { oldPath = wasDisabled; (target, disabled) = (disabled, target); }
                    if (oldPath != null)
                    {
                        if (!await MatchesAsync(oldPath, record.Hash, record.HashType, ct))
                            throw new IOException("The installed file was modified outside PocketMC. Back it up before updating.");
                        if (record.Version == v.Id && record.FileName == v.FileName && record.Hash.Equals(v.Hash, StringComparison.OrdinalIgnoreCase)) continue;
                        if (approvedVersion == null) throw new IOException("Update this installed data pack through Check for updates first.");
                    }
                }
                if ((File.Exists(disabled) || Directory.Exists(disabled)) || Directory.Exists(target) || (File.Exists(target) && target != oldPath))
                    throw new IOException($"Pack {v.FileName} conflicts with an existing copy; nothing has been overwritten.");

                string temp = Path.Combine(staging, v.FileName);
                await downloader.DownloadFileAsync(v.DownloadUrl, temp, v.Hash, v.HashType, cancellationToken: ct);
                await JavaDataPackLibrary.ValidateArchiveAsync(temp, ct);
                JavaDataPackLibrary.DisallowDuplicateIdentity(instance, temp, oldPath);
                if (oldPath != null && oldPath != target) transfers.Add(new(null, Path.GetRelativePath(instance.Path, oldPath)));
                transfers.Add(new(temp, Path.GetRelativePath(instance.Path, target)));
                known.RemoveAll(p => p.Provider == provider.Name && p.Project == pair.Key);
                known.Add(new(provider.Name, pair.Key, v.Id, v.FileName, v.Hash!, v.HashType!));
            }
            if (transfers.Count == 0) return 0;
            int count = transfers.Count(t => t.StagedPath != null);
            if (plan != null) await plan.FinishAsync(transfers,ct);
            string registry = Path.Combine(staging, Provenance);
            await File.WriteAllTextAsync(registry, JsonSerializer.Serialize(known), ct);
            transfers.Add(new(registry, Path.Combine(worldRelative, Provenance)));
            InstanceFileTransaction.Commit(instance.Path, transfers, ct);
            return count;
        }
        finally { manifestLock?.Release(); if (Directory.Exists(staging)) Directory.Delete(staging, true); }
    }
    public static ManagedDataPack? FindTracked(ServerInstance instance, JavaDataPack pack)
    {
        string path = Path.Combine(JavaDataPackLibrary.World(instance), Provenance);
        if (new FileInfo(path).LinkTarget != null) throw new InvalidDataException("Linked pack registry.");
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<List<ManagedDataPack>>(File.ReadAllText(path))?.SingleOrDefault(s => s.FileName == pack.Name);
    }

    public async Task<(ManagedDataPack Local, MarketplaceVersion Latest)> CheckUpdateAsync(ServerInstance instance, JavaDataPack pack,
        IAddonProvider provider, CancellationToken ct = default)
    {
        var known = FindTracked(instance, pack);
        if (known == null && provider is ModrinthService modrinth && !pack.IsDirectory)
            known = await IdentifyByHashAsync(instance, pack, modrinth, ct);
        if (known == null || known.Provider != provider.Name) throw new InvalidOperationException("No verified provider source for this pack.");
        var version = await provider.GetLatestVersionAsync(known.Project, instance.EngineVersion, new[] { "datapack" });
        if (version == null || version.ProjectId != known.Project || version.ReleaseType != "release" ||
            (instance.EngineVersion != "*" && !string.IsNullOrWhiteSpace(instance.EngineVersion) && !version.GameVersions.Contains(instance.EngineVersion)))
            throw new InvalidDataException("No compatible stable release found.");
        return (known, version);
    }

    private static async Task<ManagedDataPack?> IdentifyByHashAsync(ServerInstance instance, JavaDataPack pack, ModrinthService provider, CancellationToken ct)
    {
        string world = JavaDataPackLibrary.World(instance), path = JavaDataPackLibrary.Target(world,pack.Enabled ? "datapacks" : "datapacks.disabled",pack.Name);
        string sha1;
        await using (var stream = File.OpenRead(path)) sha1 = Convert.ToHexString(await SHA1.HashDataAsync(stream, ct)).ToLowerInvariant();
        var matches = await provider.GetVersionsByHashesAsync(new[] { sha1 });
        if (!matches.TryGetValue(sha1, out var match) || !match.Loaders.Contains("datapack") ||
            !match.Files.Any(f => f.Hashes.TryGetValue("sha1",out var h) && h.Equals(sha1,StringComparison.OrdinalIgnoreCase))) return null;
        var record = new ManagedDataPack("Modrinth", match.ProjectId, match.Id, pack.Name, sha1, "sha1");
        using var gate = await new InstanceOperationCoordinator().AcquireAsync(instance.Path, true, ct);
        if (!await MatchesAsync(path, sha1, "sha1", ct)) throw new IOException("Pack changed during identification.");
        string registry = Path.Combine(world,Provenance);
        if (new FileInfo(registry).LinkTarget != null) throw new IOException("Linked pack registry.");
        var known = File.Exists(registry) ? JsonSerializer.Deserialize<List<ManagedDataPack>>(await File.ReadAllTextAsync(registry,ct))
            ?? throw new InvalidDataException("Invalid pack registry.") : new();
        if (known.Any(r => r.Project == match.ProjectId && r.Provider == "Modrinth" && r.FileName != pack.Name))
            throw new IOException("This Modrinth project is already registered to another file.");
        known.RemoveAll(r => r.FileName == pack.Name);
        known.Add(record);
        await FileUtils.AtomicWriteAllTextAsync(registry,JsonSerializer.Serialize(known));
        return record;
    }

    internal static async Task<bool> MatchesAsync(string path,string expected,string algorithm,CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        using HashAlgorithm hash = algorithm.Replace("-","").ToUpperInvariant() switch {
            "SHA1" => SHA1.Create(), "SHA256" => SHA256.Create(), "SHA512" => SHA512.Create(),
            _ => throw new InvalidDataException("Unsupported pack checksum.") };
        return Convert.ToHexString(await hash.ComputeHashAsync(stream,ct)).Equals(expected,StringComparison.OrdinalIgnoreCase);
    }

}
