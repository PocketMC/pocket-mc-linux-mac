using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using PocketMC.Core.Models;
using PocketMC.Core.Services;

namespace PocketMC.Infrastructure.Services;

// Keep the Windows resourcepack_manifest.json field names so disabled and tracked
// packs survive an exported instance being opened on a different desktop OS.
public sealed record JavaResourcePackProfile(string DownloadUrl,string Sha1Hash,string FileName,string DisplayName,
    string? Provider=null,string? ProjectId=null,string? VersionId=null,string? VersionName=null,string? MinecraftVersion=null,
    string? IconUrl=null,bool IsEnabled=true)
{
    internal const string Manifest="resourcepack_manifest.json";
    private static readonly JsonSerializerOptions Options=new(){PropertyNameCaseInsensitive=true,WriteIndented=true};

    public static JavaResourcePackProfile? Read(string root,string? url,string? sha1)
    {
        string active=ServerResourcePackProperties.ReadUrl(url);
        string path=Guard(root,Manifest);
        var current=File.Exists(path)? JsonSerializer.Deserialize<JavaResourcePackProfile>(File.ReadAllText(path),Options):null;
        if (active.Length==0) return current is { IsEnabled:false } ? current : null;
        if (current!=null && active==current.DownloadUrl) return current with { IsEnabled=true,Sha1Hash=string.IsNullOrEmpty(sha1)?current.Sha1Hash:sha1 };
        var name=Uri.TryCreate(active,UriKind.Absolute,out var uri)? Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath)) : "Custom URL";
        string[] parts=uri?.AbsolutePath.Split('/',StringSplitOptions.RemoveEmptyEntries) ?? [];
        if(uri?.Host=="cdn.modrinth.com" && parts is ["data",var id,"versions",var version,_])
            return new(active,sha1??"",name,name,"Modrinth",id,version);
        return new(active,sha1??"",name,name);
    }

    public static JavaResourcePackProfile FromVersion(MarketplaceVersion v,string provider,string mc)
    {
        if (v.ReleaseType!="release" || !v.FileName.EndsWith(".zip",StringComparison.OrdinalIgnoreCase) ||
            (mc!="" && mc!="*" && !v.GameVersions.Contains(mc)) || string.IsNullOrWhiteSpace(v.ProjectId) || string.IsNullOrWhiteSpace(v.Id) ||
            !Uri.TryCreate(v.DownloadUrl,UriKind.Absolute,out var uri) || uri.Scheme!="https" || string.IsNullOrWhiteSpace(v.Sha1Hash) ||
            !ServerResourcePackProperties.TryApply(new Dictionary<string,string>(),v.DownloadUrl,v.Sha1Hash,false,out _))
            throw new InvalidDataException("No compatible stable resource pack with an exact URL and SHA-1.");
        return new(v.DownloadUrl,v.Sha1Hash.ToLowerInvariant(),v.FileName,v.ProjectTitle,provider,v.ProjectId,v.Id,v.Name,mc,v.IconUrl);
    }

    public static async Task<JavaResourcePackProfile> LookupFileAsync(string local,string mc,ModrinthService provider,CancellationToken ct=default)
    {
        using(var zip=ZipFile.OpenRead(local))
        {
            LocalWorldArchive.CheckZip(zip);
            if(zip.GetEntry("pack.mcmeta")==null || !zip.Entries.Any(e=>e.FullName.StartsWith("assets/") && e.Name.Length>0))
                throw new InvalidDataException("Select a Java client resource-pack ZIP with pack.mcmeta and assets/ at its root.");
        }
        await using var stream=File.OpenRead(local);
        var digest=Convert.ToHexString(await SHA1.HashDataAsync(stream,ct)).ToLowerInvariant();
        var matches=await provider.GetVersionsByHashesAsync(new[]{digest});
        if(!matches.TryGetValue(digest,out var v)) throw new InvalidOperationException("This local ZIP has no matching public Modrinth download. Enter your own direct HTTPS download URL in Advanced; a local file cannot be sent to players.");
        var f=v.Files.FirstOrDefault(file=>file.Hashes.TryGetValue("sha1",out var h) && h.Equals(digest,StringComparison.OrdinalIgnoreCase));
        var info=await provider.GetProjectInfoAsync(v.ProjectId);
        if(f==null || info?.ProjectType!="resourcepack") throw new InvalidDataException("No verified public resource pack matches this ZIP.");
        return FromVersion(new MarketplaceVersion{ Id=v.Id,ProjectId=v.ProjectId,ProjectTitle=info.Title,IconUrl=info.IconUrl,Name=v.Name,
            FileName=f.FileName,DownloadUrl=f.Url,Sha1Hash=digest,GameVersions=v.GameVersions,ReleaseType=v.VersionType },"Modrinth",mc);
    }

    public async Task<JavaResourcePackProfile> CheckUpdateAsync(IAddonProvider provider,string mc)
    {
        if(string.IsNullOrWhiteSpace(ProjectId)||provider.Name!=Provider) throw new InvalidOperationException("This is a custom resource URL, not a tracked marketplace project.");
        var info=await provider.GetProjectInfoAsync(ProjectId);
        var version=info?.ProjectType!="resourcepack"?null:provider is ModrinthService mr?await mr.FindResourcePackAsync(ProjectId,mc):await provider.GetLatestVersionAsync(ProjectId,mc,"");
        if(version==null || version.ProjectId!=ProjectId) throw new InvalidOperationException("No compatible resource pack release found.");
        return FromVersion(version,provider.Name,mc) with { IsEnabled=IsEnabled };
    }

    public static async Task SaveWithPropertiesAsync(ServerInstance server, IEnumerable<string> lines, JavaResourcePackProfile? draft,
        string? finalUrl,string? sha1,CancellationToken ct=default)
    {
        string active=ServerResourcePackProperties.ReadUrl(finalUrl);
        // A manually edited URL invalidates the old provider attribution.
        if(active.Length!=0 && (draft==null || active!=draft.DownloadUrl)) draft=Read(server.Path,active,sha1);
        else if(active.Length==0 && draft is { IsEnabled:true }) draft=null;
        else if(draft != null && active.Length!=0) draft=draft with{ Sha1Hash=sha1??"",IsEnabled=true };
        using var gate=await new InstanceOperationCoordinator().AcquireAsync(server.Path,cancellationToken:ct);
        string manifest=Guard(server.Path,Manifest); _=Guard(server.Path,"server.properties");
        string staging=Path.Combine(server.Path,".pocketmc-resource-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(staging);
        try
        {
            var staged=Path.Combine(staging,"server.properties");
            await File.WriteAllLinesAsync(staged,lines,ct);
            var plan=new List<InstanceFileTransaction.Replacement>{new(staged,"server.properties")};
            if(draft!=null)
            {
                var file=Path.Combine(staging,Manifest); await File.WriteAllTextAsync(file,JsonSerializer.Serialize(draft,Options),ct);
                plan.Add(new(file,Manifest));
            }
            else if(File.Exists(manifest)) plan.Add(new(null,Manifest));
            InstanceFileTransaction.Commit(server.Path,plan,ct);
        }
        finally{if(Directory.Exists(staging)) Directory.Delete(staging,true);}
    }
    private static string Guard(string root,string name)
    {
        string path=Path.Combine(root,name);
        if(new DirectoryInfo(root).LinkTarget!=null || new FileInfo(path).LinkTarget!=null) throw new InvalidDataException("Linked resource pack properties or manifest are not supported.");
        return path;
    }
}
