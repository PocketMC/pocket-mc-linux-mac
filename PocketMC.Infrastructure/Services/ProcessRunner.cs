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
        private readonly ISettingsService? _localSettings;
        private readonly IPHPService _phpService;
        private readonly IConsoleLogService _logService;
        private readonly InstanceOperationCoordinator _coordinator;
        private readonly InstanceArtifactStager _stager;
        private readonly BanSidecarService _bedrockBans = new();
        private readonly ConcurrentDictionary<string, RunningInstanceInfo> _runningInstances = new();
        private readonly ConcurrentDictionary<string, string> _states = new();

        public event Action<string, string>? StateChanged;

        public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(15);

        public ProcessRunner(
            IJavaService javaService,
            IPHPService phpService,
            IConsoleLogService logService,
            InstanceOperationCoordinator? coordinator = null, InstanceArtifactStager? stager = null, ISettingsService? localSettings = null)
        {
            _javaService = javaService;
            _phpService = phpService;
            _localSettings = localSettings;
            _logService = logService;
            _coordinator = coordinator ?? new InstanceOperationCoordinator();
            _stager = stager ?? new InstanceArtifactStager();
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
                await EnsureEnginePayloadAsync(instance);

                string execPath = "";
                string arguments = "";

                if (instance.EngineType == EngineType.PocketMine)
                {
                    execPath = await _phpService.GetPHPExecutablePathAsync(EnginePlatform.PocketMinePhpVersion(instance.EngineVersion));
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
                    execPath = await ResolveJavaAsync(instance);

                    // Check for modern Forge/NeoForge unix launch args file
                    var lib = Path.Combine(instance.Path, "libraries");
                    var unixArgsFile = Directory.Exists(lib) ? Directory.EnumerateFiles(lib, "unix_args.txt", SearchOption.AllDirectories).FirstOrDefault() : null;
                    if (unixArgsFile != null)
                    {
                        string relativePath = Path.GetRelativePath(instance.Path, unixArgsFile);
                        arguments = $"{instance.JvmArgs} \"@{relativePath}\"";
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
                        arguments = $"{instance.JvmArgs} -jar \"{chosenJar}\" nogui";
                    }
                }
                else
                {
                    execPath = await ResolveJavaAsync(instance);
                    arguments = $"{instance.JvmArgs} -jar server.jar nogui";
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
                        if(instance.EngineType is EngineType.Bedrock or EngineType.PocketMine &&
                            PlayerGamemodeLogParser.TryParse(args.Data,out var gamemode) && gamemode!=null)
                            _ = RememberGamemodeAsync(instance,gamemode);
                        if(instance.EngineType==EngineType.Bedrock && args.Data.Contains("Player connected:",StringComparison.OrdinalIgnoreCase))
                            _ = EnforcePersistedBedrockBanAsync(instance,process,args.Data);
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

        // Windows portable exports intentionally omit host-specific engine binaries. Restore
        // the selected host payload on first launch without overwriting imported worlds/config.
        private async Task RememberGamemodeAsync(ServerInstance instance,PlayerGamemodeChangeEvent change)
        {
            try { await PlayerGamemodeStore.RememberAsync(instance,change.PlayerName,change.Gamemode); }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
            { _logService.WriteLog(instance.Slug,"[PocketMC] Could not save confirmed player mode: "+ex.Message); }
        }

        private async Task EnforcePersistedBedrockBanAsync(ServerInstance instance, Process process, string line)
        {
            try
            {
                string? command=await _bedrockBans.GetReconnectKickAsync(instance.Path,line);
                if(command!=null && _runningInstances.TryGetValue(instance.Slug,out var current) && ReferenceEquals(current.Process,process) && !process.HasExited)
                    await process.StandardInput.WriteLineAsync(command);
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
            { _logService.WriteLog(instance.Slug,$"[PocketMC] Could not apply a Bedrock moderation rule: {ex.Message}"); }
        }

        private async Task<string> ResolveJavaAsync(ServerInstance instance)
        {
            string version = InstanceUpdatePlanner.MapMinecraftVersionToJavaVersion(instance.EngineVersion).ToString();
            if (_localSettings?.Settings.InstanceJavaOverrides.TryGetValue(instance.Id, out var custom) == true &&
                !string.IsNullOrWhiteSpace(custom))
            {
                if (!Path.IsPathFullyQualified(custom) || !File.Exists(custom) ||
                    !await _javaService.ValidateJavaRuntimeAsync(custom, version))
                    throw new InvalidOperationException($"This server needs Java {version}. Its custom executable is missing or incompatible; choose a valid Java executable in Server Settings or clear the override.");
                return custom;
            }
            return await _javaService.GetJavaExecutablePathAsync(version);
        }

        private async Task EnsureEnginePayloadAsync(ServerInstance instance)
        {
            string root = instance.Path;
            var type = instance.EngineType;
            var loader = type is EngineType.Forge or EngineType.NeoForge;
            if (type == EngineType.Bedrock) EnginePlatform.RequireBedrockHost();
            string name = type switch
            {
                EngineType.PocketMine => "PocketMine-MP.phar", EngineType.Bedrock => "bedrock_server",
                EngineType.Pumpkin => PumpkinProvider.GetExecutableFileName(), _ => "server.jar"
            };
            if (loader)
            {
                if (File.Exists(Path.Combine(root, "libraries", "unix_args.txt")) ||
                    (Directory.Exists(Path.Combine(root, "libraries")) && Directory.EnumerateFiles(Path.Combine(root, "libraries"), "unix_args.txt", SearchOption.AllDirectories).Any()) ||
                    Directory.EnumerateFiles(root, "*.jar").Any(f => Path.GetFileName(f).Contains("forge", StringComparison.OrdinalIgnoreCase) &&
                        !Path.GetFileName(f).Contains("installer", StringComparison.OrdinalIgnoreCase))) return;
            }
            else if (File.Exists(Path.Combine(root, name))) return;
            string staging = Path.Combine(root, $".pocketmc-staging-{Guid.NewGuid():N}");
            Directory.CreateDirectory(staging);
            try
            {
                _logService.WriteLog(instance.Slug, $"[PocketMC Engine] Downloading {type} {instance.EngineVersion} for this host…");
                string artifact = Path.Combine(staging, InstanceUpdatePlanner.ResolveArtifactName(type));
                await _stager.DownloadServerArtifactAsync(type, instance.EngineVersion, artifact, null, default, instance.LoaderVersion);
                if (type != EngineType.Bedrock && !loader)
                {
                    File.Move(artifact, Path.Combine(root, name), overwrite: false);
                    return;
                }
                var installed = Path.Combine(staging, "payload");
                Directory.CreateDirectory(installed);
                if (type == EngineType.Bedrock)
                {
                    System.IO.Compression.ZipFile.ExtractToDirectory(artifact, installed);
                    var binary = Path.Combine(installed, name);
                    if (!File.Exists(binary)) throw new InvalidDataException("Bedrock archive has no Linux server binary.");
                    if (OperatingSystem.IsLinux())
                        File.SetUnixFileMode(binary, File.GetUnixFileMode(binary) | UnixFileMode.UserExecute);
                }
                else
                {
                    var java = await ResolveJavaAsync(instance);
                    var start = new ProcessStartInfo(java) { WorkingDirectory = installed, UseShellExecute = false };
                    start.ArgumentList.Add("-Djava.awt.headless=true"); start.ArgumentList.Add("-jar");
                    start.ArgumentList.Add(artifact); start.ArgumentList.Add("--installServer");
                    using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start loader installer.");
                    await child.WaitForExitAsync();
                    if (child.ExitCode != 0 || (!Directory.EnumerateFiles(installed, "unix_args.txt", SearchOption.AllDirectories).Any() &&
                        !Directory.EnumerateFiles(installed, "*forge*.jar").Any()))
                        throw new InvalidDataException("The loader installer did not produce a runnable server.");
                }
                foreach (var file in Directory.EnumerateFiles(installed, "*", SearchOption.AllDirectories).OrderBy(p => Path.GetFileName(p) == name))
                {
                    var dest = Path.Combine(root, Path.GetRelativePath(installed, file));
                    if (File.Exists(dest)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Move(file, dest);
                }
            }
            finally { Directory.Delete(staging, true); }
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
