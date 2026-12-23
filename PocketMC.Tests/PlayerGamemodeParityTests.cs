using System.IO.Compression;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using PocketMC.App.ViewModels;
using PocketMC.Core.Models;
using PocketMC.Infrastructure.Services;
using Xunit;

namespace PocketMC.Tests;

public sealed class PlayerGamemodeParityTests : IDisposable
{
    readonly string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"))).FullName;
    public void Dispose()=>Directory.Delete(root,true);
    ServerInstance Instance(EngineType engine)=>new(){Name="Gamemode",Slug="gm",Path=root,EngineType=engine};

    [Fact]
    public async Task JavaReadsOnlyTheRootGamemodeFromCompressedPlayerDataInConfiguredWorld()
    {
        var instance=Instance(EngineType.VanillaJava); var id=Guid.NewGuid();
        await File.WriteAllTextAsync(Path.Combine(root,"usercache.json"),$$"""[{"name":"Alex","uuid":"{{id}}"}]""");
        await File.WriteAllTextAsync(Path.Combine(root,"server.properties"),"level-name=Real World");
        var folder=Directory.CreateDirectory(Path.Combine(root,"Real World","playerdata")).FullName;
        var path=Path.Combine(folder,id+".dat");
        // TAG_Compound root; nested inventory.playerGameType=survival; root playerGameType=spectator.
        var raw=new List<byte>{10,0,0,10,0,1,(byte)'x'};
        void GameType(byte v){ raw.AddRange(new byte[]{3,0,14}); raw.AddRange(System.Text.Encoding.ASCII.GetBytes("playerGameType")); raw.AddRange(new byte[]{0,0,0,v}); }
        GameType(0); raw.Add(0); GameType(3); raw.Add(0);
        await using(var fs=File.Create(path)) await using(var gzip=new GZipStream(fs,CompressionMode.Compress)) await gzip.WriteAsync(raw.ToArray());
        var before=await File.ReadAllBytesAsync(path); var store=new PlayerGamemodeStore();
        var modes=await store.ReadAsync(instance,new[]{"Alex","Missing"});
        Assert.Equal("spectator",modes["Alex"]); Assert.DoesNotContain("Missing",modes.Keys);
        Assert.Equal(before,await File.ReadAllBytesAsync(path));
        await File.WriteAllTextAsync(path,"unsupported or truncated save");
        Assert.Empty(await store.ReadAsync(instance,new[]{"Alex"}));
    }

    [Theory]
    [InlineData(EngineType.Bedrock)]
    [InlineData(EngineType.PocketMine)]
    public async Task SidecarRestoresConfirmedModeWithoutReplacingOtherPlayerFields(EngineType engine)
    {
        var instance=Instance(engine); var store=new PlayerGamemodeStore(); var file=Path.Combine(root,"player-data.json");
        await File.WriteAllTextAsync(file,"""{"format":1,"players":{"Player One":{"gamemode":"creative","keep":"untouched"},"Else":{"other":true}}}""");
        Assert.Equal("creative",(await store.ReadAsync(instance,new[]{"player one"}))["Player One"]);
        await PlayerGamemodeStore.RememberAsync(instance,"player one","adventure");
        var parsed=JsonNode.Parse(await File.ReadAllTextAsync(file))!;
        Assert.Equal("adventure",parsed["players"]!["Player One"]!["gamemode"]!.ToString());
        Assert.Equal("untouched",parsed["players"]!["Player One"]!["keep"]!.ToString());
        Assert.Equal(1,(int)parsed["format"]!); Assert.True((bool)parsed["players"]!["Else"]!["other"]!);
        await File.WriteAllTextAsync(file,"[]");
        await Assert.ThrowsAsync<InvalidDataException>(()=>PlayerGamemodeStore.RememberAsync(instance,"Alex","creative"));
        Assert.Equal("[]",await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task ImportedWindowsAndLegacyLinuxBansAreBothEnforcedAndCanBePardoned()
    {
        string windows=Path.Combine(root,"bedrock-bans.json"), old=Path.Combine(root,"pocketmc-bans.json");
        await File.WriteAllTextAsync(windows,"""[{"name":"First","xuid":"111","reason":"previous Windows ban","preserve":7}]""");
        await File.WriteAllTextAsync(old,"""[{"name":"Second","xuid":"222","reason":"previous Linux ban"}]""");
        var bans=new BanSidecarService();
        Assert.Equal(2,(await bans.GetBannedPlayersAsync(root)).Count);
        Assert.Equal("kick \"Renamed\" previous Windows ban",await bans.GetReconnectKickAsync(root,"Player connected: Renamed, xuid: 111"));
        Assert.Equal("kick \"Second\" previous Linux ban",await bans.GetReconnectKickAsync(root,"Player connected: Second, xuid: 222"));
        await bans.RemoveBanAsync(root,"Second");
        Assert.Null(await bans.GetReconnectKickAsync(root,"Player connected: Second, xuid: 222"));
        Assert.Equal(7,(int)JsonNode.Parse(await File.ReadAllTextAsync(windows))![0]!["preserve"]!);
    }

    [Fact]
    public async Task PlayerCardConfirmsOnlyServerOutputNotStdinOrOtherServers()
    {
        var instance=Instance(EngineType.Bedrock);
        var players=new FakePlayerService2(); players.Online.Add("Alex");
        var runner=new FakeProcessRunner();runner.RunningInfo[instance.Slug]=(1,"Online");
        var logs=new FakeConsoleLogService(); using var vm=new PlayerManagementViewModel(new FakeInstanceService(),players,runner,null,logs);
        vm.Initialize(instance); await vm.LoadListsAsync(); Dispatcher.UIThread.RunJobs();
        var card=Assert.Single(vm.OnlinePlayerCards); Assert.Equal("",card.ConfirmedGameMode);
        var task=card.ChangeGamemodeAsync("creative");
        Assert.False(task.IsCompleted); Assert.Equal("",card.ConfirmedGameMode);
        logs.WriteLog("different","Game mode of Alex has been updated to Creative Mode");
        logs.WriteLog("gm","Alex issued server command: /gamemode creative"); Assert.False(task.IsCompleted);
        logs.WriteLog("gm","Game mode of Alex has been updated to Creative Mode");
        await task.WaitAsync(TimeSpan.FromSeconds(2)); Dispatcher.UIThread.RunJobs();
        Assert.Equal("creative",card.ConfirmedGameMode);
        await card.ChangeGamemodeAsync("spectator");
        Assert.Equal("creative",card.ConfirmedGameMode); Assert.Contains("did not confirm",vm.ActionError);
    }
}
