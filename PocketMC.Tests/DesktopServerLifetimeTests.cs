using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PocketMC.App;
using PocketMC.App.Services;
using PocketMC.Core.Services;

namespace PocketMC.Tests;

public sealed class DesktopServerLifetimeTests
{
    private sealed class ControlledRunner : FakeProcessRunner, IProcessRunner
    {
        public TaskCompletionSource WorldSaved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task IProcessRunner.StopAllAsync() => WorldSaved.Task;
    }

    private sealed class SleepProbe : ISleepPreventionService
    {
        public bool IsPreventingSleep { get; private set; }
        public void PreventSleep() => IsPreventingSleep = true;
        public void AllowSleep() => IsPreventingSleep = false;
        public void Dispose() => AllowSleep();
    }

    [Fact]
    public async Task HostWiresProcessEventsAndWaitsForServerShutdown()
    {
        var runner = new ControlledRunner();
        var settings = new FakeSettingsService();
        settings.Settings.KeepComputerAwakeWhileServersRunning = true;
        var sleep = new SleepProbe();
        using var host = Program.CreateHostBuilder([]).ConfigureServices(services =>
        {
            services.AddSingleton<IInstanceService>(new FakeInstanceService());
            services.AddSingleton<ISettingsService>(settings);
            services.AddSingleton<IProcessRunner>(runner);
            services.AddSingleton<ISleepPreventionService>(sleep);
        }).Build();

        var lifetime = Assert.Single(host.Services.GetServices<IHostedService>().OfType<DesktopServerLifetime>());
        await lifetime.StartAsync(CancellationToken.None);
        runner.RunningInfo["test"] = (42, "Running");
        runner.TriggerStateChange("test", "Running");
        Assert.True(sleep.IsPreventingSleep);

        var shuttingDown = lifetime.StopAsync(CancellationToken.None);
        Assert.False(shuttingDown.IsCompleted);
        runner.WorldSaved.SetResult();
        await shuttingDown.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
