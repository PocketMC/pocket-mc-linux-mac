using System.Collections.Generic;

namespace PocketMC.Core.Models;

public class RemoteControlSettings
{
    public bool Enabled { get; set; } = false;
    // Absent from legacy profiles, so upgrading never silently exposes a public dashboard.
    public bool RestoreCloudflareDashboardOnLaunch { get; set; }
    public int Port { get; set; } = 49152;
    public RemoteAccessMode AccessMode { get; set; } = RemoteAccessMode.LanOnly;
    public bool AllowRemoteConsoleCommands { get; set; } = false;
    public bool AllowRemotePlayerActions { get; set; } = false;
    public bool AllowRemoteServerSettings { get; set; } = true;
    public bool AllowRemoteServerAddons { get; set; } = true;
    public bool AllowRemoteFileManager { get; set; } = true;
    public bool AllowRemoteServerBackups { get; set; } = true;
    public string? Username { get; set; }
    public string? PasswordHash { get; set; }
    public bool RequireAuthentication { get; set; } = true;
    public string? SecurityStamp { get; set; }
    // Persist before enabling a provider mapping so a crash cannot reopen anonymous LAN on restart.
    public bool PlayitDashboardMayBeActive { get; set; }
    public string? PlayitTunnelId { get; set; }
    public string? TunnelProviderId { get; set; }
    public List<RemoteControlUser> Users { get; set; } = new();
}
