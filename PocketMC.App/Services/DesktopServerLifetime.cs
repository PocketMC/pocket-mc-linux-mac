using Microsoft.Extensions.Hosting;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Power;
using PocketMC.Infrastructure.Services;

namespace PocketMC.App.Services;

/// <summary>Owns server work that must outlive the desktop dispatcher.</summary>
public sealed class DesktopServerLifetime(
    ServerRebootSchedulerService reboots,
    ServerSleepPreventionCoordinator sleep,
    IProcessRunner processes) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        sleep.Refresh();
        reboots.Start();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        reboots.Stop();
        // StopAllAsync owns the bounded graceful/force-stop policy. Never detach
        // this task just because the UI has closed or a host timeout has elapsed.
        await processes.StopAllAsync().ConfigureAwait(false);
    }
}
