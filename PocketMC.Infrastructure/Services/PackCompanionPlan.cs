using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using PocketMC.Core.Models;

namespace PocketMC.Infrastructure.Services;

public enum PackComponent { DataPack, ResourcePack, Mod, Plugin }
public sealed record PackCompanion(PackComponent Kind, string Name, string Filename);

internal sealed class PackCompanionPlan
{
    internal const string Manifest = "addon_manifest.json";
    private readonly ServerInstance server;
    private readonly string provider, staging;
    private readonly DownloaderService downloader;
    private readonly AddonManifest installed;
    private bool manifestChanged;
    private string? resourceAddress;
    internal IReadOnlyList<AddonManifestEntry> Installed => installed.Entries;
    internal PackCompanionPlan(ServerInstance server,string provider,string staging,DownloaderService downloader)
    {
        this.server=server; this.provider=provider; this.staging=staging; this.downloader=downloader;
        string path = Guard(server.Path,Manifest);
        installed = File.Exists(path) ? JsonSerializer.Deserialize<AddonManifest>(File.ReadAllText(path))
            ?? throw new InvalidDataException("Invalid add-on manifest; no files changed.") : new();
    }

    internal async Task<bool> StageAsync(PackComponent kind, MarketplaceVersion file, List<InstanceFileTransaction.Replacement> changes,
        CancellationToken ct)
    {
        string dir = kind switch { PackComponent.Plugin => "plugins", PackComponent.Mod => "mods", _ => "" };
        if (kind != PackComponent.ResourcePack)
        {
            string targetDir = Guard(server.Path,dir), target = Guard(targetDir,file.FileName);
            var tracked = installed.Entries.FirstOrDefault(e => e.Provider == provider && e.ProjectId == file.ProjectId);
            if (tracked != null && tracked.VersionId == file.Id && tracked.FileName == file.FileName && File.Exists(target) &&
                await JavaDataPackMarketplace.MatchesAsync(target,file.Hash!,file.HashType!,ct)) return false;
            if ((tracked != null && (File.Exists(Guard(targetDir,tracked.FileName)) || File.Exists(Guard(targetDir,tracked.FileName + ".disabled")))) ||
                File.Exists(target) || Directory.Exists(target) || File.Exists(Guard(targetDir,file.FileName + ".disabled")))
                throw new IOException($"Existing {dir}/{file.FileName} is not the required version. Resolve it in Add-ons before continuing.");
            var temp = Path.Combine(staging,Guid.NewGuid().ToString("N") + ".jar");
            await downloader.DownloadFileAsync(file.DownloadUrl,temp,file.Hash,file.HashType,cancellationToken:ct);
            using (var archive = ZipFile.OpenRead(temp))
            {
                LocalWorldArchive.CheckZip(archive);
                string[] markers = kind == PackComponent.Plugin ? ["plugin.yml","paper-plugin.yml"] : server.EngineType switch {
                    EngineType.Fabric => ["fabric.mod.json"], EngineType.Forge => ["META-INF/mods.toml","mcmod.info"],
                    EngineType.NeoForge => ["META-INF/neoforge.mods.toml","META-INF/mods.toml"], _ => [] };
                if (!markers.Any(m => archive.GetEntry(m) != null) || MarketplaceArchiveInspector.IsClientOnlyAddon(temp))
                    throw new InvalidDataException($"Companion {kind} {file.FileName} is not compatible with this server.");
            }
            changes.Add(new(temp,Path.Combine(dir,file.FileName)));
            installed.Entries.RemoveAll(e => e.Provider==provider && e.ProjectId==file.ProjectId);
            installed.Entries.Add(new(){Provider=provider,ProjectId=file.ProjectId,ProjectTitle=file.ProjectTitle,VersionId=file.Id,FileName=file.FileName,
                DisplayName=file.Name,FileHash=file.Hash,FileHashType=file.HashType,DownloadUrl=file.DownloadUrl,Loader=file.SelectedLoader,
                MinecraftVersion=server.EngineVersion,InstalledAt=DateTime.UtcNow,IconUrl=file.IconUrl});
            manifestChanged = true;
            return true;
        }

        if (resourceAddress != null && resourceAddress != file.DownloadUrl)
            throw new InvalidDataException("Minecraft supports one server resource-pack URL. Two required companion packs conflict.");
        if (resourceAddress == file.DownloadUrl) return false;
        resourceAddress = file.DownloadUrl;
        string props = Guard(server.Path,"server.properties");
        string[] lines = File.Exists(props) ? await File.ReadAllLinesAsync(props,ct) : [];
        var values = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines)
        {
            string[] pair = line.Split('=',2);
            if (pair.Length == 2) values[pair[0].Trim()]=pair[1].Trim();
        }
        string prior = ServerResourcePackProperties.ReadUrl(values.GetValueOrDefault("resource-pack"));
        if (!string.IsNullOrEmpty(prior) && prior != file.DownloadUrl)
            throw new IOException("Another client resource pack is configured. Review it in Advanced before replacing it.");
        if (file.Sha1Hash == null || !ServerResourcePackProperties.TryApply(values,file.DownloadUrl,file.Sha1Hash,true,out _))
            throw new InvalidDataException("Resource pack is missing its verified URL or client checksum.");
        var tempZip=Path.Combine(staging,Guid.NewGuid().ToString("N")+".zip");
        await downloader.DownloadFileAsync(file.DownloadUrl,tempZip,file.Hash,file.HashType,cancellationToken:ct);
        if (!await JavaDataPackMarketplace.MatchesAsync(tempZip,file.Sha1Hash,"SHA1",ct)) throw new InvalidDataException("Companion resource pack checksum mismatch.");
        using(var archive=ZipFile.OpenRead(tempZip))
        {
            LocalWorldArchive.CheckZip(archive);
            if (archive.GetEntry("pack.mcmeta")==null || !archive.Entries.Any(e=>e.FullName.StartsWith("assets/")&&e.Name.Length>0))
                throw new InvalidDataException("Invalid client resource pack; no changes applied.");
        }
        var keys=new[]{"resource-pack","resource-pack-sha1","require-resource-pack"};
        var final=lines.Where(l=>!keys.Contains(l.Split('=',2)[0].Trim(),StringComparer.OrdinalIgnoreCase)).ToList();
        foreach(string key in keys) final.Add(key+"="+values[key]);
        if (lines.SequenceEqual(final)) return false;
        string stagedProps=Path.Combine(staging,"server-properties");
        await File.WriteAllLinesAsync(stagedProps,final,ct);
        changes.Add(new(stagedProps,"server.properties"));
        return true;
    }

    internal async Task FinishAsync(List<InstanceFileTransaction.Replacement> changes,CancellationToken ct)
    {
        if (!manifestChanged) return;
        string tmp=Path.Combine(staging,Manifest);
        await File.WriteAllTextAsync(tmp,JsonSerializer.Serialize(installed),ct);
        changes.Add(new(tmp,Manifest));
    }

    private static string Guard(string root,string name)
    {
        if (name != Path.GetFileName(name) || PathSafety.ContainsTraversal(name) || name.Contains('\\') || name.StartsWith('.'))
            throw new InvalidDataException("Invalid companion destination.");
        string path=Path.Combine(root,name);
        if (new FileInfo(root).LinkTarget!=null || new FileInfo(path).LinkTarget!=null || PathSafety.HasReparsePoint(path))
            throw new InvalidDataException("Linked companion destinations are not supported.");
        return path;
    }
}
