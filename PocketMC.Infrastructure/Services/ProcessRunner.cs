using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using PocketMC.Core.Models;
using PocketMC.Core.Services;

namespace PocketMC.Infrastructure.Services
{
    public class ProcessRunner : IProcessRunner
    {
        private readonly IJavaService _javaService;
        private readonly IPHPService _phpService;
        private readonly IConsoleLogService _logService;
        private readonly InstanceOperationCoordinator _coordinator;
        private readonly ConcurrentDictionary<string, RunningInstanceInfo> _runningInstances = new();
        private readonly ConcurrentDictionary<string, string> _states = new();

        public event Action<string, string>? StateChanged;

        public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(15);

        public ProcessRunner(
            IJavaService javaService,
            IPHPService phpService,
            IConsoleLogService logService,
            InstanceOperationCoordinator? coordinator = null)
        {
            _javaService = javaService;
            _phpService = phpService;
            _logService = logService;
            _coordinator = coordinator ?? new InstanceOperationCoordinator();
        }

        private class RunningInstanceInfo
        {
            public required Process Process { get; set; }
            public required string State { get; set; }
            public required int Pgid { get; set; }
            public required ServerInstance Instance { get; init; }
            public TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public DateTime LastStartAttempt { get; set; }
        }

        public async Task StartAsync(ServerInstance instance, bool isAutoRestart = false)
        {
            using var operation = await _coordinator.AcquireAsync(instance.Path);
            if (_runningInstances.ContainsKey(instance.Slug))
            {
                return; // Already running
            }

            _logService.ClearLogs(instance.Slug);
            TransitionState(instance.Slug, "Starting");

            try
            {
                InspectSessionLock(instance);

                string execPath = "";
                string arguments = "";

                if (instance.EngineType == EngineType.PocketMine)
                {
                    execPath = await _phpService.GetPHPExecutablePathAsync("8.2");
                    arguments = "PocketMine-MP.phar";
                }
                else if (instance.EngineType == EngineType.Bedrock)
                {
                    EnginePlatform.RequireBedrockHost();
                    execPath = Path.Combine(instance.Path, "bedrock_server");
                    arguments = "";
                }
                else if (instance.EngineType == EngineType.Pumpkin)
                {
                    PumpkinConfiguration.PrepareForLaunch(instance.Path);
                    execPath = Path.Combine(instance.Path, PumpkinProvider.GetExecutableFileName());
                    arguments = "";
                }
                else if (instance.EngineType == EngineType.Forge || instance.EngineType == EngineType.NeoForge)
                {
                    string javaVersion = InstanceUpdatePlanner.MapMinecraftVersionToJavaVersion(instance.EngineVersion).ToString();
                    execPath = await _javaService.GetJavaExecutablePathAsync(javaVersion);

                    // Check for modern Forge/NeoForge unix launch args file
                    var unixArgsFile = Directory.GetFiles(instance.Path, "unix_args.txt", SearchOption.AllDirectories).FirstOrDefault();
                    if (unixArgsFile != null)
                    {
                        string relativePath = Path.GetRelativePath(instance.Path, unixArgsFile);
                        arguments = $"{instance.JvmArgs} @{relativePath}";
                    }
                    else
                    {
                        // Fallback to legacy forge jar execution if installer didn't generate unix_args.txt
                        var forgeJars = Directory.GetFiles(instance.Path, "*.jar")
                            .Select(Path.GetFileName)
                            .Where(f => f != null && f.Contains("forge", StringComparison.OrdinalIgnoreCase) && !f.Contains("installer", StringComparison.OrdinalIgnoreCase))
                            .OrderByDescending(f => f!.Contains("universal", StringComparison.OrdinalIgnoreCase))
                            .ThenByDescending(f => f!.Contains("server", StringComparison.OrdinalIgnoreCase))
                            .ToList();

                        string chosenJar = forgeJars.FirstOrDefault() ?? "server.jar";
                        arguments = $"{instance.JvmArgs} -jar {chosenJar} nogui";
                    }
                }
                else
                {
                    string javaVersion = InstanceUpdatePlanner.MapMinecraftVersionToJavaVersion(instance.EngineVersion).ToString();
                    execPath = await _javaService.GetJavaExecutablePathAsync(javaVersion);
                    arguments = $"{instance.JvmArgs} -jar server.jar nogui";
                }

                if (instance.EngineType == EngineType.VanillaJava ||
                    instance.EngineType == EngineType.Fabric ||
                    instance.EngineType == EngineType.Paper)
                {
                    string jarPath = Path.Combine(instance.Path, "server.jar");
                    if (!File.Exists(jarPath))
                    {
                        _logService.WriteLog(instance.Slug, $"[PocketMC Engine] server.jar is missing. Downloading {instance.EngineType} Minecraft {instance.EngineVersion}...");
                        if (instance.EngineType == EngineType.VanillaJava)
                        {
                            await DownloadVanillaServerJarAsync(instance.EngineVersion, jarPath);
                        }
                        else if (instance.EngineType == EngineType.Fabric)
                        {
                            await DownloadFabricServerJarAsync(instance.EngineVersion, jarPath);
                        }
                        else if (instance.EngineType == EngineType.Paper)
                        {
                            await DownloadPaperServerJarAsync(instance.EngineVersion, jarPath);
                        }
                        _logService.WriteLog(instance.Slug, "[PocketMC Engine] server.jar downloaded successfully.");
                    }

                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = execPath,
                    Arguments = arguments,
                    WorkingDirectory = instance.Path,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                var process = new Process { StartInfo = startInfo };


                process.OutputDataReceived += (sender, args) =>
                {
                    if (args.Data != null)
                    {
                        _logService.WriteLog(instance.Slug, args.Data);
                    }
                };

                process.ErrorDataReceived += (sender, args) =>
                {
                    if (args.Data != null)
                    {
                        _logService.WriteLog(instance.Slug, args.Data);
                    }
                };

                var info = new RunningInstanceInfo
                {
                    Process = process,
                    State = "Starting",
                    Pgid = 0,
                    Instance = instance,
                    LastStartAttempt = DateTime.UtcNow
                };

                try
                {
                    process.Start();
                }
                catch
                {
                    process.Dispose();
                    throw;
                }
                info.Pgid = process.Id;
                info.State = "Running";
                _runningInstances[instance.Slug] = info;
                _coordinator.SetRunning(instance.Path, true);
                // Publish Running before starting observation, including for very short-lived children.
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                TransitionState(instance.Slug, "Running");
                _ = ObserveExitAsync(instance, info);
            }
            catch (Exception ex)
            {
                _runningInstances.TryRemove(instance.Slug, out _);
                _coordinator.SetRunning(instance.Path, false);
                _logService.WriteLog(instance.Slug, $"[PocketMC Engine] Failed to start server process: {ex.Message}");
                TransitionState(instance.Slug, "Crashed");
                throw;
            }
        }

        private async Task DownloadVanillaServerJarAsync(string mcVersion, string destinationPath)
        {
            using var client = new HttpClient();
            client.DefaultRequestHeaders.Add("User-Agent", "PocketMC-App");

            string manifestUrl = "https://launchermeta.mojang.com/mc/game/version_manifest.json";
            var manifestStr = await client.GetStringAsync(manifestUrl);
            using var manifestDoc = JsonDocument.Parse(manifestStr);
            var versions = manifestDoc.RootElement.GetProperty("versions");
            
            string? versionMetaUrl = null;
            foreach (var version in versions.EnumerateArray())
            {
                if (version.GetProperty("id").GetString() == mcVersion)
                {
                    versionMetaUrl = version.GetProperty("url").GetString();
                    break;
                }
            }

            if (string.IsNullOrEmpty(versionMetaUrl))
                throw new Exception($"Version {mcVersion} not found in Mojang manifest.");

            var metaStr = await client.GetStringAsync(versionMetaUrl);
            using var metaDoc = JsonDocument.Parse(metaStr);
            var serverDownloadUrl = metaDoc.RootElement
                .GetProperty("downloads")
                .GetProperty("server")
                .GetProperty("url")
                .GetString();

            if (string.IsNullOrEmpty(serverDownloadUrl))
                throw new Exception($"No server download found for Vanilla {mcVersion}.");

            using var response = await client.GetAsync(serverDownloadUrl, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            using var fs = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
            await response.Content.CopyToAsync(fs);
        }

        private async Task DownloadFabricServerJarAsync(string mcVersion, string destinationPath)
        {
            using var client = new HttpClient();
            client.DefaultRequestHeaders.Add("User-Agent", "PocketMC-App");

            string loaderVersion = "0.15.11";
            try
            {
                var loadersStr = await client.GetStringAsync("https://meta.fabricmc.net/v2/versions/loader");
                using var loadersDoc = JsonDocument.Parse(loadersStr);
                foreach (var item in loadersDoc.RootElement.EnumerateArray())
                {
                    if (item.GetProperty("stable").GetBoolean())
                    {
                        loaderVersion = item.GetProperty("version").GetString() ?? loaderVersion;
                        break;
                    }
                }
            }
            catch { }

            string installerVersion = "1.0.1";
            try
            {
                var installersStr = await client.GetStringAsync("https://meta.fabricmc.net/v2/versions/installer");
                using var installersDoc = JsonDocument.Parse(installersStr);
                foreach (var item in installersDoc.RootElement.EnumerateArray())
                {
                    if (item.GetProperty("stable").GetBoolean())
                    {
                        installerVersion = item.GetProperty("version").GetString() ?? installerVersion;
                        break;
                    }
                }
            }
            catch { }

            string url = $"https://meta.fabricmc.net/v2/versions/loader/{mcVersion}/{loaderVersion}/{installerVersion}/server/jar";
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            using var fs = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
            await response.Content.CopyToAsync(fs);
        }

        private async Task DownloadPaperServerJarAsync(string mcVersion, string destinationPath)
        {
            using var client = new HttpClient();
            client.DefaultRequestHeaders.Add("User-Agent", "PocketMC-App");

            string url = $"https://api.papermc.io/v2/projects/paper/versions/{mcVersion}";
            var responseStr = await client.GetStringAsync(url);
            using var doc = JsonDocument.Parse(responseStr);
            var builds = doc.RootElement.GetProperty("builds");
            
            int maxBuild = 0;
            foreach (var build in builds.EnumerateArray())
            {
                int b = build.GetInt32();
                if (b > maxBuild) maxBuild = b;
            }

            if (maxBuild == 0)
                throw new Exception($"No builds found for Paper version {mcVersion}.");

            string downloadUrl = $"https://api.papermc.io/v2/projects/paper/versions/{mcVersion}/builds/{maxBuild}/downloads/paper-{mcVersion}-{maxBuild}.jar";
            using var response = await client.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            using var fs = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
            await response.Content.CopyToAsync(fs);
        }

        private async Task ObserveExitAsync(ServerInstance instance, RunningInstanceInfo info)
        {
            // Only this observer removes the process and emits its terminal state.
            try
            {
                await info.Process.WaitForExitAsync().ConfigureAwait(false);
                int code = info.Process.ExitCode;
                lock (info)
                {
                    var finalState = info.State == "Stopping" || code == 0 ? "Stopped" : "Crashed";
                    info.State = finalState;
                    if (finalState == "Crashed")
                        _logService.WriteLog(instance.Slug, $"[PocketMC Engine] Server exited with code {code}.");
                    _coordinator.SetRunning(instance.Path, false);
                    // Announce the exit before a new owner can reserve this slug.
                    TransitionState(instance.Slug, finalState);
                    _runningInstances.TryRemove(new KeyValuePair<string, RunningInstanceInfo>(instance.Slug, info));
                    info.Process.Dispose();
                }
                info.Exited.TrySetResult();
            }
            catch (Exception ex)
            {
                _logService.WriteLog(instance.Slug, $"[PocketMC Engine] Could not observe process exit: {ex.Message}");
                info.Exited.TrySetException(ex);
            }
        }

        public async Task StopAsync(ServerInstance instance)
        {
            using var operation = await _coordinator.AcquireAsync(instance.Path);
            if (!_runningInstances.TryGetValue(instance.Slug, out var info)) return;
            lock (info)
            {
                if (info.State is "Stopped" or "Crashed") return;
                info.State = "Stopping";
                TransitionState(instance.Slug, "Stopping");
            }
            if (instance.EngineType is EngineType.VanillaJava or EngineType.Paper or EngineType.Fabric or EngineType.Forge or EngineType.NeoForge)
                await SendCommandAsync(instance, "save-all");
            await SendCommandAsync(instance, "stop");

            try { await info.Exited.Task.WaitAsync(ShutdownTimeout); }
            catch (TimeoutException)
            {
                _logService.WriteLog(instance.Slug, "[PocketMC Engine] Graceful stop timed out. Terminating the owned server process tree.");
                lock (info)
                {
                    if (info.State == "Stopping")
                    {
                        try { info.Process.Kill(entireProcessTree: true); }
                        catch (InvalidOperationException) { /* already exited */ }
                    }
                }
                await info.Exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }

        private void InspectSessionLock(ServerInstance instance)
        {
            try
            {
                if (Directory.Exists(instance.Path))
                {
                    var lockFile = Directory.GetFiles(instance.Path, "session.lock", SearchOption.AllDirectories).FirstOrDefault();
                    if (lockFile != null)
                    {
                        _logService.WriteLog(instance.Slug, $"[PocketMC Engine] Warning: {Path.GetRelativePath(instance.Path, lockFile)} already exists. PocketMC will not delete it automatically to prevent world corruption. If startup fails, ensure no other process is using this world.");
                    }
                }
            }
            catch (Exception ex)
            {
                _logService.WriteLog(instance.Slug, $"[PocketMC Engine] Warn: Failed to inspect session.lock: {ex.Message}");
            }
        }

        public System.Collections.Generic.IReadOnlyList<string> GetRunningSlugs()
        {
            return _runningInstances.Keys.ToList();
        }

        public async Task StopAllAsync()
        {
            await Task.WhenAll(_runningInstances.Values.Select(info => StopAsync(info.Instance)));
        }

        public Task SendCommandAsync(ServerInstance instance, string command)
        {
            if (_runningInstances.TryGetValue(instance.Slug, out var info))
            {
                try
                {
                    info.Process.StandardInput.WriteLine(command);
                    info.Process.StandardInput.Flush();
                }
                catch (Exception ex)
                {
                    _logService.WriteLog(instance.Slug, $"[PocketMC Engine] Failed to write command to stdin: {ex.Message}");
                }
            }
            else
            {
                _logService.WriteLog(instance.Slug, "[System] Cannot send command: Server instance is not running.");
            }
            return Task.CompletedTask;
        }

        public bool TryGetRunningInfo(string slug, out int pgid, out string state)
        {
            if (_runningInstances.TryGetValue(slug, out var info))
            {
                pgid = info.Pgid;
                state = info.State;
                return true;
            }

            _states.TryGetValue(slug, out var lastState);
            state = lastState ?? "Stopped";
            pgid = 0;
            return false;
        }

        public DateTime? GetSessionStartTime(string slug)
        {
            if (_runningInstances.TryGetValue(slug, out var info))
            {
                return info.LastStartAttempt;
            }
            return null;
        }

        private void TransitionState(string slug, string state)
        {
            _states[slug] = state;
            StateChanged?.Invoke(slug, state);
        }
    }
}
