using System;
using PocketMC.Core.Models;
using PocketMC.Infrastructure.Services;
using Xunit;

namespace PocketMC.Tests;

public class SettingsBackupServiceTests
{
    [Fact]
    public void CreateBackupPackage_WithAppearance_PopulatesAppearanceData()
    {
        var settings = new Settings
        {
            WindowBackdrop = "BlurredWallpaper",
            AccentColorMode = "Custom",
            CustomAccentColor = "#008B00",
            WallpaperBlurRadius = 75.0,
            WallpaperTintOpacity = 0.80
        };

        var categories = new SettingsBackupCategories
        {
            IncludeAppearance = true,
            IncludeAppBehavior = false
        };

        var service = new SettingsBackupService();
        var package = service.CreateBackupPackage(settings, categories, "1.0.0");

        Assert.NotNull(package);
        Assert.NotNull(package.Appearance);
        Assert.Null(package.AppBehavior);
        Assert.Equal("BlurredWallpaper", package.Appearance.WindowBackdrop);
        Assert.Equal("#008B00", package.Appearance.CustomAccentColor);
    }

    [Fact]
    public void DefaultExportDoesNotIncludeCredentialsAndExistingFilesBecomeOwnerOnly()
    {
        var service = new SettingsBackupService();
        var settings = new Settings { CurseForgeApiKey = "fixture-secret", DiscordApiKey = "fixture-discord" };
        settings.AiApiKeys["fixture"] = "fixture-ai";
        var package = service.CreateBackupPackage(settings, new SettingsBackupCategories());
        Assert.Null(package.Discord);
        Assert.Null(package.CurseForge);
        Assert.Null(package.PlayitTunnel);
        Assert.Null(package.CloudBackups);
        Assert.Null(package.RemoteControl);
        Assert.Empty(package.AiConfiguration!.AiApiKeys);
        string path = System.IO.Path.GetTempFileName();
        try
        {
            if (!OperatingSystem.IsWindows()) System.IO.File.SetUnixFileMode(path,
                System.IO.UnixFileMode.UserRead | System.IO.UnixFileMode.UserWrite | System.IO.UnixFileMode.GroupRead);
            service.ExportToFile(path, package);
            Assert.DoesNotContain("fixture-secret", System.IO.File.ReadAllText(path));
            if (!OperatingSystem.IsWindows()) Assert.Equal(System.IO.UnixFileMode.UserRead | System.IO.UnixFileMode.UserWrite,
                System.IO.File.GetUnixFileMode(path));
        }
        finally { System.IO.File.Delete(path); }
    }

    [Fact]
    public void ExportAndImportJson_RoundtripsSuccessfullyAndAppliesToSettings()
    {
        var original = new Settings
        {
            WindowBackdrop = "AcrylicBlur",
            AccentColorMode = "Custom",
            CustomAccentColor = "#3498DB",
            WallpaperBlurRadius = 50.0,
            EnableDiscordRpc = true,
            CurseForgeApiKey = "test-curse-key-123"
        };

        var service = new SettingsBackupService();
        var package = service.CreateBackupPackage(original, new SettingsBackupCategories { IncludeCurseForgeApiKey = true }, "1.2.0");

        string json = service.ExportToJson(package);
        Assert.False(string.IsNullOrWhiteSpace(json));

        var restoredPackage = service.ImportFromJson(json);
        Assert.NotNull(restoredPackage);
        Assert.Equal("1.2.0", restoredPackage.AppVersion);

        var targetSettings = new Settings();
        service.ApplyBackupPackage(targetSettings, restoredPackage);

        Assert.Equal("AcrylicBlur", targetSettings.WindowBackdrop);
        Assert.Equal("#3498DB", targetSettings.CustomAccentColor);
        Assert.Equal(50.0, targetSettings.WallpaperBlurRadius);
        Assert.Equal("test-curse-key-123", targetSettings.CurseForgeApiKey);
    }
}
