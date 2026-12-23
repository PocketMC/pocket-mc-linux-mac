using System.Text.Json;
using System.Text.Json.Nodes;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
namespace PocketMC.Infrastructure.Services;

public static class OfflinePlayerBanStore
{
    public static async Task ChangeAsync(ServerInstance instance, string name, string? reason, bool add, IPlayerIdentityResolver? resolver)
    {
        if (!CommandFormatter.IsValidPlayerName(name, instance.EngineType.ToString())) throw new ArgumentException("Invalid player name.");
        if (instance.EngineType == EngineType.PocketMine)
        {
            var path = Path.Combine(instance.Path,"banned-players.txt");
            var lines = File.Exists(path) ? (await File.ReadAllLinesAsync(path)).ToList() : new List<string>();
            lines.RemoveAll(l=>l.Split('|')[0].Trim().Equals(name,StringComparison.OrdinalIgnoreCase));
            if (add) lines.Add($"{name}|{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} +0000|PocketMC|Forever|{CommandFormatter.SanitizeReason(reason).Replace('|',' ')}");
            await FileUtils.AtomicWriteAllTextAsync(path,string.Join(Environment.NewLine,lines)+Environment.NewLine);
            return;
        }
        var file=Path.Combine(instance.Path,"banned-players.json");
        var array=File.Exists(file) ? JsonNode.Parse(await File.ReadAllTextAsync(file)) as JsonArray ?? throw new InvalidDataException("Invalid banned-players.json.") : new JsonArray();
        var old=array.OfType<JsonObject>().FirstOrDefault(p=>string.Equals(p["name"]?.ToString(),name,StringComparison.OrdinalIgnoreCase));
        if (add)
        {
            if (old!=null) return;
            if (resolver==null) throw new InvalidOperationException("Player profile lookup is unavailable.");
            string uuid=await resolver.ResolveInstanceUuidAsync(instance,name);
            array.Add(new JsonObject { ["uuid"]=uuid,["name"]=name,["created"]=$"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} +0000",["source"]="PocketMC",["expires"]="forever",["reason"]=CommandFormatter.SanitizeReason(reason) });
        }
        else if (old!=null) array.Remove(old);
        else return;
        await FileUtils.AtomicWriteAllTextAsync(file,array.ToJsonString(new JsonSerializerOptions {WriteIndented=true}));
    }
}
