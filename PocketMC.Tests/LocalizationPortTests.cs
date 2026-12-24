using PocketMC.App.Localization;
using PocketMC.Core.Models;
using PocketMC.Infrastructure.Services;

namespace PocketMC.Tests;

public class LocalizationPortTests
{
    [Fact]
    public void Real_bundled_catalog_switches_to_chinese_and_back_with_english_fallback()
    {
        var before = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            var service = new LocalizationService();
            service.LoadCatalogs();
            Assert.Contains(service.Languages, entry => entry.Tag == "en");
            Assert.Contains(service.Languages, entry => entry.Tag == "zh-CN");
            service.SetLanguage("zh-CN");
            Assert.Equal("显示全部（已隐藏 2 个）", service.Format("Show All ({0} hidden)", 2));
            Assert.Equal("custom world", service.Get("custom world"));
            int version = service.Version;
            service.SetLanguage("en");
            Assert.True(service.Version > version);
            Assert.Equal("Show All (2 hidden)", service.Format("Show All ({0} hidden)", 2));
            Assert.Equal("en", System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);
        }
        finally { System.Globalization.CultureInfo.CurrentUICulture = before; }
    }

    [Fact]
    public void Preference_roundtrips_without_overwriting_it_with_an_older_backup()
    {
        var backups = new SettingsBackupService();
        var data = new Settings { Language = "zh-CN" };
        var backup = backups.CreateBackupPackage(data, new SettingsBackupCategories());
        var dest = new Settings();
        backups.ApplyBackupPackage(dest, backups.ImportFromJson(backups.ExportToJson(backup)));
        Assert.Equal("zh-CN", dest.Language);
        backup.AppBehavior!.Language = null;
        backups.ApplyBackupPackage(dest, backup);
        Assert.Equal("zh-CN", dest.Language);
    }
}
