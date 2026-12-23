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
            _settingsService.Settings.CustomDataRoot = _testTempDir;
            _settingsService.Load();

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
