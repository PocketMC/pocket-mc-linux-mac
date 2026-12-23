using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PocketMC.Core.Models;
using PocketMC.RemoteControl.Tunnels;
using Xunit;

namespace PocketMC.Tests;

public class PlayitDashboardLinkTests
{
    [Fact]
    public async Task PremiumRouteStartsDisabledVerifiesPublicAddressAndStopsOnlyDedicatedMapping()
    {
        var (settings, upstream, link) = Make();
        var result = await link.StartAsync(default);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("https://dashboard.example.org", result.PublicUrl);
        Assert.True(upstream.Enabled);
        Assert.True(settings.Settings.RemoteControl.PlayitDashboardMayBeActive);
        Assert.Equal("dedicated", settings.Settings.RemoteControl.PlayitTunnelId);
        Assert.Equal("127.0.0.1", upstream.LocalIp);
        Assert.Equal(settings.Settings.RemoteControl.Port, upstream.Port);
        await link.StopAsync(default);
        Assert.False(upstream.Enabled);
        Assert.False(link.Status.IsRunning);
        Assert.False(settings.Settings.RemoteControl.PlayitDashboardMayBeActive);
        Assert.Equal(1, upstream.Created);
        Assert.DoesNotContain("game", upstream.ModifiedIds);
        Assert.DoesNotContain("foreign", upstream.ModifiedIds);
        Assert.True((await link.StartAsync(default)).Success);
        Assert.Equal(1, upstream.Created);
    }

    [Fact]
    public async Task PremiumDenialHasHelpfulMessageButNoMutationOrAuthenticationDowngrade()
    {
        var (settings, upstream, link) = Make();
        upstream.PremiumAllowed = false;
        Assert.Contains("Premium", (await link.StartAsync(default)).ErrorMessage);
        Assert.False(settings.Settings.RemoteControl.PlayitDashboardMayBeActive);
        Assert.Empty(upstream.ModifiedIds);
        Assert.True(settings.Settings.RemoteControl.RequireAuthentication);
    }

    [Fact]
    public async Task AfterFailedDisconnectRetainsGuardAndCanRetryWithoutTouchingOtherAgent()
    {
        var (settings, upstream, link) = Make();
        Assert.True((await link.StartAsync(default)).Success);
        upstream.Offline = true;
        await link.StopAsync(default);
        Assert.True(link.NeedsCleanup);
        Assert.NotNull(link.Status.ErrorMessage);
        upstream.Offline = false;
        await link.StopAsync(default);
        Assert.False(link.NeedsCleanup);
        settings.Settings.RemoteControl.PlayitTunnelId = "foreign";
        Assert.False((await link.StartAsync(default)).Success);
        Assert.DoesNotContain("foreign", upstream.ModifiedIds);
    }

    private static (TunnelAndNewsParityTests.TempSettingsService Settings, MockPlayit Upstream, PlayitDashboardLink Link) Make()
    {
        var settings = new TunnelAndNewsParityTests.TempSettingsService(Path.GetTempPath());
        settings.Settings.PlayitPartnerConnection = new() { IsConfirmed = true, SecretKey = "synthetic", AgentId = "this-agent" };
        settings.Settings.RemoteControl = new() { Enabled = true, AccessMode = RemoteAccessMode.PlayitHttpsTunnel, RequireAuthentication = true, PasswordHash = "set", Port = 43212 };
        var upstream = new MockPlayit();
        var api = new PlayitApiClient(settings, new HttpClient(upstream));
        return (settings, upstream, new PlayitDashboardLink(api, settings));
    }

    internal sealed class MockPlayit : HttpMessageHandler
    {
        public bool Offline;
        public bool PremiumAllowed = true;
        public bool Enabled;
        public int Created;
        public int Port;
        public string LocalIp = "127.0.0.1";
        public List<string> ModifiedIds = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Offline) return new(HttpStatusCode.ServiceUnavailable);
            Assert.Equal("api.playit.gg", request.RequestUri!.Host);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var json = body.RootElement;
            switch (request.RequestUri.AbsolutePath)
            {
                case "/v1/tunnels/list":
                    var rows = new List<object> { Row("game", "game", "minecraft-java", "this-agent", true), Row("foreign", "pocketmc-remote-control", "https", "other-agent", true) };
                    if (Created > 0) rows.Add(Row("dedicated", "pocketmc-remote-control", "https", "this-agent", Enabled));
                    return Reply(new { status = "success", data = new { tunnels = rows } });
                case "/v1/tunnels/create":
                    Assert.False(json.GetProperty("enabled").GetBoolean());
                    Assert.Equal("pocketmc-remote-control", json.GetProperty("name").GetString());
                    if (!PremiumAllowed) return Reply(new { status = "fail", data = "RequiresPlayitPremium" });
                    Created++;
                    return Reply(new { status = "success", data = new { id = "dedicated" } });
                case "/tunnels/update":
                    ModifiedIds.Add(json.GetProperty("tunnel_id").GetString()!);
                    LocalIp = json.GetProperty("local_ip").GetString()!;
                    Port = json.GetProperty("local_port").GetInt32();
                    return Reply(new { status = "success" });
                case "/tunnels/enable":
                    ModifiedIds.Add(json.GetProperty("tunnel_id").GetString()!);
                    Enabled = json.GetProperty("enabled").GetBoolean();
                    return Reply(new { status = "success" });
                default: return new(HttpStatusCode.NotFound);
            }
        }

        private object Row(string id, string name, string type, string agent, bool enabled) => new
        {
            id, name, tunnel_type = type, user_enabled = enabled,
            connect_addresses = new[] { new { type = "domain", value = "dashboard.example.org" } },
            origin = new { type = "agent", data = new { agent_id = agent, config = new { fields = new[] { new { name = "local_ip", value = LocalIp }, new { name = "http_port", value = Port.ToString() } } } } }
        };
        private static HttpResponseMessage Reply(object payload) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
    }
}
