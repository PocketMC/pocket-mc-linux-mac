using System.Text.Json;
using PocketMC.App.ViewModels;
using PocketMC.Core.Models;
using PocketMC.Infrastructure.Services;

namespace PocketMC.Tests;

public sealed class DashboardVisibilityTests
{
    [Fact]
    public async Task Hiding_running_instance_preserves_data_metrics_and_survives_restart()
    {
        var root = Directory.CreateTempSubdirectory("pocketmc-hidden-");
        try
        {
            var settings = new SettingsService(root.FullName);
            settings.Settings.CustomDataRoot = root.FullName;
            settings.Load();
            var store = new InstanceService(settings);
            var server = await store.CreateInstanceAsync("Survival", EngineType.VanillaJava, "1.20.1");
            var marker = Path.Combine(server.Path, "world-marker");
            await File.WriteAllTextAsync(marker, "save");

            var dashboard = new DashboardInstanceListViewModel(store);
            await dashboard.LoadInstancesAsync();
            var card = Assert.Single(dashboard.Instances);
            card.UpdateState("Online");
            await dashboard.ToggleHiddenAsync(card);
            Assert.Empty(dashboard.Instances);
            Assert.Equal(1, dashboard.HiddenCount);
            Assert.True(dashboard.HasOnlyHiddenInstances);
            Assert.False(dashboard.HasNoInstances);
            Assert.True(Assert.Single(dashboard.AllInstances).IsRunning);
            Assert.Equal("save", await File.ReadAllTextAsync(marker));
            dashboard.ShowAllInstances = true;
            Assert.Same(card, Assert.Single(dashboard.Instances));
            await dashboard.LoadInstancesAsync();
            Assert.Same(card, Assert.Single(dashboard.Instances));
            Assert.True(card.IsRunning);

            var reopened = new DashboardInstanceListViewModel(new InstanceService(settings));
            await reopened.LoadInstancesAsync();
            Assert.Empty(reopened.Instances);
            Assert.True(reopened.ShowVisibilityFilter);
            reopened.ShowAllInstances = true;
            var restored = Assert.Single(reopened.Instances);
            Assert.True(restored.IsHidden);
            Assert.Equal(server.Id, restored.Id);
            await reopened.ToggleHiddenAsync(restored);
            reopened.ShowAllInstances = false;
            Assert.False(reopened.ShowVisibilityFilter);
            Assert.Same(restored, Assert.Single(reopened.Instances));
            Assert.False(Assert.Single(await new InstanceService(settings).ListInstancesAsync()).IsHidden);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Older_metadata_without_visibility_flag_is_visible()
        => Assert.False(JsonSerializer.Deserialize<ServerInstance>("{}")!.IsHidden);
}
