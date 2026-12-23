using System;
using System.IO;
using System.Threading.Tasks;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Services;
using Xunit;

namespace PocketMC.Tests
{
    public class ProcessRunnerTests : IDisposable
    {
        private readonly string _testTempDir;
        private readonly SettingsService _settingsService;
        private readonly ConsoleLogService _logService;
        private readonly MockJavaService _javaService;
        private readonly MockPHPService _phpService;
        private readonly ProcessRunner _runner;

        public ProcessRunnerTests()
        {
            _testTempDir = Path.Combine(Path.GetTempPath(), "ProcessRunnerTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_testTempDir);

            _settingsService = new SettingsService(_testTempDir);
            _settingsService.Load();
            _settingsService.Settings.CustomDataRoot = _testTempDir;

            _logService = new ConsoleLogService(_settingsService);
            _javaService = new MockJavaService();
            _phpService = new MockPHPService();
            
            _runner = new ProcessRunner(_javaService, _phpService, _logService);
            _runner.ShutdownTimeout = TimeSpan.FromSeconds(1); // Speed up tests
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
            catch { }
        }

        private class MockJavaService : IJavaService
        {
            public Task<string> GetJavaExecutablePathAsync(string version) => Task.FromResult("java");
            public Task<bool> ValidateJavaRuntimeAsync(string path, string version) => Task.FromResult(true);
            public Task ProvisionJavaRuntimeAsync(string version, IProgress<double>? progress = null) => Task.CompletedTask;
            public Task<bool> IsJavaRuntimeInstalledAsync(string version) => Task.FromResult(true);
            public Task DeleteJavaRuntimeAsync(string version) => Task.CompletedTask;
            public Task RegisterCustomJavaRuntimeAsync(string version, string path) => Task.CompletedTask;
        }

        private class MockPHPService : IPHPService
        {
            public string RuntimePath { get; set; } = "/bin/sh";
            public Task<string> GetPHPExecutablePathAsync(string version) { Assert.Equal("8.2", version); return Task.FromResult(RuntimePath); }
            public Task<bool> ValidatePHPRuntimeAsync(string path, string version) => Task.FromResult(true);
            public Task ProvisionPHPRuntimeAsync(string version, IProgress<double>? progress = null) => Task.CompletedTask;
        }

        private ServerInstance Server(string fixture, bool autoRestart = false)
        {
            File.WriteAllText(Path.Combine(_testTempDir, "PocketMine-MP.phar"), fixture);
            return new ServerInstance
            {
                Id = Guid.NewGuid(), Name = "Disposable engine", Slug = "test-server", Path = _testTempDir,
                EngineType = EngineType.PocketMine, EngineVersion = "5.27.0", EnableAutoRestart = autoRestart
            };
        }

        // Opt-in external-provider smoke. Downloads Mojang's official server; does not
        // accept the EULA, start a playable world, or enroll in multiplayer.
        private sealed class LiveVanillaFactAttribute : FactAttribute
        {
            public LiveVanillaFactAttribute()
            {
                if (Environment.GetEnvironmentVariable("POCKETMC_TEST_LIVE_VANILLA") != "1")
                    Skip = "Set POCKETMC_TEST_LIVE_VANILLA=1 with network access and Java 21 installed.";
            }
        }

        [Fact]
        public async Task SavedJavaOverrideSurvivesAppRestartIsHostLocalAndControlsLaunch()
        {
            if (OperatingSystem.IsWindows()) return;
            _settingsService.Save();
            var registry = new InstanceService(_settingsService);
            var instance = await registry.CreateInstanceAsync("Custom runtime", EngineType.Paper, "1.21.1");
            string java = Path.Combine(_testTempDir, "custom-java");
            File.WriteAllText(java, "#!/bin/sh\nif [ \"$1\" = -version ]; then echo 'openjdk version \"21.0.3\"' >&2; exit 0; fi\necho started > custom.marker\n");
            File.SetUnixFileMode(java, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.UserWrite);
            File.WriteAllText(Path.Combine(instance.Path, "server.jar"), "fixture");
            var settings = new PocketMC.App.ViewModels.ServerSettingsViewModel(registry, _settingsService);
            settings.Initialize(instance);
            settings.Performance.JavaPath = java;
            settings.Performance.MinRam = 775;
            await settings.SaveSettingsAsync();
            // Neither exported server metadata nor the portable instance registry contains host executable paths.
            Assert.DoesNotContain(java, File.ReadAllText(Path.Combine(instance.Path, "instance.json")));
            Assert.DoesNotContain(java, File.ReadAllText(Path.Combine(_testTempDir, "instances.json")));
            var reloaded = new SettingsService(_testTempDir);
            reloaded.Load();
            var reopenedRegistry = new InstanceService(reloaded);
            var reopenedInstance = Assert.Single(await reopenedRegistry.ListInstancesAsync());
            var reopenedUi = new PocketMC.App.ViewModels.ServerSettingsViewModel(reopenedRegistry, reloaded);
            reopenedUi.Initialize(reopenedInstance);
            Assert.Equal(java, reopenedUi.Performance.JavaPath);
            Assert.Equal(775, reopenedInstance.MinRamMb);

            var runner = new ProcessRunner(new JavaService(reloaded), _phpService, _logService, localSettings: reloaded);
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            runner.StateChanged += (_, state) => { if (state is "Stopped" or "Crashed") ended.TrySetResult(); };
            try
            {
                await runner.StartAsync(reopenedInstance);
                await ended.Task.WaitAsync(TimeSpan.FromSeconds(8));
                Assert.True(File.Exists(Path.Combine(instance.Path, "custom.marker")));
                File.WriteAllText(java, "#!/bin/sh\necho 'openjdk version \"17.0.2\"' >&2\n");
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.StartAsync(reopenedInstance));
                Assert.Contains("Java 21", ex.Message);
                reopenedUi.Performance.JavaPath = "";
                await reopenedUi.SaveSettingsAsync();
                reloaded.Load();
                Assert.False(reloaded.Settings.InstanceJavaOverrides.ContainsKey(reopenedInstance.Id));
            }
            finally { await runner.StopAllAsync(); }
        }

