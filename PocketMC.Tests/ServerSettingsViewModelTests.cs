using System;
using System.IO;
using System.Threading.Tasks;
using PocketMC.App.ViewModels;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using Xunit;

namespace PocketMC.Tests
{
    public class FakeSettingsService : ISettingsService
    {
        public Settings Settings { get; set; } = new Settings();
        public string GetSettingsDirectory() => Path.GetTempPath();
        public string GetDataRoot() => Settings.CustomDataRoot ?? GetDefaultDataRoot();
        public string GetDefaultDataRoot() => Path.Combine(Path.GetTempPath(), ".pocketmc");
        public void SetDataRoot(string path)
        {
            Settings.CustomDataRoot = path;
            Settings.HasCompletedInitialSetup = true;
        }
        public string GetInstancesDirectory() => Path.Combine(GetDataRoot(), "Instances");
        public string GetBackupsDirectory() => Path.Combine(GetDataRoot(), "Backups");
        public string GetDownloadsDirectory() => Path.Combine(GetDataRoot(), "Downloads");
        public string GetCacheDirectory() => Path.Combine(GetDataRoot(), "Cache");
        public string GetLogsDirectory() => Path.Combine(GetDataRoot(), "Logs");
        public void Load() { }
        public void Save() { }
    }

    public class ServerSettingsViewModelTests
    {
        private sealed class CountingGeyserDetector : IGeyserDetector
        {
            public int Reads { get; private set; }
            public bool IsGeyserInstalled(string? path) { Reads++; return false; }
        }

        [Fact]
        public void Initialize_LoadsOneTime_AndExplicitSameInstanceRefreshReflectsDiskEdits()
        {
            var root = Directory.CreateTempSubdirectory("pocketmc-settings-init-");
            try
            {
                var instance = new ServerInstance { Slug = "garden", Name = "Garden", Path = root.FullName };
                var path = Path.Combine(root.FullName, "server.properties");
                File.WriteAllText(path, "motd=Original");
                var detector = new CountingGeyserDetector();
                var model = new ServerSettingsViewModel(new FakeInstanceService(), new FakeSettingsService(), geyserDetector: detector);
                model.Initialize(instance);
                Assert.Equal(1, detector.Reads);
                Assert.Equal("Original", model.Motd);
                File.WriteAllText(path, "motd=Changed outside the app");
                model.Initialize(instance);
                Assert.Equal(2, detector.Reads);
                Assert.Equal("Changed outside the app", model.Motd);
            }
            finally { root.Delete(true); }
        }

        [Fact]
        public async Task ServerSettingsViewModel_LoadSaveCancelDraftModel()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(tempDir);

            try
            {
                var propPath = Path.Combine(tempDir, "server.properties");
                File.WriteAllText(propPath, "motd=Initial MOTD\ndifficulty=easy\nserver-port=25565");

                var instance = new ServerInstance
                {
                    Name = "Settings Test",
                    Slug = "settings-test",
                    Path = tempDir,
                    JvmArgs = "-Xmx2G"
                };

                var instService = new FakeInstanceService();
                var settingsService = new FakeSettingsService();

                var vm = new ServerSettingsViewModel(instService, settingsService);
                vm.Initialize(instance);

                // 1. Verify initial load
                Assert.Equal("Initial MOTD", vm.Motd);
                Assert.Equal("easy", vm.Difficulty);
                Assert.Equal(25565, vm.ServerPort);
                Assert.Equal(2, vm.MaxRamGb);
                Assert.False(vm.HasUnsavedChanges);

                // 2. Edit properties (Stages in Draft)
                vm.Motd = "New MOTD";
                vm.Difficulty = "hard";
                vm.MaxRamGb = 4;
                Assert.True(vm.HasUnsavedChanges);

                // Read file to verify disk wasn't updated yet
                var diskContent = File.ReadAllText(propPath);
                Assert.Contains("motd=Initial MOTD", diskContent);

                // 3. Cancel Edits (should revert)
                vm.CancelCommand.Execute(null);
                Assert.Equal("Initial MOTD", vm.Motd);
                Assert.Equal("easy", vm.Difficulty);
                Assert.Equal(2, vm.MaxRamGb);
                Assert.False(vm.HasUnsavedChanges);

                // 4. Save Edits (should write to disk)
                vm.Motd = "Saved MOTD";
                vm.Difficulty = "normal";
                vm.Performance.MaxRam = 2304;
                vm.Performance.MinRam = 896;
                vm.Performance.AdvancedJvmArgs = "-XX:+UseG1GC";
                Assert.True(vm.HasUnsavedChanges);

                await vm.SaveCommand.ExecuteAsync(null);
                Assert.False(vm.HasUnsavedChanges);

                var diskContentAfterSave = File.ReadAllText(propPath);
                Assert.Contains("motd=Saved MOTD", diskContentAfterSave);
                Assert.Contains("difficulty=normal", diskContentAfterSave);
                Assert.Equal("-Xms896M -Xmx2304M -XX:+UseG1GC", instance.JvmArgs);
                vm.Initialize(instance);
                Assert.Equal(2304d, vm.Performance.MaxRam);
                Assert.Equal(896d, vm.Performance.MinRam);
                Assert.Equal("-XX:+UseG1GC", vm.Performance.AdvancedJvmArgs);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }
            }
        }
    }
}
