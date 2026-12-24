using Avalonia.Controls;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMC.App.Services;
using PocketMC.App.Views;
using PocketMC.Core.Models;

namespace PocketMC.Tests;

public sealed class DesktopStartupPreferenceTests
{
    [Theory]
    [InlineData(WindowCloseReason.WindowClosing, false, true, true)]
    [InlineData(WindowCloseReason.WindowClosing, false, false, false)]
    [InlineData(WindowCloseReason.WindowClosing, true, true, false)]
    [InlineData(WindowCloseReason.ApplicationShutdown, false, true, false)]
    [InlineData(WindowCloseReason.OSShutdown, false, true, false)]
    public void TrayPreferenceNeverPreventsAnActualShutdown(WindowCloseReason reason,bool programmatic,bool enabled,bool hide)
        => Assert.Equal(hide,MainWindow.ShouldHideInsteadOfClosing(reason,programmatic,enabled));

    [Fact]
    public async Task CompletedProfileStartsOnlyExplicitInstancesThroughLifecycle()
    {
        var settings = new FakeSettingsService();
        settings.Settings.HasCompletedInitialSetup = true;
        var instances = new FakeInstanceService();
        instances.Instances.Add(new ServerInstance { Slug="manual" });
        instances.Instances.Add(new ServerInstance { Slug="automatic", AutoStartOnLaunch=true });
        var lifecycle = new RecordingRemoteLifecycle();
        using var auto = new ServerAutoStart(settings,instances,lifecycle,NullLogger<ServerAutoStart>.Instance);
        await auto.StartAsync(CancellationToken.None);
        await auto.StartupComplete.WaitAsync(TimeSpan.FromSeconds(5));
        await auto.StopAsync(CancellationToken.None);
        Assert.Equal(new[] { "start:automatic" }, lifecycle.Calls);
    }
}
