using Avalonia;
using PocketMC.App.Views;
using PocketMC.Core.Models;
using PocketMC.Infrastructure.Services;
using Xunit;

namespace PocketMC.Tests;

public sealed class ShellScaleTests
{
    [Theory]
    [InlineData(-1, 100)] [InlineData(0, 100)] [InlineData(25, 75)] [InlineData(75, 75)]
    [InlineData(126, 125)] [InlineData(199, 200)] [InlineData(int.MaxValue, 200)]
    public void InvalidAndLegacyValuesAreNormalized(int value, int expected) =>
        Assert.Equal(expected, UiScalePreference.Normalize(value));

    [Fact]
    public void ZoomRoundtripsOnlyInAppearanceBackups()
    {
        var service = new SettingsBackupService();
        var dst = new Settings { UiScaling = 150 };
        var package = service.CreateBackupPackage(new Settings { UiScaling = 175 }, new SettingsBackupCategories(), "test");
        Assert.Equal(175, package.Appearance!.UiScaling);
        service.ApplyBackupPackage(dst, service.ImportFromJson(service.ExportToJson(package)));
        Assert.Equal(175, dst.UiScaling);
        package.Appearance.UiScaling = null;
        service.ApplyBackupPackage(dst, package);
        Assert.Equal(175, dst.UiScaling); // Old backups do not reset a newer preference.
    }

    [Fact]
    public void RestoreWindowClampsToTheCurrentMonitorsLogicalWorkingArea()
    {
        var fallback = new Size(1160, 760);
        Assert.Equal(new Size(1100, 700), MainWindow.FitWindowSize(1100, 700, fallback, new Size(1920, 1080)));
        Assert.Equal(new Size(900, 580), MainWindow.FitWindowSize(9000, 4000, fallback, new Size(900, 580)));
        Assert.Equal(new Size(600, 500), MainWindow.FitWindowSize(600, 500, fallback, new Size(1600, 900)));
        Assert.Equal(fallback, MainWindow.FitWindowSize(double.NaN, double.PositiveInfinity, fallback, new Size(1920, 1080)));
        Assert.Equal(new Size(480, 360), MainWindow.FitWindowSize(12, 25, fallback, new Size(1920, 1080)));
    }
}
