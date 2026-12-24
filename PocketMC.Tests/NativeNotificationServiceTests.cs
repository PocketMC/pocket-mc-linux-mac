using Microsoft.Extensions.Logging.Abstractions;
using PocketMC.App.Services;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using PocketMC.Platform.Notifications;
namespace PocketMC.Tests;
public class NativeNotificationServiceTests
{
    [Theory][InlineData(false)][InlineData(true)] public void DynamicServerTextIsPassedAsData(bool mac)
    {
        string title="Server \"Café ☕\"",message="Running\non port 25565";
        var psi=NativeNotificationService.BuildCommand(mac,title,message,"/data/my icon.png");
        Assert.False(psi.UseShellExecute);
        Assert.Equal(new[]{"--",title,message},psi.ArgumentList.TakeLast(3));
        if(mac){Assert.Contains("display notification",psi.ArgumentList[1]);Assert.DoesNotContain(title,psi.ArgumentList[1]);}
        else Assert.Contains("/data/my icon.png",psi.ArgumentList);
    }
    [Theory]
    [InlineData("[12:00:00] [Server thread/INFO]: Done (0.62s)! For help, type \"help\"",true)]
    [InlineData("[2026-12-23 07:20:00 INFO] Server started.",true)]
    [InlineData("[server/INFO]: <Player> Server started.",false)]
    [InlineData("Starting minecraft server",false)]
    public void RecognizesEngineNotChatOrProcessStartup(string input,bool ready)=>Assert.Equal(ready,DesktopServerNotifications.IsEngineReadyBanner(input));
    private sealed class Sink:INotificationService
    {
        public List<string> Servers {get;}=[];
        public void ShowServerOnline(string name,string version,string loader)=>Servers.Add(name);
        public void ShowInformation(string title,string message){}
        public void ShowSummaryComplete(string id,string name){}
        public void ShowAgentConnected(){} public void ShowTunnelCreated(int port,string address){} public void ShowRemoteControlStarted(){}
    }
    [Fact] public async Task ARealTrackedReadySessionNotifiesOnceAndRespectsThePreference()
    {
        var s=new FakeSettingsService();var i=new FakeInstanceService();var p=new FakeProcessRunner();var sink=new Sink();
        i.Instances.Add(new ServerInstance{Slug="one",Name="My server"}); p.RunningInfo["one"]=(12,"Running");
        var host=new DesktopServerNotifications(s,i,p,new FakeConsoleLogService(),sink,NullLogger<DesktopServerNotifications>.Instance);
        await host.StartAsync(default);await host.NotifyOnceAsync("one");await host.NotifyOnceAsync("one");
        Assert.Equal(new[]{"My server"},sink.Servers);await host.StopAsync(default);
        s.Settings.EnableServerOnlineNotifications=false;await host.StartAsync(default);await host.NotifyOnceAsync("one");
        Assert.Single(sink.Servers);await host.StopAsync(default);
    }
}
