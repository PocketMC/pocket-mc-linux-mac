using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security;
using System.Threading.Tasks;
using PocketMC.Core.Models;
using PocketMC.Infrastructure.Services;
using Xunit;

namespace PocketMC.Tests
{
    public class InstanceServiceTests : IDisposable
    {
        private readonly string _testTempDir;
        private readonly SettingsService _settingsService;
        private readonly InstanceService _instanceService;

        public InstanceServiceTests()
        {
            _testTempDir = Path.Combine(Path.GetTempPath(), "PocketMCTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_testTempDir);

            // Set up SettingsService pointing to this temp folder
            var settings = new Settings
            {
                CustomDataRoot = _testTempDir
            };

            _settingsService = new SettingsService(_testTempDir);
            // Manually set custom root to isolate tests
            _settingsService.Settings.CustomDataRoot = _testTempDir;
            _settingsService.Load(); // Re-creates subdirectory structures under testTempDir

            _instanceService = new InstanceService(_settingsService);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_testTempDir))
                {
                    Directory.Delete(_testTempDir, true);
                }
            }
            catch
            {
                // Clean up ignored
            }
        }

        [Fact]
        public async Task ATemporarilyUnavailableWorldIsNotForgottenOrReplaced()
        {
            var first = await _instanceService.CreateInstanceAsync("Travel", EngineType.Paper, "1.21");
            var disconnected = Path.Combine(_testTempDir, "disconnected");
            Directory.Move(first.Path, disconnected);
            Assert.Empty(await _instanceService.ListInstancesAsync());
            var reopened = new InstanceService(_settingsService);
            var other = await reopened.CreateInstanceAsync("Travel", EngineType.Paper, "1.21");
            Assert.NotEqual(first.Slug, other.Slug);
            Directory.Move(disconnected, first.Path);
            Assert.Contains(await reopened.ListInstancesAsync(), i => i.Id == first.Id);
        }

        [Fact]
        public async Task ReplacedWorldIsNotDeletedOrRenamedUsingAStaleRegistry()
        {
            var a = await _instanceService.CreateInstanceAsync("Old", EngineType.Paper, "1.21");
            var b = await _instanceService.CreateInstanceAsync("Other", EngineType.Paper, "1.21");
            File.Copy(Path.Combine(b.Path, "instance.json"), Path.Combine(a.Path, "instance.json"), true);
            await Assert.ThrowsAsync<InvalidOperationException>(() => _instanceService.DeleteInstanceAsync(a.Slug));
            await Assert.ThrowsAsync<InvalidOperationException>(() => _instanceService.RenameInstanceAsync(a.Slug, "New"));
            Assert.True(File.Exists(Path.Combine(a.Path, "instance.json")));
        }

        [Fact]
        public async Task ExportWorldAndSharingChoicesChangeTheActualArchive()
        {
            var instance = await _instanceService.CreateInstanceAsync("Portable", EngineType.Paper, "1.21");
            File.WriteAllText(Path.Combine(instance.Path, "server.properties"), "level-name=survival\nrcon.password=private-test-value");
            Directory.CreateDirectory(Path.Combine(instance.Path, "survival"));
            File.WriteAllText(Path.Combine(instance.Path, "survival", "level.dat"), "WORLD");
            Directory.CreateDirectory(Path.Combine(instance.Path, "plugins", "test"));
            File.WriteAllText(Path.Combine(instance.Path, "plugins", "test", "config.yml"), "private-test-value");
            var path = Path.Combine(_testTempDir, "portable.zip");
            await _instanceService.ExportInstanceAsync(instance.Slug, path, false, false);
            using (var share = ZipFile.OpenRead(path))
            {
                Assert.NotNull(share.GetEntry("manifest.json")); Assert.NotNull(share.GetEntry("pocket-mc.json"));
                Assert.Null(share.GetEntry("server/survival/level.dat")); Assert.Null(share.GetEntry("server/plugins/test/config.yml"));
                using var reader = new StreamReader(share.GetEntry("server/server.properties")!.Open());
                Assert.DoesNotContain("private-test-value", reader.ReadToEnd());
            }
            await _instanceService.ExportInstanceAsync(instance.Slug, path, true, true);
            using var full = ZipFile.OpenRead(path);
            Assert.NotNull(full.GetEntry("server/survival/level.dat")); Assert.NotNull(full.GetEntry("server/plugins/test/config.yml"));
            using var props = new StreamReader(full.GetEntry("server/server.properties")!.Open());
            Assert.Contains("private-test-value", props.ReadToEnd());
        }

        [Fact]
        public async Task ImportWindowsPackagePreservesWorldAndReadsPortableServerMetadata()
        {
            var zipPath = Path.Combine(_testTempDir, "from-windows.zip");
            using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                void Add(string path, string contents)
                {
                    using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                    writer.Write(contents);
                }
                Add("manifest.json", """{"exportVersion":"1.0","serverMeta":{"name":"Old name","description":"SMP"},"software":{"type":"Fabric","minecraftVersion":"1.21","loaderVersion":"0.16.0"},"runtime":{"type":"Java"}}""");
                Add("pocket-mc.json", """{"MinRamMb":768,"MaxRamMb":3072,"ServerPort":26669}""");
                Add("server/server.properties", "server-port=26669");
                Add("server/world/level.dat", "existing world");
                Add("meta/icon.png", "icon bytes");
            }
            var imported = await _instanceService.ImportInstanceAsync(zipPath, "Imported SMP");
            Assert.Equal(EngineType.Fabric, imported.EngineType);
            Assert.Equal("1.21", imported.EngineVersion); Assert.Equal("0.16.0", imported.LoaderVersion);
            Assert.Equal("SMP", imported.Description);
            Assert.Equal(26669, imported.ServerPort); Assert.Equal(3072, imported.MaxRamMb);
            Assert.Equal("existing world", File.ReadAllText(Path.Combine(imported.Path, "world", "level.dat")));
            Assert.True(File.Exists(Path.Combine(imported.Path, "server-icon.png")));
            Assert.False(Directory.Exists(Path.Combine(imported.Path, "server")));
            Assert.DoesNotContain("pocket-mc.json", Directory.GetFiles(imported.Path).Select(Path.GetFileName));
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task CreateInstance_GeneratesSlugAndDirectories()
        {
            var name = "My Awesome Server!!";
            var instance = await _instanceService.CreateInstanceAsync(name, EngineType.VanillaJava, "1.20.1");

            Assert.NotNull(instance);
            Assert.Equal("my-awesome-server", instance.Slug);
            Assert.True(Directory.Exists(instance.Path));
            Assert.True(File.Exists(Path.Combine(instance.Path, "instance.json")));

            var list = await _instanceService.ListInstancesAsync();
            Assert.Single(list);
            Assert.Equal(instance.Id, list[0].Id);
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task CreateInstance_ResolvesSlugCollisionsByAppendingSuffix()
        {
            var name = "Test Server";
            var inst1 = await _instanceService.CreateInstanceAsync(name, EngineType.VanillaJava, "1.20.1");
            var inst2 = await _instanceService.CreateInstanceAsync(name, EngineType.VanillaJava, "1.20.1");

            Assert.Equal("test-server", inst1.Slug);
            Assert.Equal("test-server-1", inst2.Slug);
            Assert.True(Directory.Exists(inst1.Path));
            Assert.True(Directory.Exists(inst2.Path));
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task DeleteInstance_RemovesDirectoriesAndCentralizedRegistry()
        {
            var name = "Delete Me";
            var instance = await _instanceService.CreateInstanceAsync(name, EngineType.VanillaJava, "1.20.1");
            Assert.True(Directory.Exists(instance.Path));

            await _instanceService.DeleteInstanceAsync(instance.Slug);
            Assert.False(Directory.Exists(instance.Path));

            var list = await _instanceService.ListInstancesAsync();
            Assert.Empty(list);
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task RenameInstance_UpdatesSlugAndMovesDirectories()
        {
            var instance = await _instanceService.CreateInstanceAsync("Old Name", EngineType.VanillaJava, "1.20.1");
            var oldPath = instance.Path;
            Assert.True(Directory.Exists(oldPath));

            var updated = await _instanceService.RenameInstanceAsync(instance.Slug, "New Cool Name");
            Assert.Equal("new-cool-name", updated.Slug);
            Assert.False(Directory.Exists(oldPath));
            Assert.True(Directory.Exists(updated.Path));

            var list = await _instanceService.ListInstancesAsync();
            Assert.Single(list);
            Assert.Equal("new-cool-name", list[0].Slug);
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task CloneInstance_CopiesAllFilesAndIncrementsSlug()
        {
            var original = await _instanceService.CreateInstanceAsync("Clone Base", EngineType.VanillaJava, "1.20.1");
            // Write a dummy file to the original path
            var dummyFile = Path.Combine(original.Path, "world.txt");
            await File.WriteAllTextAsync(dummyFile, "world_data");

            var clone = await _instanceService.CloneInstanceAsync(original.Slug, "Clone Base");
            Assert.Equal("clone-base-1", clone.Slug);
            Assert.True(Directory.Exists(clone.Path));

            var cloneDummyFile = Path.Combine(clone.Path, "world.txt");
            Assert.True(File.Exists(cloneDummyFile));
            Assert.Equal("world_data", await File.ReadAllTextAsync(cloneDummyFile));

            var list = await _instanceService.ListInstancesAsync();
            Assert.Equal(2, list.Count);
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task ZipSlip_ThrowsSecurityExceptionAndCleansUp()
        {
            var zipPath = Path.Combine(_testTempDir, "malicious.zip");

            // Create a malicious zip file with a path traversal entry
            using (var fs = new FileStream(zipPath, FileMode.Create))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("../../../escaped_file.txt");
                using (var writer = new StreamWriter(entry.Open()))
                {
                    writer.Write("exploit payload");
                }
            }

            // Assert import fails due to Zip Slip protection
            var exception = await Assert.ThrowsAsync<SecurityException>(() =>
                _instanceService.ImportInstanceAsync(zipPath, "Malicious")
            );

            Assert.Contains("Zip Slip detected", exception.Message);

            // Assert the created directory was cleaned up and does not persist
            var instancesRoot = _settingsService.GetInstancesDirectory();
            var targetDir = Path.Combine(instancesRoot, "malicious");
            Assert.False(Directory.Exists(targetDir));
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task ExportAndImport_SucceedsCleanly()
        {
            var original = await _instanceService.CreateInstanceAsync("Export Import Test", EngineType.VanillaJava, "1.20.1");
            var dummyFile = Path.Combine(original.Path, "server.properties");
            await File.WriteAllTextAsync(dummyFile, "difficulty=hard");

            var zipPath = Path.Combine(_testTempDir, "export.zip");
            await _instanceService.ExportInstanceAsync(original.Slug, zipPath);
            Assert.True(File.Exists(zipPath));

            // Import into a new instance
            var imported = await _instanceService.ImportInstanceAsync(zipPath, "Imported Server");
            Assert.NotNull(imported);
            Assert.Equal("imported-server", imported.Slug);
            Assert.True(Directory.Exists(imported.Path));

            var importedFile = Path.Combine(imported.Path, "server.properties");
            Assert.True(File.Exists(importedFile));
            Assert.Equal("difficulty=hard", await File.ReadAllTextAsync(importedFile));
            Assert.Equal(original.EngineType, imported.EngineType);
            Assert.Equal(original.EngineVersion, imported.EngineVersion);
        }
    }
}
