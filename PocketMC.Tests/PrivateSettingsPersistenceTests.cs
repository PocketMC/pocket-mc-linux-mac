using System;
using System.IO;
using PocketMC.Infrastructure.Services;
using Xunit;

namespace PocketMC.Tests;

public class PrivateSettingsPersistenceTests
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    [Fact]
    public void ExistingProfilePermissionsAreRepairedWithoutReserializingOrLosingUnknownFields()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var path = Path.Combine(root, "settings.json");
            const string profile = "{ \"DiscordUserId\": \"fixture-user\", \"future_field\": 123 }";
            File.WriteAllText(path, profile);
            File.SetUnixFileMode(path, OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            var settings = new SettingsService(root);
            Assert.Equal(profile, File.ReadAllText(path));
            Assert.Equal(OwnerOnly, File.GetUnixFileMode(path));
            Assert.Equal("fixture-user", settings.Settings.DiscordUserId);
            settings.Settings.DiscordUserId = "changed";
            settings.Save();
            Assert.Equal(OwnerOnly, File.GetUnixFileMode(path));
            Assert.Equal("changed", new SettingsService(root).Settings.DiscordUserId);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void SaveFailureCleansUpPrivateTemporaryFile()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var settings = new SettingsService(root);
            var file = Path.Combine(root, "settings.json");
            File.Delete(file);
            Directory.CreateDirectory(file);
            Assert.ThrowsAny<IOException>(() => settings.Save());
            Assert.Empty(Directory.EnumerateFiles(root, "settings.json.*.tmp"));
        }
        finally { Directory.Delete(root, true); }
    }
}