        [Fact]
        public async Task ServerProcessReappliesBedrockBanOnJoinEvenWithPlayerPageClosed()
        {
            if(!EnginePlatform.IsOfficialBedrockSupported) return;
            var instance = new ServerInstance { Name="Bedrock",Slug="fixture-bds",Path=_testTempDir,EngineType=EngineType.Bedrock,EngineVersion="fixture" };
            string exe=Path.Combine(_testTempDir,"bedrock_server");
            File.WriteAllText(exe,"#!/bin/sh\nprintf '%s\\n' '[2026-12-23 09:30:00:000 INFO] Player connected: Example Player, xuid: 123456'\nIFS= read -r cmd; printf '%s' \"$cmd\" > command-seen\n");
            File.SetUnixFileMode(exe,UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await new BanSidecarService().AddBanAsync(_testTempDir,"Example Player","fixture ban");
            var ended=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _runner.StateChanged+=(_,state)=> { if(state is "Stopped" or "Crashed") ended.TrySetResult(); };
            try
            {
                await _runner.StartAsync(instance);
                await ended.Task.WaitAsync(TimeSpan.FromSeconds(8));
                Assert.Equal("kick \"Example Player\" fixture ban",File.ReadAllText(Path.Combine(_testTempDir,"command-seen")));
            }
            finally { await _runner.StopAllAsync(); }
        }

        [LiveVanillaFact]
        [Trait("Category", "LiveEngine")]
        public async Task LiveVanillaReachesEulaGateWithoutAcceptingOnBehalfOfTheUser()
        {
            var instance = new ServerInstance { Id = Guid.NewGuid(), Name = "Disposable Vanilla", Slug = "live",
                EngineType = EngineType.VanillaJava, EngineVersion = "1.21.1", Path = _testTempDir, JvmArgs = "-Xms128M -Xmx512M" };
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _runner.StateChanged += (_, state) => { if (state is "Stopped" or "Crashed") completed.TrySetResult(); };
            try
            {
                await _runner.StartAsync(instance);
                await completed.Task.WaitAsync(TimeSpan.FromMinutes(2));
                Assert.Contains("eula=false", File.ReadAllText(Path.Combine(_testTempDir, "eula.txt")));
                Assert.True(File.Exists(Path.Combine(_testTempDir, "server.jar")));
                Assert.False(Directory.Exists(Path.Combine(_testTempDir, "world")));
            }
            finally { await _runner.StopAllAsync(); }
        }

        [Fact]
        public async Task ImportedPocketMineProvisionedOnFirstLaunchOnlyAndWorldRemainsUnchanged()
        {
            if (OperatingSystem.IsWindows()) return;
            var instance = new ServerInstance { Id = Guid.NewGuid(), Name = "From Windows", Slug = "imported",
                EngineType = EngineType.PocketMine, EngineVersion = "5.27.0", Path = _testTempDir };
            string world = Path.Combine(_testTempDir, "worlds", "original");
            Directory.CreateDirectory(world);
            File.WriteAllText(Path.Combine(world, "level.dat"), "unmodified world");
            var downloads = new FixtureDownloads();
            var runner = new ProcessRunner(_javaService, _phpService, _logService, stager: new InstanceArtifactStager(new HttpClient(downloads)));
            for (int run = 0; run < 2; run++)
            {
                await runner.StartAsync(instance);
                await runner.StopAsync(instance);
            }
            Assert.Equal(2, downloads.Requests);
            Assert.Equal("unmodified world", File.ReadAllText(Path.Combine(world, "level.dat")));
            Assert.Empty(Directory.GetDirectories(_testTempDir, ".pocketmc-staging-*"));
        }

        private sealed class FixtureDownloads : HttpMessageHandler
        {
            public int Requests { get; private set; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
            {
                Requests++;
                string content = req.RequestUri!.Host == "api.github.com"
                    ? """{"assets":[{"name":"PocketMine-MP.phar","browser_download_url":"https://fixtures.example/pm.phar"}]}"""
                    : "while read -r line; do [ \"$line\" = stop ] && exit 0; done";
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(content) });
            }
        }

