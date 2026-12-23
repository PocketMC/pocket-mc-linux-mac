using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PocketMC.Core.Models;
using PocketMC.Core.Services;

namespace PocketMC.Infrastructure.Services
{
    public class CloudBackupService
    {
        private readonly object _connectionGate = new();
        private readonly IEnumerable<ICloudBackupProvider> _providers;
        private readonly CloudBackupUploadHistoryStore _historyStore;
        private readonly ISettingsService _settingsService;
        private readonly ILogger<CloudBackupService> _logger;

        public CloudBackupService(
            IEnumerable<ICloudBackupProvider> providers,
            CloudBackupUploadHistoryStore historyStore,
            ISettingsService settingsService,
            ILogger<CloudBackupService> logger)
        {
            _providers = providers;
            _historyStore = historyStore;
            _settingsService = settingsService;
            _logger = logger;
        }

        public async Task UploadBackupToEnabledProvidersAsync(
            Guid instanceId,
            string instanceName,
            string localZipPath,
            bool isManualBackup,
            Action<string>? onProgress = null,
            IProgress<double>? progress = null, CancellationToken ct = default)
        {
            var settings = _settingsService.Settings;
            if (!settings.CloudBackups.EnableCloudBackups) return;
            if (isManualBackup && !settings.CloudBackups.UploadOnManualBackup) return;
            if (!isManualBackup && !settings.CloudBackups.UploadOnScheduledBackup) return;

            var fileInfo = new FileInfo(localZipPath);
            if (!fileInfo.Exists || fileInfo.Length == 0) return;

            string sha256 = await ComputeSha256Async(localZipPath, ct);
            string fileName = fileInfo.Name;

            var history = _historyStore.Load();
            var uploadTasks = new List<Task>();
            using var budget = new SemaphoreSlim(Math.Clamp(settings.CloudBackups.MaxConcurrentProviderUploads, 1, 3));

            foreach (var provider in _providers)
            {
                var target = settings.CloudBackups.Targets.FirstOrDefault(t => t.Provider == provider.ProviderType);
                if (target?.Enabled == true) uploadTasks.Add(UploadUnderBudgetAsync(provider, target));
            }

            async Task UploadUnderBudgetAsync(ICloudBackupProvider provider, CloudBackupTarget target)
            {
                await budget.WaitAsync(ct);
                try
                {
                    var selected = GetConnection(provider.ProviderType, initialize: true);
                    if (!selected.HasValue || await GetProviderStatusAsync(provider, ct) != CloudBackupConnectionStatus.Connected ||
                        GetConnection(provider.ProviderType, initialize: false) != selected)
                    {
                        onProgress?.Invoke($"{provider.ProviderType} upload skipped (reconnect the selected account)");
                        return;
                    }
                    var prior = history.Where(h => h.ConnectionId == selected && h.InstanceId == instanceId &&
                        h.Provider == provider.ProviderType && h.LocalBackupSha256 == sha256 && h.Status == "Success" &&
                        !string.IsNullOrEmpty(h.ProviderFileId)).Select(h => h.ProviderFileId!).ToHashSet(StringComparer.Ordinal);
                    if (prior.Count > 0)
                    {
                        // A successful historical upload may since have been removed on the provider.
                        // If listing cannot confirm the item, do not claim this backup is already there.
                        try
                        {
                            var remote = await provider.ListBackupsAsync(instanceId, instanceName, ct);
                            if (remote.Any(item => prior.Contains(item.ProviderFileId)))
                            {
                                onProgress?.Invoke($"{provider.ProviderType} upload skipped (already present on this account)");
                                return;
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception ex) { _logger.LogWarning(ex, "Cannot confirm prior backup on {Provider}", provider.ProviderType); }
                    }
                    if (GetConnection(provider.ProviderType, initialize: false) != selected) return;
                    await UploadToProviderAsync(provider, target, instanceId, instanceName, localZipPath, fileName, sha256, selected, onProgress, progress, ct);
                }
                finally { budget.Release(); }
            }
            await Task.WhenAll(uploadTasks);
        }

        private Guid? GetConnection(CloudBackupProviderType provider, bool initialize)
        {
            lock (_connectionGate)
            {
                if (!_settingsService.Settings.CloudTokens.TryGetValue(provider.ToString(), out var grant)) return null;
                if (initialize && !grant.ConnectionId.HasValue)
                {
                    grant.ConnectionId = Guid.NewGuid(); // Existing profiles get a conservative fresh history boundary.
                    _settingsService.Save();
                }
                return grant.ConnectionId;
            }
        }

        private async Task<CloudBackupConnectionStatus> GetProviderStatusAsync(ICloudBackupProvider provider, CancellationToken ct)
        {
            try
            {
                return await provider.GetStatusAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to check cloud backup provider status for {Provider}.", provider.ProviderType);
                return CloudBackupConnectionStatus.Error;
            }
        }

        private async Task UploadToProviderAsync(
            ICloudBackupProvider provider,
            CloudBackupTarget target,
            Guid instanceId,
            string instanceName,
            string localZipPath,
            string fileName,
            string sha256, Guid? connection,
            Action<string>? onProgress,
            IProgress<double>? mainProgress, CancellationToken ct)
        {
            try
            {
                onProgress?.Invoke($"Uploading to {provider.ProviderType}...");
                var request = new CloudBackupUploadRequest
                {
                    InstanceId = instanceId,
                    InstanceName = instanceName,
                    LocalZipPath = localZipPath,
                    BackupFileName = fileName,
                    BackupCreatedUtc = DateTimeOffset.UtcNow,
                    CancellationToken = ct,
                    Progress = new Progress<CloudBackupProgress>(p =>
                    {
                        onProgress?.Invoke($"{provider.ProviderType}: {p.Percent:F0}% ({p.Message})");
                        mainProgress?.Report(p.Percent);
                    })
                };

                var result = await provider.UploadBackupAsync(request);
                if (GetConnection(provider.ProviderType, initialize: false) != connection)
                {
                    onProgress?.Invoke("Cloud account changed during upload; check the original destination.");
                    return;
                }
                var record = new UploadHistoryRecord
                {
                    InstanceId = instanceId,
                    LocalBackupFileName = fileName,
                    LocalBackupSha256 = sha256,
                    Provider = provider.ProviderType,
                    ConnectionId = connection,
                    ProviderFileId = result.ProviderFileId,
                    RemotePath = result.RemotePath,
                    UploadedAtUtc = DateTimeOffset.UtcNow,
                    SizeBytes = new FileInfo(localZipPath).Length,
                    Status = result.Success ? "Success" : "Error",
                    Error = result.ErrorMessage
                };

                _historyStore.AddRecord(record);

                if (result.Success)
                {
                    onProgress?.Invoke($"{provider.ProviderType} upload successful!");
                    if (connection.HasValue && target.AutomaticPruningEnabled && target.RetentionCount is > 0)
                    {
                        await EnforceRetentionAsync(provider, instanceId, instanceName, target.RetentionCount.Value, connection.Value, ct);
                    }
                }
                else
                {
                    onProgress?.Invoke($"{provider.ProviderType} upload failed: {result.ErrorMessage}");
                    _logger.LogWarning("{Provider} upload failed: {Error}", provider.ProviderType, result.ErrorMessage);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                onProgress?.Invoke($"{provider.ProviderType} upload encountered an error.");
                _logger.LogError(ex, "Exception during upload to {Provider}", provider.ProviderType);
            }
        }

        private async Task EnforceRetentionAsync(ICloudBackupProvider provider, Guid instanceId, string instanceName, int maxToKeep, Guid connection, CancellationToken ct)
        {
            try
            {
                var backups = await provider.ListBackupsAsync(instanceId, instanceName, ct);
                var owned = _historyStore.Load().Where(h => h.InstanceId == instanceId && h.Provider == provider.ProviderType &&
                    h.ConnectionId == connection && h.Status == "Success" && !string.IsNullOrEmpty(h.ProviderFileId))
                    .Select(h => h.ProviderFileId!).ToHashSet(StringComparer.Ordinal);
                var sorted = backups.Where(b => owned.Contains(b.ProviderFileId)).OrderByDescending(b => b.CreatedUtc).ToList();
                for (int i = maxToKeep; i < sorted.Count; i++)
                {
                    if (GetConnection(provider.ProviderType, initialize: false) != connection) return;
                    await provider.DeleteBackupAsync(sorted[i].ProviderFileId, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to enforce retention on {Provider}", provider.ProviderType);
            }
        }

        private async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
        {
            using var sha256 = SHA256.Create();
            using var stream = File.OpenRead(filePath);
            var hash = await sha256.ComputeHashAsync(stream, ct);
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }
    }
}
