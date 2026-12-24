using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PocketMC.Core.Services;
namespace PocketMC.App.Services;

/// <summary>Never send account/profile details until the local owner turns broadcasting on.</summary>
public sealed class DesktopDiscordPresence(ISettingsService settings,IInstanceService instances,IProcessRunner processes,
    IPlayerService players,IDiscordRpcService discord,ILogger<DesktopDiscordPresence> log,RecentGameRoutes? routes=null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        using var clock = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            do {
                try { await RefreshAsync().ConfigureAwait(false); }
                catch (Exception ex) { log.LogDebug(ex, "Discord presence unavailable."); }
            } while (await clock.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        finally { discord.Shutdown(); }
    }

    public async Task RefreshAsync()
    {
        var options = settings.Settings.DiscordRpc;
        if (!options.Enabled || !options.DesktopBroadcastOptIn) { discord.Shutdown(); return; }
        discord.Initialize(); // Idempotent; unrelated to the PocketMC Discord bot.
        var active = processes.GetRunningSlugs().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var instance = active.Count == 0 ? null :
            (await instances.ListInstancesAsync().ConfigureAwait(false)).Where(s=>active.Contains(s.Slug)).OrderBy(s=>s.Slug,StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (instance == null) { discord.UpdatePresence(); return; }
        int count = options.ShowPlayerCount ? (await players.GetOnlinePlayersAsync(instance).ConfigureAwait(false)).Count : 0;
        discord.SetServerPresence(instance.Name,instance.EngineVersion,instance.EngineType.ToString(),count,true,
            options.ShowUptimeTimer ? processes.GetSessionStartTime(instance.Slug) : null,
            options.ShowServerAddress ? routes?.GameAddress(settings.Settings.PlayitPartnerConnection?.AgentId,instance) : null);
    }
}
