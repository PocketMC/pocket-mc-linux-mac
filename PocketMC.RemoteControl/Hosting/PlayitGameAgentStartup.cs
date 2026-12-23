using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using PocketMC.RemoteControl.Tunnels;

namespace PocketMC.RemoteControl.Hosting;

public sealed class PlayitGameAgentStartup(ISettingsService settings, RemoteTunnelManager tunnels,
    ILogger<PlayitGameAgentStartup> logger) : BackgroundService
{
    public static bool ShouldRestore(Settings settings) =>
        settings.RestoreGameTunnelsOnLaunch && settings.PlayitPartnerConnection is { IsConfirmed: true } connection &&
        !string.IsNullOrWhiteSpace(connection.SecretKey);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!ShouldRestore(settings.Settings)) return;
        await Task.Yield();
        try
        {
            await tunnels.StartTunnelAsync(PlayitHttpsTunnelProvider.GameAgentId, stoppingToken);
            if (await tunnels.GetTunnelStatusAsync(PlayitHttpsTunnelProvider.GameAgentId) != "Running")
                logger.LogWarning("Could not restore your saved game tunnels. Reconnect from Internet Tunnels.");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception) { logger.LogWarning("Could not restore your saved game tunnels."); }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await tunnels.StopTunnelAsync(PlayitHttpsTunnelProvider.GameAgentId);
    }
}
