using System.Net;
using PocketMC.Core.Models;
using PocketMC.RemoteControl.Tunnels;
namespace PocketMC.App.Services;

/// <summary>A short-lived view of the already-loaded dashboard routes, never a new provider request.
/// Only an unambiguous, enabled game route from the current linked agent may be advertised.</summary>
public sealed class RecentGameRoutes
{
    private sealed record Snapshot(string AgentId,DateTimeOffset At,TunnelData[] Tunnels);
    private volatile Snapshot? _current;
    public void Replace(string? agent,IEnumerable<TunnelData> routes,IReadOnlyCollection<string> localIps)
    {
        if(string.IsNullOrWhiteSpace(agent)){_current=null;return;}
        var safe=routes.Where(t=>t.IsEnabled&&t.HasAgentOrigin&&t.AgentId==agent&&
            (t.LocalIp=="localhost" || IPAddress.TryParse(t.LocalIp,out var ip) && (IPAddress.IsLoopback(ip)||localIps.Contains(t.LocalIp!))) &&
            !string.IsNullOrWhiteSpace(t.PublicAddress)).ToArray();
        _current=new(agent,DateTimeOffset.UtcNow,safe);
    }
    public TunnelData? Find(string? agent,int port,string type)
    {
        var snap=_current;
        if(snap==null||snap.AgentId!=agent||DateTimeOffset.UtcNow-snap.At>TimeSpan.FromMinutes(2))return null;
        var candidates=snap.Tunnels.Where(t=>t.Port==port && t.TunnelType==type).Take(2).ToArray();
        return candidates.Length==1?candidates[0]:null;
    }
    public string? GameAddress(string? agent,ServerInstance instance)
    {
        bool bedrock=instance.EngineType is EngineType.Bedrock or EngineType.PocketMine;
        return Find(agent,instance.ServerPort??(bedrock?19132:25565),bedrock?"minecraft-bedrock":"minecraft-java")?.PublicAddress;
    }
}
