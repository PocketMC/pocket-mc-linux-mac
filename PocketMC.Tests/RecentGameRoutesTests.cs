using PocketMC.App.Services;
using PocketMC.Core.Models;
using PocketMC.Platform.Integrations;
using PocketMC.RemoteControl.Tunnels;
namespace PocketMC.Tests;
public sealed class RecentGameRoutesTests
{
    [Fact] public void DiscordAddressIsExplicitAndCannotFallBackToUnrelatedPairedRouteOrLan()
    {
        var routes=new RecentGameRoutes();var inst=new ServerInstance{EngineType=EngineType.Paper,ServerPort=25565};
        TunnelData Route(string agent,string address,string type="minecraft-java")=>new() {
            AgentId=agent,HasAgentOrigin=true,LocalIp="127.0.0.1",TunnelType=type,IsEnabled=true,Port=25565,PublicAddress=address };
        var r=Route("ours","my-server.example:2020");routes.Replace("ours",[r,Route("other","other.example"),Route("ours","web.example","https")],[]);
        string? addr=routes.GameAddress("ours",inst);
        Assert.Equal("my-server.example:2020",addr);Assert.Null(routes.GameAddress("other",inst));
        var options=new DiscordRpcSettings{ShowServerName=false,ShowServerAddress=false};
        Assert.DoesNotContain("my-server.example",DiscordRpcService.BuildServerPresence("private","1.21","Paper",2,true,options,gameAddress:addr).State);
        options.ShowServerAddress=true;
        Assert.Contains("my-server.example:2020",DiscordRpcService.BuildServerPresence("private","1.21","Paper",2,true,options,gameAddress:addr).State);
        routes.Replace("ours",[r,Route("ours","duplicate.example")],[]);Assert.Null(routes.GameAddress("ours",inst));
        routes.Replace(null,[],[]);Assert.Null(routes.GameAddress("ours",inst));
    }
}
