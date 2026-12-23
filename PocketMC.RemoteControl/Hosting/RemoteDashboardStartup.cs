using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using PocketMC.RemoteControl.Services;

namespace PocketMC.RemoteControl.Hosting;

public sealed class RemoteDashboardStartup(ISettingsService settings, RemoteDashboardHost host,
    RemoteControlCoordinator coordinator, ILogger<RemoteDashboardStartup> log) : BackgroundService
{
    public static bool ShouldRestorePublicLink(RemoteControlSettings remote) =>
        remote.Enabled && remote.AccessMode == RemoteAccessMode.CloudflaredQuickTunnel &&
        remote.RestoreCloudflareDashboardOnLaunch && remote.RequireAuthentication &&
        !string.IsNullOrWhiteSpace(remote.PasswordHash);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield(); // A slow provider must not delay startup of the desktop.
        try
        {
            if (settings.Settings.RemoteControl.PlayitDashboardMayBeActive)
            {
                await coordinator.StopTunnelAsync(stoppingToken);
                if (settings.Settings.RemoteControl.PlayitDashboardMayBeActive)
                {
                    log.LogWarning("Cannot confirm the previous Playit dashboard route is disabled. The web dashboard was not restarted.");
                    return;
                }
            }
            if (!settings.Settings.RemoteControl.Enabled) return;
            await host.StartAsync(stoppingToken);
            if (ShouldRestorePublicLink(settings.Settings.RemoteControl))
            {
                var result = await coordinator.StartTunnelAsync(stoppingToken);
                if (!result.Success) log.LogWarning("Could not restore the saved Cloudflare dashboard link.");
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex) { log.LogWarning(ex, "Could not start Remote Control."); }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await coordinator.StopAllAsync(cancellationToken);
    }
}
