using PocketMC.Core.Models;
using PocketMC.Core.Services;

namespace PocketMC.RemoteControl.Tunnels;

/// <summary>Manages only the admin HTTPS route. The separately controlled game agent is never started or stopped here.</summary>
public sealed class PlayitDashboardLink(PlayitApiClient api, ISettingsService settings)
{
    private const string OwnedName = "pocketmc-remote-control";
    private readonly SemaphoreSlim gate = new(1, 1);
    private volatile RemoteTunnelStatus status = new();
    public RemoteTunnelStatus Status => status;
    public bool NeedsCleanup => settings.Settings.RemoteControl.PlayitDashboardMayBeActive;
    private RemoteTunnelStartResult Fail(string message)
    {
        status = new() { ErrorMessage = message };
        return RemoteTunnelStartResult.Failed(message);
    }

    public async Task<RemoteTunnelStartResult> StartAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        var remote = settings.Settings.RemoteControl;
        try
        {
            if (!remote.Enabled || remote.AccessMode != RemoteAccessMode.PlayitHttpsTunnel ||
                !remote.RequireAuthentication || string.IsNullOrWhiteSpace(remote.PasswordHash))
                return Fail("Protect Remote Control with an owner password before opening a public link.");
            if (settings.Settings.PlayitPartnerConnection is not { IsConfirmed: true } || string.IsNullOrWhiteSpace(api.GetSecretKey()) ||
                string.IsNullOrWhiteSpace(api.GetAgentId())) return Fail("Link and connect your Playit agent first.");

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(TimeSpan.FromSeconds(20));
            var token = budget.Token;
            var listed = await api.GetTunnelsAsync(token);
            if (!listed.Success) return Fail("Could not read your Playit tunnels. Reconnect and try again.");
            var matches = listed.Tunnels.Where(Owned).ToList();
            TunnelData? route;
            if (!string.IsNullOrEmpty(remote.PlayitTunnelId))
            {
                route = matches.SingleOrDefault(t => string.Equals(t.Id, remote.PlayitTunnelId, StringComparison.Ordinal));
                // Never mutate a renamed, reassigned or replacement tunnel, even if its ID was saved.
                if (route == null && listed.Tunnels.Any(t => t.Id == remote.PlayitTunnelId))
                    return Fail("The saved route no longer matches this agent’s dedicated dashboard tunnel.");
                if (route == null && remote.PlayitDashboardMayBeActive)
                    return Fail("Disable or remove the previous dashboard route in Playit before reconnecting.");
            }
            else route = null;
            if (route == null && matches.Count > 1) return Fail("Playit has multiple dashboard routes. Keep one dedicated route for this agent.");
            route ??= matches.SingleOrDefault();
            var id = route?.Id;
            if (id == null)
            {
                var created = await api.CreateTunnelAsync(OwnedName, "https", remote.Port, enabled: false, cancellationToken: token);
                if (!created.Success || string.IsNullOrWhiteSpace(created.TunnelId))
                    return Fail(created.RequiresPlayitPremium ? "Playit Premium is required for an HTTPS dashboard." : "Playit could not create the dashboard route.");
                id = created.TunnelId;
            }
            remote.PlayitTunnelId = id;
            // Save the guard *before* any call that may enable this mapping.
            remote.PlayitDashboardMayBeActive = true;
            settings.Save();
            var updated = await api.UpdateTunnelAsync(id, "127.0.0.1", remote.Port, api.GetAgentId(), true, token);
            if (!updated.Success) return await FailAndClose("Playit could not point the dashboard route at localhost.");
            if (!(await api.EnableTunnelAsync(id, true, token)).Success) return await FailAndClose("Playit could not enable the dashboard route.");
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var current = await api.GetTunnelsAsync(token);
                if (!current.Success) return await FailAndClose("Playit could not confirm the dashboard route.");
                var ready = current.Tunnels.FirstOrDefault(t => t.Id == id && Owned(t) && t.IsEnabled &&
                    t.Port == remote.Port && (string.IsNullOrEmpty(t.LocalIp) || t.LocalIp == "127.0.0.1"));
                if (ready != null && TryPublicUrl(ready.PublicAddress, out string? url))
                {
                    status = new() { IsRunning = true, PublicUrl = url, StartedAtUtc = DateTimeOffset.UtcNow };
                    return RemoteTunnelStartResult.Succeeded(url);
                }
                await Task.Delay(500, token);
            }
        }
        catch (OperationCanceledException)
        {
            await FailAndClose("The dashboard link was cancelled or timed out.");
            cancellationToken.ThrowIfCancellationRequested();
            return RemoteTunnelStartResult.Failed(status.ErrorMessage!);
        }
        finally { gate.Release(); }
    }

    private async Task<RemoteTunnelStartResult> FailAndClose(string message)
    {
        if (NeedsCleanup)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (!await CloseOwnedAsync(timeout.Token)) message += " Check Playit: the dashboard route could not be confirmed disabled.";
        }
        return Fail(message);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            status = !NeedsCleanup || await CloseOwnedAsync(timeout.Token) ? new()
                : new() { ErrorMessage = "Could not confirm Playit disabled the dashboard route. Authentication is still mandatory." };
        }
        finally { gate.Release(); }
    }

    private async Task<bool> CloseOwnedAsync(CancellationToken token)
    {
        try
        {
            var remote = settings.Settings.RemoteControl;
            if (string.IsNullOrWhiteSpace(remote.PlayitTunnelId) || string.IsNullOrWhiteSpace(api.GetAgentId())) return false;
            var listed = await api.GetTunnelsAsync(token);
            if (!listed.Success) return false;
            var route = listed.Tunnels.FirstOrDefault(t => t.Id == remote.PlayitTunnelId);
            // Absent is not conclusive: accounts can be switched or API responses incomplete.
            if (route == null || !Owned(route)) return false;
            if (route.IsEnabled && !(await api.EnableTunnelAsync(route.Id, false, token)).Success) return false;
            remote.PlayitDashboardMayBeActive = false;
            settings.Save();
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException or UnauthorizedAccessException) { return false; }
    }

    private bool Owned(TunnelData t) => t.HasAgentOrigin && t.Name == OwnedName && t.TunnelType == "https" &&
        !string.IsNullOrEmpty(t.AgentId) && t.AgentId == api.GetAgentId();

    private static bool TryPublicUrl(string address, out string? url)
    {
        url = null;
        if (string.IsNullOrWhiteSpace(address) || !Uri.TryCreate(address.Contains("://") ? address : "https://" + address, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.HostNameType != UriHostNameType.Dns || !string.IsNullOrEmpty(uri.UserInfo) ||
            uri.IsLoopback || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0) return false;
        url = uri.GetLeftPart(UriPartial.Authority);
        return true;
    }
}
