using PocketMC.Core.Models;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Services;
using PocketMC.RemoteControl.Tunnels;

namespace PocketMC.Tests;

public class PlayitConnectionEventsTests
{
    private sealed class Sink : INotificationService
    {
        public int Agents;
        public List<(int,string)> Tunnels = new();
        public void ShowAgentConnected() => Agents++;
        public void ShowTunnelCreated(int port,string addr) => Tunnels.Add((port,addr));
        public void ShowInformation(string t,string m) { }
        public void ShowServerOnline(string n,string v,string l) { }
        public void ShowSummaryComplete(string i,string n) { }
        public void ShowRemoteControlStarted() { }
    }
    [Fact]
    public void LaunchOrAllocationAloneDoesNotClaimConnectivityOrProvideAnAddress()
    {
        var dir=Directory.CreateTempSubdirectory(); var agent=Guid.NewGuid().ToString();
        try
        {
            var settings=new SettingsService(dir.FullName); var notify=new Sink();
            settings.Settings.PlayitPartnerConnection=new(){AgentId=agent,IsConfirmed=true,SecretKey="fixture"};
            var events=new PlayitConnectionEvents(settings,notify);
            events.StartDaemonRun(); events.ObserveDaemonLine("starting playit service");
            events.ObserveDaemonLine("playit connected; tunnels loaded agent_id="+Guid.NewGuid());
            Assert.False(events.AgentConfirmed); Assert.Equal(0,notify.Agents);
            string authenticated="INFO playitd::daemon: playit connected; tunnels loaded agent_id="+agent+" tunnel_count=2";
            events.ObserveDaemonLine(authenticated); events.ObserveDaemonLine(authenticated);
            Assert.True(events.AgentConfirmed); Assert.Equal(1,notify.Agents);
            var row=new TunnelData{Id="new",AgentId=agent,HasAgentOrigin=true,Port=25565,IsEnabled=true};
            events.RecordCreate(agent,"new","minecraft-java",25565,true);
            events.ObserveTunnels(agent,new[]{row}); Assert.Empty(notify.Tunnels);
            row.PublicAddress="fixture.example:2423"; row.IsEnabled=false;
            events.ObserveTunnels(agent,new[]{row}); Assert.Empty(notify.Tunnels);
            row.IsEnabled=true;
            events.ObserveTunnels(agent,new[]{row}); events.ObserveTunnels(agent,new[]{row});
            Assert.Equal((25565,"fixture.example:2423"),Assert.Single(notify.Tunnels));
            settings.Settings.EnableAgentConnectNotifications=false;
            events.StopDaemonRun(); Assert.False(events.AgentConfirmed); events.StartDaemonRun();
            events.ObserveDaemonLine(authenticated); Assert.Equal(1,notify.Agents);
        }
        finally { dir.Delete(true); }
    }
}
