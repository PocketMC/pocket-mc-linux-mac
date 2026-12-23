using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMC.Core.Models;
using PocketMC.Infrastructure.Services;

namespace PocketMC.Tests;

public class DesktopTelemetryTests
{
    [Fact]
    public async Task NoConsentOrLegacyCheckboxMakesNoRequestsAndOptOutRotatesIdentity()
    {
        var settings = new TunnelAndNewsParityTests.TempSettingsService(Path.GetTempPath());
        settings.Settings.EnableTelemetry = true; // Previously default-true and not connected to any sender.
        var http = new Capture();
        var queue = new TelemetryActionQueue(settings);
        var instances = new FakeInstanceService();
        instances.Instances.Add(new() { Name = "private world", Slug = "private-value", EngineType = EngineType.Paper });
        var runner = new FakeProcessRunner();
        runner.RunningInfo["private-value"] = (123, "Running");
        using var service = new DesktopTelemetryService(settings, instances, runner, queue,
            NullLogger<DesktopTelemetryService>.Instance, new HttpClient(http));
        queue.Record(true);
        await service.ReportOnceAsync(false, default);
        await service.ReportOnceAsync(true, default);
        Assert.Empty(http.Requests);
        Assert.Null(settings.Settings.TelemetryClientId);
        DesktopTelemetryConsent.Set(settings.Settings, true);
        var id = settings.Settings.TelemetryClientId;
        Assert.NotNull(id);
        queue.Record(true);
        await service.ReportOnceAsync(false, default);
        Assert.Equal(new[] { "/api/telemetry/install", "/api/telemetry/report", "/api/telemetry/server-action" }, http.Requests.Select(x => x.Path));
        string heartbeat = http.Requests[1].Json;
        Assert.Contains("Paper", heartbeat);
        foreach (var call in http.Requests)
        {
            Assert.DoesNotContain("private", call.Json);
            Assert.DoesNotContain("machineId", call.Json);
            Assert.DoesNotContain("slug", call.Json);
            Assert.Equal("pocket-mc-proxy-3fqm.onrender.com", call.Host);
        }
        await service.ReportOnceAsync(true, default);
        Assert.Contains("\"isAppOpen\":false", http.Requests[^1].Json);
        queue.Record(false);
        DesktopTelemetryConsent.Set(settings.Settings, false);
        await service.ReportOnceAsync(false, default);
        Assert.Equal(4, http.Requests.Count);
        Assert.Null(settings.Settings.TelemetryClientId);
        DesktopTelemetryConsent.Set(settings.Settings, true);
        Assert.NotEqual(id, settings.Settings.TelemetryClientId);
        await service.ReportOnceAsync(false, default);
        Assert.Equal(6, http.Requests.Count);
        Assert.DoesNotContain("delete", string.Join("", http.Requests.Select(x => x.Json)));
    }

    private sealed class Capture : HttpMessageHandler
    {
        public List<(string Host, string Path, string Json)> Requests = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add((request.RequestUri!.Host, request.RequestUri.AbsolutePath, await request.Content!.ReadAsStringAsync(token)));
            return new(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }
}
