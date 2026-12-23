using Microsoft.Extensions.Logging.Abstractions;
using PocketMC.App.Services;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
namespace PocketMC.Tests;
public sealed class DesktopDiscordPresenceTests
{
    private sealed class Rpc : IDiscordRpcService
    {
        public List<string> Calls { get; }=[];
        public void Initialize()=>Calls.Add("init");
        public void UpdatePresence()=>Calls.Add("idle");
        public void SetServerPresence(string name,string version,string loader,int players,bool online,DateTime? started=null, string? gameAddress=null)=>Calls.Add($"server:{name}:{players}");
        public void Shutdown()=>Calls.Add("off");
        public void Dispose(){}
    }
    [Fact] public async Task LegacyPreviewDefaultNeverActivatesDiscordWithoutAnExplicitNewOptIn()
    {
        var settings=new FakeSettingsService(); settings.Settings.EnableDiscordRpc=true;
        var instances=new FakeInstanceService(); var processes=new FakeProcessRunner();
        var players=new FakePlayerService(); var rpc=new Rpc();
        using var host=new DesktopDiscordPresence(settings,instances,processes,players,rpc,NullLogger<DesktopDiscordPresence>.Instance);
        await host.RefreshAsync(); Assert.Equal(new[]{"off"},rpc.Calls);
        settings.Settings.DiscordRpc.DesktopBroadcastOptIn=true;
        await host.RefreshAsync(); Assert.Equal(new[]{"off","init","idle"},rpc.Calls);
        instances.Instances.Add(new ServerInstance{Slug="test",Name="Test",EngineType=EngineType.Paper});
        processes.RunningInfo["test"]=(1,"Running");
        await host.RefreshAsync(); Assert.Contains("server:Test:0",rpc.Calls);
        settings.Settings.EnableDiscordRpc=false;
        await host.RefreshAsync(); Assert.Equal("off",rpc.Calls.Last());
    }
}