        [Fact]
        public async Task StopAllWritesCommandsAndWaitsForTheOwnedChild()
        {
            if (OperatingSystem.IsWindows()) return;
            var instance = Server("while read -r line; do echo \"$line\" >> commands; [ \"$line\" = stop ] && exit 0; done");
            await _runner.StartAsync(instance);
            await _runner.SendCommandAsync(instance, "list");
            await _runner.StopAllAsync();
            Assert.Equal(new[] {"list", "stop"}, File.ReadAllLines(Path.Combine(_testTempDir, "commands")));
            Assert.Empty(_runner.GetRunningSlugs());
            Assert.False(_runner.TryGetRunningInfo(instance.Slug, out _, out var state));
            Assert.Equal("Stopped", state);
        }

        [Fact]
        public async Task UnresponsiveOwnedChildIsStoppedAfterGracePeriod()
        {
            if (OperatingSystem.IsWindows()) return;
            await _runner.StartAsync(Server("exec sleep 30"));
            await _runner.StopAllAsync();
            Assert.Empty(_runner.GetRunningSlugs());
        }

        [Fact]
        public async Task StartFailurePropagatesAndPreservesExistingWorldLock()
        {
            var instance = Server("exit 0");
            _phpService.RuntimePath = Path.Combine(_testTempDir, "absent-php");
            var path = Path.Combine(_testTempDir, "session.lock");
            File.WriteAllText(path, "existing");
            await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() => _runner.StartAsync(instance));
            Assert.Empty(_runner.GetRunningSlugs());
            Assert.Equal("existing", File.ReadAllText(path));
            Assert.False(File.Exists(Path.Combine(_testTempDir, "eula.txt")));
        }

        [Fact]
        public async Task ImmediateCrashIsReportedOnceAndLeavesRestartToLifecycleService()
        {
            if (OperatingSystem.IsWindows()) return;
            var instance = Server("exit 1", autoRestart: true);
            var states = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var crash = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _runner.StateChanged += (_, state) => { states.Enqueue(state); if (state == "Crashed") crash.TrySetResult(); };
            await _runner.StartAsync(instance);
            await crash.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new[] { "Starting", "Running", "Crashed" }, states.ToArray());
        }

        [Theory]
        [InlineData("v4.9.0","8.0")] [InlineData("5.27.0","8.2")] [InlineData("6.0.0","8.3")]
        public void PocketMineRuntimeUsesMatchingGeneration(string engine, string php) =>
            Assert.Equal(php, EnginePlatform.PocketMinePhpVersion(engine));

        [Theory]
        [InlineData("1.12.2",8)] [InlineData("1.16.4",8)] [InlineData("1.16.5",11)]
        [InlineData("1.17",17)] [InlineData("1.20.4",17)] [InlineData("1.20.5-pre1",21)]
        [InlineData("26.1",25)] [InlineData("snapshot",21)]
        public void RuntimeSelectionMatchesWindows(string version, int expected) =>
            Assert.Equal(expected, InstanceUpdatePlanner.MapMinecraftVersionToJavaVersion(version));

        [Theory]
        [InlineData(true, System.Runtime.InteropServices.Architecture.X64, true)]
        [InlineData(false, System.Runtime.InteropServices.Architecture.X64, false)]
        [InlineData(true, System.Runtime.InteropServices.Architecture.Arm64, false)]
        public void BedrockBinaryMatchesHost(bool linux, System.Runtime.InteropServices.Architecture architecture, bool expected) =>
            Assert.Equal(expected, EnginePlatform.SupportsBedrockHost(linux, architecture));
    }
}
