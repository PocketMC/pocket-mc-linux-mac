using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using fNbt;
using PocketMC.Core.Models;

namespace PocketMC.Infrastructure.Services;

/// <summary>Reads game-owned Java player data and the Windows-compatible PocketMC Bedrock/PocketMine sidecar.</summary>
public sealed class PlayerGamemodeStore
{
    private static readonly SemaphoreSlim SidecarLock = new(1, 1);
    private readonly Dictionary<string, (DateTime Write, long Size, string? Mode)> _nbtCache = new();
    private const int MaxBytes = 4 * 1024 * 1024;
    private static bool Sidecar(EngineType engine) => engine is EngineType.Bedrock or EngineType.PocketMine;

    public async Task<Dictionary<string,string>> ReadAsync(ServerInstance instance,IReadOnlyList<string> names)
    {
        var found = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        if (names.Count == 0) return found;
        if (Sidecar(instance.EngineType))
        {
            var players = (await ReadObjectAsync(instance.Path,"player-data.json"))?["players"] as JsonObject;
            if (players == null) return found;
            foreach (var pair in players)
                if (names.Contains(pair.Key,StringComparer.OrdinalIgnoreCase) && pair.Value is JsonObject record &&
                    PlayerGamemodeLogParser.NormalizeGamemode(record["gamemode"]?.ToString()) is {} mode)
                    found[pair.Key]=mode;
            return found;
        }
        var ids = new Dictionary<string,Guid>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in new[]{"usercache.json","ops.json","whitelist.json","banned-players.json"})
        {
            string path=Path.Combine(instance.Path,file);
            if (!Readable(path)) continue;
            try {
                var rows=JsonNode.Parse(await File.ReadAllTextAsync(path)) as JsonArray;
                if (rows!=null) foreach(var row in rows.OfType<JsonObject>())
                    if(row["name"]?.ToString() is {} n && Guid.TryParse(row["uuid"]?.ToString(),out var id)) ids.TryAdd(n,id);
            } catch(JsonException) { /* Game may be replacing the file. Don't fabricate an identity. */ }
        }
        string props=Path.Combine(instance.Path,"server.properties");
        string[] lines=Readable(props)?await File.ReadAllLinesAsync(props):Array.Empty<string>();
        string level=Property(lines,"level-name")??"world";
        var folder=PathSafety.ValidateContainedPath(instance.Path,Path.Combine(level,"playerdata"));
        if(folder==null || !Directory.Exists(folder) || HasLinks(instance.Path,folder)) return found;
        foreach(var name in names)
        {
            if(!ids.TryGetValue(name,out var id)){
                if(!string.Equals(Property(lines,"online-mode"),"false",StringComparison.OrdinalIgnoreCase)) continue;
                id=Guid.Parse(PlayerService.GenerateOfflineUUID(name));
            }
            string path=Path.Combine(folder,id.ToString("D")+".dat");
            if(!Readable(path)) continue;
            var fi=new FileInfo(path);
            if(!_nbtCache.TryGetValue(path,out var cached) || fi.LastWriteTimeUtc!=cached.Write || fi.Length!=cached.Size)
            {
                cached=(fi.LastWriteTimeUtc,fi.Length,ReadNbtMode(path));
                if(_nbtCache.Count>512) _nbtCache.Clear();
                _nbtCache[path]=cached;
            }
            if(cached.Mode!=null) found[name]=cached.Mode;
        }
        return found;
    }

    // Only the process's confirmed output is saved. Never touch the game's .dat or the rest of the sidecar.
    public static async Task RememberAsync(ServerInstance instance,string name,string mode)
    {
        if(!Sidecar(instance.EngineType) || !CommandFormatter.IsValidPlayerName(name,instance.EngineType.ToString()) ||
            PlayerGamemodeLogParser.NormalizeGamemode(mode) is not {} normalized) return;
        await SidecarLock.WaitAsync();
        try {
            var path=Path.Combine(instance.Path,"player-data.json");
            if(new FileInfo(path).LinkTarget!=null) throw new IOException("Refusing to replace a linked player-data sidecar.");
            var root=await ReadObjectAsync(instance.Path,"player-data.json")??new JsonObject();
            var players=root["players"] as JsonObject;
            if(players==null) {
                if(root.ContainsKey("players")) throw new InvalidDataException("Unsupported player-data.json format.");
                players=new JsonObject(); root["players"]=players;
            }
            string key=players.Select(x=>x.Key).FirstOrDefault(k=>k.Equals(name,StringComparison.OrdinalIgnoreCase))??name;
            var record=players[key] as JsonObject;
            if(record==null) {
                if(players.ContainsKey(key)) throw new InvalidDataException("Unsupported player record.");
                record=new JsonObject(); players[key]=record;
            }
            record["gamemode"]=normalized; record["lastSeen"]=DateTime.UtcNow;
            await FileUtils.AtomicWriteAllTextAsync(path,root.ToJsonString(new JsonSerializerOptions{WriteIndented=true}));
        } finally { SidecarLock.Release(); }
    }
    static async Task<JsonObject?> ReadObjectAsync(string root,string file)
    {
        string path=Path.Combine(root,file);
        if(!File.Exists(path)) return null;
        if(!Readable(path)) throw new InvalidDataException("Unsupported player-data sidecar.");
        return JsonNode.Parse(await File.ReadAllTextAsync(path)) as JsonObject??throw new InvalidDataException("Unsupported player-data sidecar.");
    }
    static bool Readable(string path) => File.Exists(path) && new FileInfo(path) is { LinkTarget:null, Length: <=MaxBytes };
    static bool HasLinks(string root,string dir)
    {
        for(var i=new DirectoryInfo(dir);i!=null && i.FullName!=Path.GetFullPath(root);i=i.Parent)
            if(i.LinkTarget!=null) return true;
        return false;
    }
    static string? Property(string[] lines,string key) => lines.Select(l=>l.Trim().Split('=',2)).LastOrDefault(p=>p.Length==2 && p[0].Trim()==key)?[1].Trim();
    static string? ReadNbtMode(string path)
    {
        try {
            using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            int magic=file.ReadByte(); file.Position=0;
            using Stream? decompressor = magic switch {
                0x1f=>new GZipStream(file,CompressionMode.Decompress,true),
                0x78=>new ZLibStream(file,CompressionMode.Decompress,true),
                _=>null
            };
            using var raw=new MemoryStream(); var buf=new byte[8192]; int n;
            while((n=(decompressor??file).Read(buf))>0){ if(raw.Length+n>MaxBytes)return null; raw.Write(buf,0,n); }
            raw.Position=0;
            var reader=new NbtReader(raw);
            while(reader.ReadToFollowing())
                if(reader.Depth==2 && reader.TagName=="playerGameType" && reader.TagType==NbtTagType.Int)
                    return PlayerGamemodeLogParser.NormalizeGamemode(reader.ReadValueAs<int>().ToString());
            return null;
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException or NbtFormatException or InvalidDataException or ArgumentException or OverflowException){ return null; }
    }
}
