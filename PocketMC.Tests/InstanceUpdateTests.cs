using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Services;
using Xunit;

namespace PocketMC.Tests
{
    public class InstanceUpdateTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task StaleIdentityOrFailedRealRegistryWriteNeverCommitsNewEngine(bool reuseSlug)
        {
            var dir = Directory.CreateTempSubdirectory("pocket-registry-");
            try
            {
                var settings = new SettingsService(dir.FullName);
                settings.Settings.CustomDataRoot = dir.FullName;
                var registry = new InstanceService(settings);
                var original = await registry.CreateInstanceAsync("Keep world", EngineType.Paper, "1.20.4");
                var plan = await new InstanceUpdatePlanner().BuildPlanAsync(original, "1.21.1");
                var instance = original;
                if (reuseSlug)
                {
                    await registry.DeleteInstanceAsync(original.Slug);
                    instance = await registry.CreateInstanceAsync(original.Name, EngineType.Paper, "1.20.4");
                    Assert.NotEqual(original.Id, instance.Id);
                }
                else
                {
                    // Simulate a nonwritable registry destination, including on root-owned CI.
                    var registryPath = Path.Combine(dir.FullName, "instances.json");
                    File.Move(registryPath, registryPath + ".saved");
                    Directory.CreateDirectory(registryPath);
                }
                var jar = Path.Combine(instance.Path, "server.jar");
                File.WriteAllText(jar, "original");
                var stage = Directory.CreateDirectory(Path.Combine(dir.FullName, "fabricated-update"));
                var nextJar = Path.Combine(stage.FullName, "server.jar");
                File.WriteAllText(nextJar, "new");
                var result = await new InstanceUpdateApplier(new FakeRunner(), registry, new InstanceOperationCoordinator())
                    .ApplyAsync(plan, new InstanceUpdateStagedArtifacts { StagingDirectory = stage.FullName, ServerArtifactPath = nextJar });
                Assert.False(result.Success);
                Assert.Equal("original", File.ReadAllText(jar));
                Assert.Equal("1.20.4", Assert.Single(await registry.ListInstancesAsync()).EngineVersion);
                Assert.Equal("1.20.4", JsonSerializer.Deserialize<ServerInstance>(File.ReadAllText(Path.Combine(instance.Path, "instance.json")))!.EngineVersion);
            }
            finally { dir.Delete(true); }
        }

        [Fact]
        public async Task UpdateRetainsNetworkHeapSchedulesAndWorldAndCanTakeCoordinatedBackup()
        {
            var dir = Directory.CreateTempSubdirectory("pocket-update-");
            try
            {
                var settings = new SettingsService(dir.FullName);
                settings.Load();
                settings.Settings.CustomDataRoot = dir.FullName;
                var service = new InstanceService(settings);
                var instance = await service.CreateInstanceAsync("Parity Test", EngineType.VanillaJava, "1.20.4");
                instance.ServerPort = 26661; instance.MinRamMb = 768; instance.MaxRamMb = 3072;
                instance.RebootSchedule = new RebootScheduleSettings { Enabled = true, IntervalHours = 7 };
                instance.EnableAutoRestart = true;
                await service.SaveInstanceAsync(instance);
                File.WriteAllText(Path.Combine(instance.Path, "world-save.txt"), "untouched");
                var plan = await new InstanceUpdatePlanner().BuildPlanAsync(instance, "1.21");
                var staging = Directory.CreateDirectory(Path.Combine(instance.Path, ".staged"));
                string artifact = Path.Combine(staging.FullName, "server.jar");
                File.WriteAllText(artifact, "new-jar");
                var coord = new InstanceOperationCoordinator();
                var backup = new CoordinatedBackup(coord);
                var result = await new InstanceUpdateApplier(new FakeRunner(), service, coord, backup)
                    .ApplyAsync(plan, new InstanceUpdateStagedArtifacts { StagingDirectory = staging.FullName, ServerArtifactPath = artifact })
                    .WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(result.Success, result.ErrorMessage);
                Assert.True(backup.Called);
                var saved = (await service.ListInstancesAsync()).Single(x => x.Id == instance.Id);
                Assert.Equal("1.21", saved.EngineVersion);
                Assert.Equal(26661, saved.ServerPort);
                Assert.Equal(768, saved.MinRamMb); Assert.Equal(3072, saved.MaxRamMb);
                Assert.True(saved.EnableAutoRestart); Assert.Equal(7, saved.RebootSchedule?.IntervalHours);
                Assert.Equal("untouched", File.ReadAllText(Path.Combine(instance.Path, "world-save.txt")));
            }
            finally { dir.Delete(recursive: true); }
        }

