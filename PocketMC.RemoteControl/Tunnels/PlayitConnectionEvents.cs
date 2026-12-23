using System.Text.RegularExpressions;
using PocketMC.Core.Models;
using PocketMC.Core.Services;

namespace PocketMC.RemoteControl.Tunnels;

// These observations are taken from the pinned local daemon and authenticated Playit listing.
// A process that merely exists and a tunnel that was merely allocated are not proof of either.
public sealed class PlayitConnectionEvents(ISettingsService settings, INotificationService? notifications)
{
    private sealed record Pending(string AgentId, int Port);
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private string? _startedAgent;
    private bool _connected;
    private static readonly Regex Ansi = new(@"\x1B\[[0-9;]*m", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex Handshake = new(@"playit connected; tunnels loaded\s+agent_id=(?<id>[0-9a-fA-F-]{36})(?:\s|$)", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private string? SelectedAgent => settings.Settings.PlayitPartnerConnection is { IsConfirmed: true, SecretKey: { Length: > 0 }, AgentId: { Length: > 0 } id } ? id : null;
    public bool AgentConfirmed { get { lock (_gate) return _connected && _startedAgent == SelectedAgent; } }

    public void StartDaemonRun()
    {
        lock (_gate) { _startedAgent = SelectedAgent; _connected = false; }
    }
    public void StopDaemonRun()
    {
        lock (_gate) { _startedAgent = null; _connected = false; }
    }
    public void ObserveDaemonLine(string line)
    {
        if (line.Length > 4096 || !line.Contains("playit connected; tunnels loaded", StringComparison.Ordinal)) return;
        var match=Handshake.Match(Ansi.Replace(line,""));
        bool notify;
        lock (_gate)
        {
            if (!match.Success || _connected || _startedAgent == null || SelectedAgent != _startedAgent ||
                !string.Equals(match.Groups["id"].Value, _startedAgent,StringComparison.OrdinalIgnoreCase)) return;
            _connected=true;
            notify=settings.Settings.EnableAgentConnectNotifications;
        }
        if (notify) notifications?.ShowAgentConnected();
    }
    public void RecordCreate(string? owner, string? tunnelId, string tunnelType, int port, bool enabled)
    {
        if (!enabled || owner == null || owner != SelectedAgent || string.IsNullOrWhiteSpace(tunnelId) ||
            !settings.Settings.EnableAgentConnectNotifications || notifications == null || port is <1 or >65535 || tunnelType is "https" or "http") return;
        lock (_gate)
        {
            if (_pending.Count >= 64) _pending.Remove(_pending.Keys.First());
            _pending[tunnelId] = new(owner,port);
        }
    }

    public void ObserveTunnels(string? owner, IEnumerable<TunnelData> rows)
    {
        if (owner == null || owner != SelectedAgent) return;
        var ready = new List<(int Port,string Address)>();
        lock (_gate)
        {
            foreach (var row in rows)
            {
                if (!_pending.TryGetValue(row.Id,out var pending) || pending.AgentId != owner || !row.IsEnabled ||
                    row.AgentId != owner || !row.HasAgentOrigin || row.Port != pending.Port || !UsableAddress(row.PublicAddress)) continue;
                _pending.Remove(row.Id);
                if (settings.Settings.EnableAgentConnectNotifications) ready.Add((pending.Port,row.PublicAddress));
            }
        }
        foreach (var item in ready) notifications?.ShowTunnelCreated(item.Port,item.Address);
    }

    private static bool UsableAddress(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 260 && value.All(c => char.IsAsciiLetterOrDigit(c) || ".-:[]".Contains(c)) &&
        Uri.TryCreate("tcp://" + value,UriKind.Absolute,out var uri) && !string.IsNullOrEmpty(uri.Host);
}
