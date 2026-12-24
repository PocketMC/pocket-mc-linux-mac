using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PocketMC.Core.Models;
using PocketMC.Core.Services;

namespace PocketMC.Infrastructure.Services
{
    public class InstanceUpdateApplier
    {
        private static readonly string[] BedrockPreservedEntries =
        {
            "worlds",
            "behavior_packs",
            "resource_packs",
            "config",
            "server.properties",
            "eula.txt",
            "permissions.json",
            "allowlist.json"
        };

        private readonly IProcessRunner _processRunner;
        private readonly IInstanceService _instanceService;
        private readonly IJavaService? _javaService;
        private readonly IBackupService? _backupService;
        private readonly InstanceOperationCoordinator _coordinator;

        public InstanceUpdateApplier(
            IProcessRunner processRunner,
            IInstanceService instanceService,
            InstanceOperationCoordinator coordinator,
            IBackupService? backupService = null,
            IJavaService? javaService = null)
        {
            _processRunner = processRunner;
            _instanceService = instanceService;
            _coordinator = coordinator;
            _backupService = backupService;
            _javaService = javaService;
        }

        public async Task<InstanceUpdateApplyResult> ApplyAsync(
            InstanceUpdatePlan plan,
            InstanceUpdateStagedArtifacts stagedArtifacts,
            Action<string>? onStatus = null,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(plan);
            ArgumentNullException.ThrowIfNull(stagedArtifacts);

            bool Matches(ServerInstance i) => i.Id == plan.InstanceId &&
                i.Slug.Equals(plan.InstanceSlug, StringComparison.OrdinalIgnoreCase) &&
                Path.GetFullPath(i.Path) == Path.GetFullPath(plan.InstancePath) &&
                i.EngineType == plan.CurrentEngineType && i.EngineVersion == plan.CurrentVersion;
            InstanceUpdateApplyResult Stale() => new() { OperationId = plan.OperationId, Success = false,
                ErrorMessage = $"The selected instance '{plan.InstanceSlug}' changed or was removed. Refresh and plan the update again." };

            var instance = (await _instanceService.ListInstancesAsync()).FirstOrDefault(Matches);
            if (instance == null) return Stale();

            // Resolve installer output while the existing server remains intact. An installer
            // by itself is not a runnable Forge server.
            string? installedLoader = null;
            if (plan.TargetEngineType is EngineType.Forge or EngineType.NeoForge)
            {
                if (_javaService == null) throw new InvalidOperationException("The managed Java runtime is unavailable.");
                installedLoader = Path.Combine(stagedArtifacts.StagingDirectory, "installed-loader");
                Directory.CreateDirectory(installedLoader);
                var java = await _javaService.GetJavaExecutablePathAsync(plan.TargetRequiredJavaVersion.ToString());
                var start = new System.Diagnostics.ProcessStartInfo(java)
                {
                    WorkingDirectory = installedLoader, UseShellExecute = false, CreateNoWindow = true
                };
                start.ArgumentList.Add("-jar");
                start.ArgumentList.Add(Path.GetFullPath(stagedArtifacts.ServerArtifactPath));
                start.ArgumentList.Add("--installServer");
                using var child = System.Diagnostics.Process.Start(start)
                    ?? throw new InvalidOperationException("Could not start the loader installer.");
                try
                {
                    await child.WaitForExitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    if (!child.HasExited) child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync();
                    throw;
                }
                if (child.ExitCode != 0 ||
                    (!Directory.EnumerateFiles(installedLoader, "unix_args.txt", SearchOption.AllDirectories).Any() &&
                     !Directory.EnumerateFiles(installedLoader, "*forge*.jar").Any()))
                    throw new InvalidDataException("The loader installer did not produce a usable server. The original server was not changed.");
            }

            // 1. Stop server if running
            if (_processRunner.TryGetRunningInfo(instance.Slug, out _, out var state) && state == "Running")
            {
                onStatus?.Invoke("Stopping server gracefully before update...");
                await _processRunner.StopAsync(instance);
            }

            // 3. Create pre-update backup snapshot if possible
            if (_backupService != null)
            {
                try
                {
                    onStatus?.Invoke("Creating pre-update backup snapshot...");
                    await _backupService.CreateBackupAsync(instance, BackupTrigger.Manual, $"PreUpdate-{plan.TargetVersion}");
                }
                catch (Exception ex)
                {
                    onStatus?.Invoke($"Warning: Pre-update backup failed ({ex.Message}), continuing with transaction journal...");
                }
            }

            // BackupService already acquires this non-reentrant directory lease. Acquire only
            // after the snapshot finishes, then recheck stopped state to catch intervening starts.
            using var lockHandle = await _coordinator.AcquireAsync(instance.Path, requiresStopped: true, ct);

            instance = (await _instanceService.ListInstancesAsync()).FirstOrDefault(Matches);
            if (instance == null) return Stale();

            // 4. Recover any interrupted transactions before committing new one
            if (InstanceFileTransaction.Recover(instance.Path))
            {
                onStatus?.Invoke("Recovered interrupted prior transaction state.");
            }

            // 5. Prepare transactional replacements
            var replacements = new List<InstanceFileTransaction.Replacement>();

            try
            {
                if (plan.TargetEngineType == EngineType.Bedrock)
                {
                    string extractedDir = Path.Combine(stagedArtifacts.StagingDirectory, $"extracted-bds-{Guid.NewGuid():N}");
                    Directory.CreateDirectory(extractedDir);
                    EnginePlatform.RequireBedrockHost();
                    ZipFile.ExtractToDirectory(stagedArtifacts.ServerArtifactPath, extractedDir);
                    var binary = Path.Combine(extractedDir, "bedrock_server");
                    if (!File.Exists(binary)) throw new InvalidDataException("The Bedrock archive has no server executable.");
                    if (OperatingSystem.IsLinux())
                        File.SetUnixFileMode(binary, File.GetUnixFileMode(binary) | UnixFileMode.UserExecute);

                    foreach (var entry in Directory.EnumerateFileSystemEntries(extractedDir))
                    {
                        string name = Path.GetFileName(entry);
                        if (!BedrockPreservedEntries.Contains(name, StringComparer.OrdinalIgnoreCase))
                        {
                            replacements.Add(new InstanceFileTransaction.Replacement(entry, name));
                        }
                    }
                }
                else
                {
                    // Java / PocketMine replacement
                    replacements.Add(new InstanceFileTransaction.Replacement(stagedArtifacts.ServerArtifactPath, plan.ServerArtifactFileName));

                    if (installedLoader != null)
                    {
                        // Apply only launcher-managed entries; leave worlds, mods, configs and
                        // hand-edited JVM options untouched.
                        var installedNames = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var entry in Directory.EnumerateFileSystemEntries(installedLoader))
                        {
                            var name = Path.GetFileName(entry);
                            if (!(name is "libraries" or "run.sh" or "unix_args.txt" or "user_jvm_args.txt" || name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))) continue;
                            if (name == "user_jvm_args.txt" && File.Exists(Path.Combine(instance.Path, name))) continue;
                            installedNames.Add(name);
                            replacements.Add(new InstanceFileTransaction.Replacement(entry, name));
                        }
                        foreach (var old in Directory.EnumerateFiles(instance.Path, "*forge*.jar"))
                        {
                            var name = Path.GetFileName(old);
                            if (!installedNames.Contains(name)) replacements.Add(new InstanceFileTransaction.Replacement(null, name));
                        }
                    }
                }