        private sealed class CoordinatedBackup(InstanceOperationCoordinator coordinator) : IBackupService
        {
            public bool Called { get; private set; }
            public async Task<BackupMetadataEntry> CreateBackupAsync(ServerInstance instance, BackupTrigger trigger, string? label = null,
                string? notes = null, Action<string>? onProgress = null, IProgress<double>? progress = null)
            {
                using var lease = await coordinator.AcquireAsync(instance.Path);
                Called = true;
                return new BackupMetadataEntry();
            }
            public Task RestoreBackupAsync(ServerInstance instance, string backupZipPath, Action<string>? onProgress = null,
                IProgress<double>? progress = null) => throw new NotSupportedException();
            public bool? VerifyBackupIntegrity(ServerInstance instance, string fileName, string? zipPath = null) => null;
        }

        [Fact]
        public async Task InstanceUpdatePlanner_PlansTargetVersionCorrectly()
        {
            var planner = new InstanceUpdatePlanner();
            var instance = new ServerInstance
            {
                Id = Guid.NewGuid(),
                Name = "TestServer",
                Slug = "test-server",
                Path = "/tmp/test-server",
                EngineType = EngineType.Paper,
                EngineVersion = "1.20.4"
            };

            var plan = await planner.BuildPlanAsync(instance, "1.21");

            Assert.Equal("1.20.4", plan.CurrentVersion);
            Assert.Equal("1.21", plan.TargetVersion);
            Assert.Equal(17, plan.CurrentRequiredJavaVersion);
            Assert.Equal(21, plan.TargetRequiredJavaVersion);
            Assert.Contains("Java 17 -> Java 21", plan.RuntimeChangeText);
            Assert.Equal("server.jar", plan.ServerArtifactFileName);
        }

        [Fact]
        public async Task InstanceUpdatePlanner_HandlesPocketMineAndBedrock()
        {
            var planner = new InstanceUpdatePlanner();
            var pmInstance = new ServerInstance
            {
                Id = Guid.NewGuid(),
                Name = "PMServer",
                Slug = "pm-server",
                Path = "/tmp/pm-server",
                EngineType = EngineType.PocketMine,
                EngineVersion = "5.10.0"
            };

            var plan = await planner.BuildPlanAsync(pmInstance, "5.11.0");
            Assert.Equal("PocketMine-MP.phar", plan.ServerArtifactFileName);
            Assert.Contains("PHP", plan.RuntimeChangeText);

            var bdsInstance = new ServerInstance
            {
                Id = Guid.NewGuid(),
                Name = "BdsServer",
                Slug = "bds-server",
                Path = "/tmp/bds-server",
                EngineType = EngineType.Bedrock,
                EngineVersion = "1.20.80.01"
            };

            var bdsPlan = await planner.BuildPlanAsync(bdsInstance, "1.21.0.03");
            Assert.Equal("bedrock-server.zip", bdsPlan.ServerArtifactFileName);
        }

