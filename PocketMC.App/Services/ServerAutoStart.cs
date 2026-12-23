using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PocketMC.Core.Services;

namespace PocketMC.App.Services;

/// <summary>Run persisted per-instance opt-ins once, after the desktop owns the profile.</summary>
public sealed class ServerAutoStart(ISettingsService settings, IInstanceService instances, IServerLifecycleService lifecycle,
    ILogger<ServerAutoStart> log) : IHostedService, IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private Task _work = Task.CompletedTask;
    public Task StartupComplete => _work;
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!settings.Settings.HasCompletedInitialSetup || cancellationToken.IsCancellationRequested) return Task.CompletedTask;
        _work = Task.Run(RestoreOptedInAsync);
        return Task.CompletedTask;
    }
    private async Task RestoreOptedInAsync()
    {
        try
        {
            foreach (var instance in await instances.ListInstancesAsync().ConfigureAwait(false))
            {
                if (_stop.IsCancellationRequested) break;
                if (!instance.AutoStartOnLaunch || lifecycle.IsRunning(instance.Slug)) continue;
                try { await lifecycle.StartAsync(instance).ConfigureAwait(false); }
                catch (Exception ex) { log.LogWarning(ex, "Could not auto-start opted-in server {Slug}.", instance.Slug); }
            }
        }
        catch (Exception ex) { log.LogWarning(ex, "Could not read configured instances during startup."); }
    }
    public async Task StopAsync(CancellationToken token)
    {
        _stop.Cancel(); // No further starts; don't race the graceful-stop supervisor with an in-flight start.
        await _work.ConfigureAwait(false);
    }
    public void Dispose() => _stop.Dispose();
}