                // Preserve every persisted setting, including ports, schedules, modpack
                // provenance and custom JVM flags. Only the selected engine/version changes.
                var updatedInstance = JsonSerializer.Deserialize<ServerInstance>(JsonSerializer.Serialize(instance))!;
                updatedInstance.EngineType = plan.TargetEngineType;
                updatedInstance.EngineVersion = plan.TargetVersion;

                string stagedMetaPath = Path.Combine(stagedArtifacts.StagingDirectory, "instance.json");
                string metaJson = JsonSerializer.Serialize(updatedInstance, new JsonSerializerOptions { WriteIndented = true });
                FileUtils.AtomicWriteAllText(stagedMetaPath, metaJson);
                replacements.Add(new InstanceFileTransaction.Replacement(stagedMetaPath, "instance.json"));

                // 6. Apply replacements transactionally (retains rollback backups in uncommitted journal)
                onStatus?.Invoke("Applying verified update artifacts transactionally...");
                InstanceFileTransaction.PrepareAndApply(instance.Path, replacements, ct);

                // 7. Update in-memory and registry metadata
                await _instanceService.SaveInstanceAsync(updatedInstance);

                // 8. Registry persistence succeeded; complete transaction and remove rollback backups
                InstanceFileTransaction.Complete(instance.Path);

                // 9. Clean up staging directory
                try
                {
                    if (Directory.Exists(stagedArtifacts.StagingDirectory))
                    {
                        Directory.Delete(stagedArtifacts.StagingDirectory, true);
                    }
                }
                catch { }

                onStatus?.Invoke($"Successfully updated to {plan.TargetVersion}.");
                return new InstanceUpdateApplyResult
                {
                    OperationId = plan.OperationId,
                    Success = true,
                    TargetVersionApplied = plan.TargetVersion
                };
            }
            catch (Exception ex)
            {
                onStatus?.Invoke($"Update failed: {ex.Message}. Rolling back files...");
                bool recovered = InstanceFileTransaction.Recover(instance.Path);

                return new InstanceUpdateApplyResult
                {
                    OperationId = plan.OperationId,
                    Success = false,
                    ErrorMessage = ex.Message,
                    RestoredFromRollback = recovered
                };
            }
        }
    }
}