        [Fact]
        public async Task InstanceUpdatePlanner_PlansForgeAndNeoForgeAsInstallerJar()
        {
            var planner = new InstanceUpdatePlanner();
            var forgeInstance = new ServerInstance
            {
                Id = Guid.NewGuid(),
                Name = "ForgeServer",
                Slug = "forge-server",
                Path = "/tmp/forge-server",
                EngineType = EngineType.Forge,
                EngineVersion = "1.20.1"
            };

            var forgePlan = await planner.BuildPlanAsync(forgeInstance, "1.20.2");
            Assert.Equal("installer.jar", forgePlan.ServerArtifactFileName);

            var neoForgeInstance = new ServerInstance
            {
                Id = Guid.NewGuid(),
                Name = "NeoForgeServer",
                Slug = "neoforge-server",
                Path = "/tmp/neoforge-server",
                EngineType = EngineType.NeoForge,
                EngineVersion = "1.20.4"
            };

            var neoForgePlan = await planner.BuildPlanAsync(neoForgeInstance, "1.21");
            Assert.Equal("installer.jar", neoForgePlan.ServerArtifactFileName);
        }

        [Fact]
        public void InstanceFileTransaction_CommitsReplacementsAtomically()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"pocketmc-test-tx-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                string targetFile = Path.Combine(tempDir, "server.jar");
                File.WriteAllText(targetFile, "ORIGINAL_SERVER_JAR_CONTENT");

                string stagedDir = Path.Combine(tempDir, ".staging");
                Directory.CreateDirectory(stagedDir);
                string stagedFile = Path.Combine(stagedDir, "new-server.jar");
                File.WriteAllText(stagedFile, "UPDATED_SERVER_JAR_CONTENT");

                var replacements = new[]
                {
                    new InstanceFileTransaction.Replacement(stagedFile, "server.jar")
                };

                InstanceFileTransaction.Commit(tempDir, replacements);

