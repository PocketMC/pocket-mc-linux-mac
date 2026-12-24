using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Configuration;

namespace PocketMC.Infrastructure.Services;

// The old UI saved EnableTelemetry=true by default, although it had no reporter.
// Only a new, affirmative choice authorizes this data flow. Exported settings backups
// deliberately exclude consent, the random installation ID, and registration state.
public static class DesktopTelemetryConsent
{
    private const int Version = 1;
    private sealed class Permission { public CancellationTokenSource Token = new(); }
    private static readonly ConditionalWeakTable<Settings, Permission> Signals = new();
    public static bool Enabled(Settings s) => s.EnableTelemetry && s.TelemetryConsentVersion == Version &&
        s.TelemetryClientId.HasValue && s.TelemetryClientId != Guid.Empty;

    public static void Set(Settings s, bool enabled)
    {
        var permission = Signals.GetOrCreateValue(s);
        lock (permission)
        {
            if (enabled && !Enabled(s))
            {
                s.TelemetryClientId = Guid.NewGuid();
                s.TelemetryConsentVersion = Version;
                s.TelemetryRegisteredClientId = null;
            }
            s.EnableTelemetry = enabled;
            if (!enabled)
            {
                s.TelemetryConsentVersion = 0;
                s.TelemetryClientId = null;
                s.TelemetryRegisteredClientId = null;
                if (!permission.Token.IsCancellationRequested) permission.Token.Cancel();
            }
            else if (permission.Token.IsCancellationRequested)
            {
                permission.Token.Dispose();
                permission.Token = new();
            }
        }
    }

    internal static (Guid Id, CancellationToken Token)? Read(Settings s)
    {
        var permission = Signals.GetOrCreateValue(s);
        lock (permission)
            return Enabled(s) ? (s.TelemetryClientId!.Value, permission.Token.Token) : null;
    }
}

public sealed class TelemetryActionQueue(ISettingsService settings)
{
    private readonly Queue<(Guid Id, bool Created)> actions = new();
    public void Record(bool created)
    {
        var consent = DesktopTelemetryConsent.Read(settings.Settings);
        if (consent == null) return;
        lock (actions)
        {
            if (actions.Count == 32) actions.Dequeue();
            actions.Enqueue((consent.Value.Id, created));
        }
    }
    internal bool TryTake(Guid id, out bool created)
    {
        lock (actions)
        {
            while (actions.TryDequeue(out var action))
                if (id == action.Id) { created = action.Created; return true; }
        }
        created = false;
        return false;
    }
}

public sealed class DesktopTelemetryService(ISettingsService settings, IInstanceService instances, IProcessRunner processes,
    TelemetryActionQueue actions, ILogger<DesktopTelemetryService> logger, HttpClient? transport = null) : BackgroundService
{
    // Pinned recipient: changes in remote YAML must not silently switch telemetry recipients.
    // No redirects, alternate hosts, authentication cookies, hardware identifiers, or geo providers.
    private const string Proxy = "https://pocket-mc-proxy-3fqm.onrender.com";
    private static readonly Lazy<HttpClient> DefaultTransport = new(() => new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(8) });

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try
        {
            do
            {
                await ReportOnceAsync(false, stoppingToken);
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try { await ReportOnceAsync(true, timeout.Token); }
        catch (OperationCanceledException) { }
    }

    public async Task ReportOnceAsync(bool closing, CancellationToken cancellationToken)
    {
        var consent = DesktopTelemetryConsent.Read(settings.Settings);
        if (!consent.HasValue) return;
        var (id, permission) = consent.Value;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, permission);
        var token = lifetime.Token;
        try
        {
            string platform = OperatingSystem.IsMacOS() ? "macOS" : "Linux";
            // Backend version label (max 50 bytes of ASCII), not a Windows version.
            string version = (AppConfig.AppVersion + " " + platform);
            if (version.Length > 50) return;
            if (!closing && settings.Settings.TelemetryRegisteredClientId != id)
            {
                if (!await PostAsync("install", new { clientId = id, appVersion = version, country = "Unknown" }, token)) return;
                if (DesktopTelemetryConsent.Read(settings.Settings)?.Id != id) return;
                settings.Settings.TelemetryRegisteredClientId = id;
                settings.Save();
            }
            var running = closing ? new HashSet<string>() : processes.GetRunningSlugs().ToHashSet();
            var types = running.Count == 0 ? Array.Empty<string>() : (await instances.ListInstancesAsync())
                .Where(x => running.Contains(x.Slug)).Select(x => x.EngineType.ToString()).Distinct().Order().Take(50).ToArray();
            await PostAsync("report", new { clientId = id, appVersion = version, country = "Unknown", isAppOpen = !closing,
                isServerRunning = running.Count > 0, activeServerCount = running.Count, activeServerTypes = types }, token);
            while (!closing && !token.IsCancellationRequested && actions.TryTake(id, out bool created))
                await PostAsync("server-action", new { clientId = id, action = created ? "create" : "delete" }, token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidOperationException)
        { logger.LogDebug("Optional PocketMC usage reporting was unavailable."); }
    }

    private async Task<bool> PostAsync(string endpoint, object payload, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var response = await (transport ?? DefaultTransport.Value).PostAsJsonAsync(Proxy + "/api/telemetry/" + endpoint, payload, token);
        return response.IsSuccessStatusCode;
    }
}
