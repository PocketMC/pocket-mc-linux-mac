using System.Text.Json;
using System.Text.Json.Nodes;
using PocketMC.Core.Models;

namespace PocketMC.Infrastructure.Services;

// Windows uses a server-level manifest. Resolve it only against files in the
// currently selected world. The world-level records keep per-world provenance.
internal static class PackProvenance
{
    internal const string Local = ".pocketmc-datapack-sources.json", Windows = "datapack_manifest.json";
    internal static List<ManagedDataPack> Read(ServerInstance server,string world)
    {
        var path=Guard(world,Local);
        var known=File.Exists(path)?JsonSerializer.Deserialize<List<ManagedDataPack>>(File.ReadAllText(path))
            ?? throw new InvalidDataException("Invalid world pack registry."):new();
        foreach(var node in ReadWindows(server)["Entries"]!.AsArray().OfType<JsonObject>())
        {
            string? Val(string name)=>node[name]?.GetValue<string>();
            string? name=Val("FileName"),provider=Val("Provider"),project=Val("ProjectId"),version=Val("VersionId"),hash=Val("FileHash"),algorithm=Val("FileHashType");
            if(new[]{name,provider,project,version,hash,algorithm}.Any(string.IsNullOrWhiteSpace) ||
                known.Any(r=>r.FileName==name || (r.Provider==provider && r.Project==project))) continue;
            if(File.Exists(JavaDataPackLibrary.Target(world,"datapacks",name!)) || File.Exists(JavaDataPackLibrary.Target(world,"datapacks.disabled",name!)))
                known.Add(new(provider!,project!,version!,name!,hash!,algorithm!));
        }
        return known;
    }
    internal static async Task StageAsync(ServerInstance server,string world,string staging,List<ManagedDataPack> entries,
        IReadOnlyCollection<ManagedDataPack> changed,IReadOnlyCollection<ManagedDataPack> removed,List<InstanceFileTransaction.Replacement> plan,CancellationToken ct)
    {
        var document=ReadWindows(server);
        var arr=document["Entries"]!.AsArray();
        foreach(var r in removed.Concat(changed))
            for(int i=arr.Count-1;i>=0;i--)
                if(arr[i]?["Provider"]?.GetValue<string>()==r.Provider && arr[i]?["ProjectId"]?.GetValue<string>()==r.Project &&
                   (changed.Contains(r) || arr[i]?["FileName"]?.GetValue<string>()==r.FileName))
                    arr.RemoveAt(i);
        foreach(var r in changed)
            arr.Add(new JsonObject{["Provider"]=r.Provider,["ProjectId"]=r.Project,["VersionId"]=r.Version,["FileName"]=r.FileName,
                ["FileHash"]=r.Hash,["FileHashType"]=r.HashType,["MinecraftVersion"]=server.EngineVersion,["Loader"]="datapack",["InstalledAt"]=DateTime.UtcNow});
        string local=Path.Combine(staging,"new-world-pack-sources"),win=Path.Combine(staging,"new-windows-pack-sources");
        await File.WriteAllTextAsync(local,JsonSerializer.Serialize(entries),ct);await File.WriteAllTextAsync(win,document.ToJsonString(),ct);
        plan.Add(new(local,Path.Combine(Path.GetRelativePath(server.Path,world),Local)));plan.Add(new(win,Windows));
    }
    internal static async Task RemoveAsync(ServerInstance server,string world, string file,string target,CancellationToken ct)
    {
        var entries=Read(server,world);var removed=entries.Where(e=>e.FileName==file).ToArray();
        if(!Directory.Exists(target)&&!File.Exists(target)) throw new FileNotFoundException("Pack is no longer installed.",file);
        var plan=new List<InstanceFileTransaction.Replacement>{new(null,Path.GetRelativePath(server.Path,target))};
        string staging=Path.Combine(server.Path,".pack-remove-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(staging);
        try
        {
            if(removed.Length>0)
            {
                entries.RemoveAll(r=>removed.Contains(r));
                await StageAsync(server,world,staging,entries,Array.Empty<ManagedDataPack>(),removed,plan,ct);
            }
            InstanceFileTransaction.Commit(server.Path,plan,ct);
        }
        finally{Directory.Delete(staging,true);}
    }
    private static JsonObject ReadWindows(ServerInstance server)
    {
        string path=Guard(server.Path,Windows);
        var obj=File.Exists(path)?JsonNode.Parse(File.ReadAllText(path)) as JsonObject:new JsonObject{["Entries"]=new JsonArray()};
        if(obj?["Entries"] is not JsonArray) throw new InvalidDataException("Invalid Windows data-pack manifest; nothing was overwritten.");
        return obj;
    }
    private static string Guard(string root,string filename)
    {
        string path=Path.Combine(root,filename); if(new FileInfo(path).LinkTarget!=null || new DirectoryInfo(root).LinkTarget!=null)
            throw new InvalidDataException("Linked data pack registry.");return path;
    }
}
