using System;
using System.Threading;
using System.Threading.Tasks;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using PocketMC.RemoteControl.Hosting;
using PocketMC.RemoteControl.Models;
using PocketMC.RemoteControl.Tunnels;

namespace PocketMC.RemoteControl.Services;

public sealed class RemoteControlCoordinator
{
    private readonly ISettingsService _settingsService;
    private readonly RemoteDashboardHost? _dashboardHost;
    private readonly RemoteTunnelManager _tunnelManager;
    private readonly LocalNetworkAddressService _localNetworkAddressService;
    private readonly INotificationService? _notificationService;
    private readonly DiscordAssociationService? _discord;
    private string? _lastNotifiedTunnelUrl;
    private string? _lastTunnelError;

    public RemoteControlCoordinator(
        ISettingsService settingsService,
        RemoteDashboardHost? dashboardHost = null,
        RemoteTunnelManager? tunnelManager = null,
        LocalNetworkAddressService? localNetworkAddressService = null,
        INotificationService? notificationService = null,
        DiscordAssociationService? discord = null)
    {
        _settingsService = settingsService;
        _dashboardHost = dashboardHost;
        _tunnelManager = tunnelManager ?? new RemoteTunnelManager(Array.Empty<IRemoteTunnelProvider>(), settingsService);
        _localNetworkAddressService = localNetworkAddressService ?? new LocalNetworkAddressService();
        _notificationService = notificationService;
        _discord = discord;
    }

    public RemoteDashboardStatus GetStatus()
    {
        RemoteControlSettings settings = _settingsService.Settings.RemoteControl;
        RemoteTunnelStatus tunnelStatus = _tunnelManager.GetStatus();
        return new RemoteDashboardStatus
        {
            Enabled = settings.Enabled,
            HostRunning = _dashboardHost?.IsRunning ?? false,
            Port = settings.Port,
            AccessMode = settings.AccessMode,
            LocalUrls = settings.AccessMode == RemoteAccessMode.LanOnly
                ? _localNetworkAddressService.GetLocalUrls(settings.Port) : new[] { $"http://127.0.0.1:{settings.Port}" },
            PublicUrl = tunnelStatus.PublicUrl,
            TunnelRunning = settings.AccessMode != RemoteAccessMode.LanOnly && tunnelStatus.IsRunning,
            TunnelError = _lastTunnelError ?? tunnelStatus.ErrorMessage,
            AllowRemoteConsoleCommands = settings.AllowRemoteConsoleCommands,
            AllowRemotePlayerActions = settings.AllowRemotePlayerActions,
            AllowRemoteServerSettings = settings.AllowRemoteServerSettings,
            AllowRemoteServerAddons = settings.AllowRemoteServerAddons,
            AllowRemoteFileManager = settings.AllowRemoteFileManager,
            AllowRemoteServerBackups = settings.AllowRemoteServerBackups
        };
    }

    public async Task StartHostAsync(CancellationToken cancellationToken = default)
    {
        var settings = _settingsService.Settings;
        bool previousEnabled = settings.RemoteControl.Enabled;
        settings.RemoteControl.Enabled = true;

        try
        {
            if (_dashboardHost != null)
            {
                await _dashboardHost.StartAsync(cancellationToken);
            }
            _settingsService.Save();
        }
        catch
        {
            settings.RemoteControl.Enabled = previousEnabled;
            _settingsService.Save();
            throw;
        }
    }

    public async Task StopHostAsync(CancellationToken cancellationToken = default)
    {
        _lastNotifiedTunnelUrl = null;
        _lastTunnelError = null;
        _settingsService.Settings.RemoteControl.Enabled = false;
        _settingsService.Save();
        await _tunnelManager.StopAsync(cancellationToken);
        if (_dashboardHost != null)
        {
            await _dashboardHost.StopAsync(cancellationToken);
        }
    }

    public async Task RestartAllAsync(CancellationToken cancellationToken = default)
    {
        if (!_settingsService.Settings.RemoteControl.Enabled)
        {
            return;
        }

        await StopAllAsync(cancellationToken);
        await StartTunnelAsync(cancellationToken);
    }

    public async Task<RemoteTunnelStartResult> StartTunnelAsync(CancellationToken cancellationToken = default)
    {
        if (!_settingsService.Settings.RemoteControl.Enabled)
        {
            return RemoteTunnelStartResult.Failed("Remote Control is disabled.");
        }

        if (_dashboardHost != null)
        {
            await _dashboardHost.StartAsync(cancellationToken);
        }
        var result = await _tunnelManager.StartAsync(cancellationToken);
        _lastTunnelError = result.ErrorMessage;

        if (result.Success && !string.IsNullOrEmpty(result.PublicUrl))
        {
            _ = NotifyDiscordOfRemoteControlUrlAsync(result.PublicUrl);

            if (_settingsService.Settings.EnableRemoteControlNotifications &&
                _lastNotifiedTunnelUrl != result.PublicUrl &&
                _notificationService != null)
            {
                _lastNotifiedTunnelUrl = result.PublicUrl;
                _notificationService.ShowRemoteControlStarted();
            }
        }

        return result;
    }

    public Task NotifyDiscordOfRemoteControlUrlAsync(string publicUrl) =>
        _discord == null ? Task.CompletedTask : _discord.SendDashboardAsync(publicUrl);

    public Task StopTunnelAsync(CancellationToken cancellationToken = default)
    {
        _lastNotifiedTunnelUrl = null;
        _lastTunnelError = null;
        return _tunnelManager.StopAsync(cancellationToken);
    }

    public async Task StopAllAsync(CancellationToken cancellationToken = default)
    {
        _lastNotifiedTunnelUrl = null;
        _lastTunnelError = null;
        await _tunnelManager.StopAsync(cancellationToken);
        if (_dashboardHost != null)
        {
            await _dashboardHost.StopAsync(cancellationToken);
        }
    }
}