                Assert.True(File.Exists(targetFile));
                Assert.Equal("UPDATED_SERVER_JAR_CONTENT", File.ReadAllText(targetFile));
                Assert.False(File.Exists(Path.Combine(tempDir, ".pocketmc-file-transaction.json")));
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }
            }
        }

        [Fact]
        public void InstanceFileTransaction_RecoversInterruptedTransaction()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"pocketmc-test-recover-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                string targetFile = Path.Combine(tempDir, "server.jar");
                File.WriteAllText(targetFile, "BROKEN_NEW_CONTENT");

                string rollbackDir = Path.Combine(tempDir, ".pocketmc-rollback-test");
                Directory.CreateDirectory(rollbackDir);
                string backupFile = Path.Combine(rollbackDir, "0");
                File.WriteAllText(backupFile, "PRESERVED_ORIGINAL_CONTENT");

                // Create uncommitted journal simulating crash mid-operation
                var journal = new InstanceFileTransaction.Journal(new System.Collections.Generic.List<InstanceFileTransaction.Entry>
                {
                    new InstanceFileTransaction.Entry("server.jar", ".pocketmc-rollback-test/0", true)
                }, Committed: false);

                string journalPath = Path.Combine(tempDir, ".pocketmc-file-transaction.json");
                File.WriteAllText(journalPath, JsonSerializer.Serialize(journal));

                // Execute recovery
                bool recovered = InstanceFileTransaction.Recover(tempDir);

                Assert.True(recovered);
                Assert.Equal("PRESERVED_ORIGINAL_CONTENT", File.ReadAllText(targetFile));
                Assert.False(File.Exists(journalPath));
                Assert.False(Directory.Exists(rollbackDir));
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }
            }
        }

        private class FailingRegistryInstanceService : IInstanceService
        {
            private readonly ServerInstance _instance;
            public FailingRegistryInstanceService(ServerInstance instance) => _instance = instance;

            public Task<System.Collections.Generic.List<ServerInstance>> ListInstancesAsync() => Task.FromResult(new System.Collections.Generic.List<ServerInstance> { _instance });
            public Task<ServerInstance> CreateInstanceAsync(string name, EngineType engineType, string version) => throw new NotImplementedException();
            public Task DeleteInstanceAsync(string slug) => throw new NotImplementedException();
            public Task<ServerInstance> RenameInstanceAsync(string slug, string newName) => throw new NotImplementedException();
            public Task<ServerInstance> CloneInstanceAsync(string slug, string newName) => throw new NotImplementedException();
            public Task ExportInstanceAsync(string slug, string targetZipPath) => throw new NotImplementedException();
            public Task<ServerInstance> ImportInstanceAsync(string sourceZipPath, string? newName = null) => throw new NotImplementedException();
            public Task SaveInstanceAsync(ServerInstance instance) => throw new IOException("Registry disk full / persistence failure simulated.");
        }

        private class FakeRunner : Core.Services.IProcessRunner
        {
            public event Action<string, string>? StateChanged;
            public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(5);
            public Task StartAsync(ServerInstance instance, bool isAutoRestart = false) => Task.CompletedTask;
            public Task StopAsync(ServerInstance instance) => Task.CompletedTask;
            public Task StopAllAsync() => Task.CompletedTask;
            public Task SendCommandAsync(ServerInstance instance, string command) => Task.CompletedTask;
            public bool TryGetRunningInfo(string slug, out int pid, out string state)
            {
                pid = 0;
                state = "Stopped";
                return false;
            }
            public DateTime? GetSessionStartTime(string slug) => null;
            public System.Collections.Generic.IReadOnlyList<string> GetRunningSlugs() => Array.Empty<string>();
        }

        [Fact]
        public async Task InstanceUpdateApplier_WhenRegistryPersistenceFails_RollsBackArtifactReplacement()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"pocketmc-rollback-reg-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                string targetJar = Path.Combine(tempDir, "server.jar");
                File.WriteAllText(targetJar, "ORIGINAL_SERVER_JAR");

                string stagedDir = Path.Combine(tempDir, ".staging");
                Directory.CreateDirectory(stagedDir);
                string stagedJar = Path.Combine(stagedDir, "new-server.jar");
                File.WriteAllText(stagedJar, "NEW_SERVER_JAR");

                var instance = new ServerInstance
                {
                    Id = Guid.NewGuid(),
                    Name = "TestRollback",
                    Slug = "test-rollback",
                    Path = tempDir,
                    EngineType = EngineType.Paper,
                    EngineVersion = "1.20.4"
                };

                var plan = new InstanceUpdatePlan
                {
                    OperationId = Guid.NewGuid(),
                    InstanceId = instance.Id,
                    InstanceSlug = instance.Slug,
                    InstancePath = tempDir,
                    CurrentEngineType = EngineType.Paper,
                    CurrentVersion = "1.20.4",
                    TargetEngineType = EngineType.Paper,
                    TargetVersion = "1.21",
                    ServerArtifactFileName = "server.jar"
                };

                var stagedArtifacts = new InstanceUpdateStagedArtifacts
                {
                    StagingDirectory = stagedDir,
                    ServerArtifactPath = stagedJar
                };

                var runner = new FakeRunner();
                var failingService = new FailingRegistryInstanceService(instance);
                var coordinator = new InstanceOperationCoordinator();
                var applier = new InstanceUpdateApplier(runner, failingService, coordinator);

                var result = await applier.ApplyAsync(plan, stagedArtifacts);

                Assert.False(result.Success);
                Assert.True(result.RestoredFromRollback);
                Assert.Equal("ORIGINAL_SERVER_JAR", File.ReadAllText(targetJar));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        [Fact]
        public async Task InstanceOperationCoordinator_BlocksConcurrentAcquire()
        {
            var coordinator = new InstanceOperationCoordinator();
            string testDir = Path.Combine(Path.GetTempPath(), $"pocketmc-coord-{Guid.NewGuid():N}");
            Directory.CreateDirectory(testDir);

            try
            {
                using var handle1 = await coordinator.AcquireAsync(testDir);

                // Trying to acquire with short timeout should fail or block
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromMilliseconds(100));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                {
                    await coordinator.AcquireAsync(testDir, cancellationToken: cts.Token);
                });
            }
            finally
            {
                if (Directory.Exists(testDir))
                {
                    Directory.Delete(testDir, true);
                }
            }
        }

        private class RecordingHandler : System.Net.Http.HttpMessageHandler
        {
            public System.Collections.Generic.List<string> RequestedUrls { get; } = new();

            protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
            {
                var url = request.RequestUri!.ToString();
                RequestedUrls.Add(url);

                if (url.Contains("meta.fabricmc.net/v2/versions/loader"))
                {
                    return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new System.Net.Http.StringContent("[{\"version\":\"0.15.11\",\"stable\":true}]")
                    });
                }

                if (url.Contains("meta.fabricmc.net/v2/versions/installer"))
                {
                    return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new System.Net.Http.StringContent("[{\"version\":\"1.0.1\",\"stable\":true}]")
                    });
                }

                if (url.Contains("files.minecraftforge.net") || url.Contains("promotions_slim.json"))
                {
                    return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new System.Net.Http.StringContent("{\"promos\":{\"1.20.1-recommended\":\"47.2.0\"}}")
                    });
                }

                if (url.Contains("meta.prismlauncher.org/v1/net.neoforged/index.json"))
                {
                    return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new System.Net.Http.StringContent("{\"versions\":[{\"requires\":[{\"uid\":\"net.minecraft\",\"equals\":\"1.20.4\"}],\"version\":\"20.4.80-beta\"}]}")
                    });
                }

                // Default fake binary download
                return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.ByteArrayContent(new byte[] { 1, 2, 3, 4, 5 })
                });
            }
        }

        [Fact]
        public async Task InstanceArtifactStager_FabricUpdate_NeverDownloadsPaper()
        {
            var handler = new RecordingHandler();
            var httpClient = new System.Net.Http.HttpClient(handler);
            var stager = new InstanceArtifactStager(httpClient);

            string tempDir = Path.Combine(Path.GetTempPath(), $"pocketmc-fabric-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var plan = new InstanceUpdatePlan
                {
                    OperationId = Guid.NewGuid(),
                    InstanceId = Guid.NewGuid(),
                    InstanceSlug = "fabric-instance",
                    InstancePath = tempDir,
                    CurrentEngineType = EngineType.Fabric,
                    CurrentVersion = "1.20.1",
                    TargetEngineType = EngineType.Fabric,
                    TargetVersion = "1.20.2",
                    ServerArtifactFileName = "server.jar"
                };

                var staged = await stager.StageAsync(plan);

                Assert.True(File.Exists(staged.ServerArtifactPath));
                Assert.DoesNotContain(handler.RequestedUrls, u => u.Contains("papermc.io"));
                Assert.Contains(handler.RequestedUrls, u => u.Contains("meta.fabricmc.net"));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        [Fact]
        public async Task InstanceArtifactStager_ForgeUpdate_NeverDownloadsPaper()
        {
            var handler = new RecordingHandler();
            var httpClient = new System.Net.Http.HttpClient(handler);
            var stager = new InstanceArtifactStager(httpClient);

            string tempDir = Path.Combine(Path.GetTempPath(), $"pocketmc-forge-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var plan = new InstanceUpdatePlan
                {
                    OperationId = Guid.NewGuid(),
                    InstanceId = Guid.NewGuid(),
                    InstanceSlug = "forge-instance",
                    InstancePath = tempDir,
                    CurrentEngineType = EngineType.Forge,
                    CurrentVersion = "1.20.1",
                    TargetEngineType = EngineType.Forge,
                    TargetVersion = "1.20.1",
                    ServerArtifactFileName = "installer.jar"
                };

                var staged = await stager.StageAsync(plan);

                Assert.True(File.Exists(staged.ServerArtifactPath));
                Assert.DoesNotContain(handler.RequestedUrls, u => u.Contains("papermc.io"));
                Assert.Contains(handler.RequestedUrls, u => u.Contains("minecraftforge.net"));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        [Fact]
        public async Task InstanceArtifactStager_NeoForgeUpdate_NeverDownloadsPaper()
        {
            var handler = new RecordingHandler();
            var httpClient = new System.Net.Http.HttpClient(handler);
            var stager = new InstanceArtifactStager(httpClient);

            string tempDir = Path.Combine(Path.GetTempPath(), $"pocketmc-neoforge-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var plan = new InstanceUpdatePlan
                {
                    OperationId = Guid.NewGuid(),
                    InstanceId = Guid.NewGuid(),
                    InstanceSlug = "neoforge-instance",
                    InstancePath = tempDir,
                    CurrentEngineType = EngineType.NeoForge,
                    CurrentVersion = "1.20.4",
                    TargetEngineType = EngineType.NeoForge,
                    TargetVersion = "1.20.4",
                    ServerArtifactFileName = "installer.jar"
                };

                var staged = await stager.StageAsync(plan);

                Assert.True(File.Exists(staged.ServerArtifactPath));
                Assert.DoesNotContain(handler.RequestedUrls, u => u.Contains("papermc.io"));
                Assert.Contains(handler.RequestedUrls, u => u.Contains("neoforged.net") || u.Contains("prismlauncher.org"));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        [Fact]
        public async Task InstanceArtifactStager_VanillaChecksumMismatch_ThrowsCryptographicException()
        {
            var handler = new RecordingHandler();
            // Provide a manifest pointing to a version with a bad sha1
            var customHandler = new ChecksumMismatchHandler();
            var httpClient = new System.Net.Http.HttpClient(customHandler);
            var stager = new InstanceArtifactStager(httpClient);

            string tempDir = Path.Combine(Path.GetTempPath(), $"pocketmc-corrupt-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var plan = new InstanceUpdatePlan
                {
                    OperationId = Guid.NewGuid(),
                    InstanceId = Guid.NewGuid(),
                    InstanceSlug = "corrupt-vanilla",
                    InstancePath = tempDir,
                    CurrentEngineType = EngineType.VanillaJava,
                    CurrentVersion = "1.20.4",
                    TargetEngineType = EngineType.VanillaJava,
                    TargetVersion = "1.20.4",
                    ServerArtifactFileName = "server.jar"
                };

                await Assert.ThrowsAsync<System.Security.Cryptography.CryptographicException>(async () =>
                {
                    await stager.StageAsync(plan);
                });
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        private class ChecksumMismatchHandler : System.Net.Http.HttpMessageHandler
        {
            protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
            {
                var url = request.RequestUri!.ToString();

                if (url.Contains("version_manifest.json"))
                {
                    return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new System.Net.Http.StringContent("{\"versions\":[{\"id\":\"1.20.4\",\"url\":\"https://example.com/1.20.4.json\"}]}")
                    });
                }

                if (url.Contains("1.20.4.json"))
                {
                    // Expected hash is "deadbeef", but we return bytes {1, 2, 3}
                    return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new System.Net.Http.StringContent("{\"downloads\":{\"server\":{\"url\":\"https://example.com/server.jar\",\"sha1\":\"0123456789abcdef0123456789abcdef01234567\"}}}")
                    });
                }

                return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.ByteArrayContent(new byte[] { 1, 2, 3, 4, 5 })
                });
            }
        }

        [Fact]
        public async Task InstanceOperationCoordinator_ThrowsIfRunningWhenRequiresStopped()
        {
            var coordinator = new InstanceOperationCoordinator();
            string testDir = Path.Combine(Path.GetTempPath(), $"pocketmc-coord-run-{Guid.NewGuid():N}");
            Directory.CreateDirectory(testDir);

            try
            {
                coordinator.SetRunning(testDir, true);

                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                {
                    await coordinator.AcquireAsync(testDir, requiresStopped: true);
                });

                coordinator.SetRunning(testDir, false);

                using var handle = await coordinator.AcquireAsync(testDir, requiresStopped: true);
                Assert.NotNull(handle);
            }
            finally
            {
                if (Directory.Exists(testDir))
                {
                    Directory.Delete(testDir, true);
                }
            }
        }
    }
}
