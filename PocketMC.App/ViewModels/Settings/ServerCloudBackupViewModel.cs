using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Services;

namespace PocketMC.App.ViewModels.Settings
{
    public sealed class ServerCloudBackupTargetViewModel : ObservableObject
    {
        private readonly CloudBackupTarget _target;
        private readonly Action _onChanged;

        public CloudBackupProviderType ProviderType => _target.Provider;

        public bool IsEnabled
        {
            get => _target.Enabled;
            set
            {
                if (_target.Enabled != value)
                {
                    _target.Enabled = value;
                    OnPropertyChanged();
                    _onChanged();
                }
            }
        }

        public int RetentionCount
        {
            get => _target.RetentionCount ?? 5;
            set
            {
                if (_target.RetentionCount != value)
                {
                    _target.RetentionCount = Math.Max(1, value);
                    OnPropertyChanged();
                    _onChanged();
                }
            }
        }

        public bool AutomaticPruningEnabled
        {
            get => _target.AutomaticPruningEnabled && _target.RetentionCount is > 0;
            set
            {
                if (_target.AutomaticPruningEnabled != value)
                {
                    _target.AutomaticPruningEnabled = value;
                    if (value && _target.RetentionCount is not > 0)
                    {
                        _target.RetentionCount = 5;
                    }
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(RetentionCount));
                    _onChanged();
                }
            }
        }

        public ServerCloudBackupTargetViewModel(CloudBackupTarget target, Action onChanged)
        {
            _target = target;
            _onChanged = onChanged;
        }
    }

    public sealed class RemoteBackupItemViewModel : ObservableObject
    {
        public CloudBackupProviderType Provider { get; set; }
        public string FileName { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public DateTimeOffset CreatedUtc { get; set; }
        public string ProviderFileId { get; set; } = string.Empty;
        internal Guid InstanceId { get; set; }
        internal Guid ConnectionId { get; set; }
        internal int Generation { get; set; }

        public string SizeText => SizeBytes >= 1024 * 1024
            ? $"{SizeBytes / (1024.0 * 1024.0):F1} MB"
            : $"{SizeBytes / 1024.0:F1} KB";
        public string DateText => CreatedUtc.ToLocalTime().ToString("g");
    }

    public partial class ServerCloudBackupViewModel : ObservableObject
    {
        private readonly ISettingsService _settingsService;
        private readonly IReadOnlyList<ICloudBackupProvider> _providers;
        private readonly IDialogService _dialogService;
        private readonly IBackupService? _backupService;
        private int _generation;
        private ServerInstance? _instance;
        private Func<bool>? _isRunningCheck;

        public ObservableCollection<ServerCloudBackupTargetViewModel> Targets { get; } = new();
        public ObservableCollection<RemoteBackupItemViewModel> RemoteBackups { get; } = new();

        [ObservableProperty] private bool _isLoading;
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ShowNoConnectedProvidersMessage))]
        private bool _isRefreshingProviders;
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ShowNoConnectedProvidersMessage))]
        private bool _isCloudBackupsEnabled;
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ShowNoConnectedProvidersMessage))]
        private bool _hasConnectedProviders;
        [ObservableProperty] private string _providerStatusMessage = "No connected cloud providers. Connect Google Drive, Dropbox, or OneDrive in App Settings.";

        public bool ShowNoConnectedProvidersMessage => IsCloudBackupsEnabled && !IsRefreshingProviders && !HasConnectedProviders;

        public IAsyncRelayCommand RefreshRemoteBackupsCommand { get; }
        public IAsyncRelayCommand<RemoteBackupItemViewModel?> DeleteRemoteBackupCommand { get; }
        public IAsyncRelayCommand<RemoteBackupItemViewModel?> RestoreRemoteBackupCommand { get; }

        public ServerCloudBackupViewModel(
            ISettingsService settingsService,
            IEnumerable<ICloudBackupProvider> providers,
            IDialogService dialogService,
            IBackupService? backupService = null,
            Func<bool>? isRunningCheck = null)
        {
            _settingsService = settingsService;
            _providers = providers.ToList();
            _dialogService = dialogService;
            _backupService = backupService;
            _isRunningCheck = isRunningCheck;

            RefreshRemoteBackupsCommand = new AsyncRelayCommand(RefreshAsync);
            DeleteRemoteBackupCommand = new AsyncRelayCommand<RemoteBackupItemViewModel?>(DeleteRemoteBackupAsync);
            RestoreRemoteBackupCommand = new AsyncRelayCommand<RemoteBackupItemViewModel?>(RestoreRemoteBackupAsync);
        }

        public void SetInstance(ServerInstance instance, Func<bool>? isRunningCheck = null)
        {
            _instance = instance;
            if (isRunningCheck != null)
            {
                _isRunningCheck = isRunningCheck;
            }
            _ = RefreshAsync();
        }

        public async Task RefreshAsync()
        {
            var generation = Interlocked.Increment(ref _generation);
            var instance = _instance;
            var settings = _settingsService.Settings;
            IsCloudBackupsEnabled = settings.CloudBackups.EnableCloudBackups;
            IsRefreshingProviders = false;
            IsLoading = false;
            Targets.Clear();
            RemoteBackups.Clear();
            HasConnectedProviders = false;
            if (!IsCloudBackupsEnabled || instance == null)
            {
                ProviderStatusMessage = !IsCloudBackupsEnabled ? "Cloud backups are disabled in App Settings." : "Select a server to view remote backups.";
                return;
            }

            IsRefreshingProviders = IsLoading = true;
            try
            {
                foreach (var provider in _providers)
                {
                    if (generation != _generation) return;
                    var key = provider.ProviderType.ToString();
                    if (!settings.CloudTokens.TryGetValue(key, out var grant)) continue;
                    if (!grant.ConnectionId.HasValue)
                    {
                        grant.ConnectionId = Guid.NewGuid();
                        _settingsService.Save();
                    }
                    var link = grant.ConnectionId.Value;
                    bool Current() => generation == _generation && ActiveAccount(provider.ProviderType) == link;
                    try
                    {
                        var status = await provider.GetStatusAsync(CancellationToken.None);
                        if (!Current() || status != CloudBackupConnectionStatus.Connected) continue;
                        var target = settings.CloudBackups.Targets.FirstOrDefault(t => t.Provider == provider.ProviderType);
                        if (target == null)
                        {
                            target = new CloudBackupTarget { Provider = provider.ProviderType, Enabled = false };
                            settings.CloudBackups.Targets.Add(target);
                        }
                        Targets.Add(new ServerCloudBackupTargetViewModel(target, () => { if (Current()) _settingsService.Save(); }));
                        HasConnectedProviders = true;
                        var items = await provider.ListBackupsAsync(instance.Id, instance.Name, CancellationToken.None);
                        if (!Current()) continue;
                        foreach (var entry in items)
                        {
                            RemoteBackups.Add(new RemoteBackupItemViewModel { Provider = provider.ProviderType, FileName = entry.FileName,
                                SizeBytes = entry.SizeBytes, CreatedUtc = entry.CreatedUtc, ProviderFileId = entry.ProviderFileId,
                                InstanceId = instance.Id, ConnectionId = link, Generation = generation });
                        }
                    }
                    catch (Exception) when (Current())
                    {
                        ProviderStatusMessage = $"Could not load {provider.ProviderType} backups. Check the connection and refresh.";
                    }
                    catch (Exception) when (!Current()) { /* switched account or server */ }
                }
                if (generation == _generation && !HasConnectedProviders)
                    ProviderStatusMessage = "No connected cloud providers. Connect Google Drive, Dropbox, or OneDrive in App Settings.";
            }
            finally
            {
                if (generation == _generation) IsRefreshingProviders = IsLoading = false;
            }
        }

        private Guid? ActiveAccount(CloudBackupProviderType provider) =>
            _settingsService.Settings.CloudBackups.EnableCloudBackups && _settingsService.Settings.CloudTokens.TryGetValue(provider.ToString(), out var grant)
                ? grant.ConnectionId : null;

        private bool CurrentItem(RemoteBackupItemViewModel item) =>
            item.Generation == Volatile.Read(ref _generation) && item.InstanceId == _instance?.Id &&
            ActiveAccount(item.Provider) == item.ConnectionId;

        private async Task DeleteRemoteBackupAsync(RemoteBackupItemViewModel? item)
        {
            if (item == null || !CurrentItem(item)) return;
            var provider = _providers.FirstOrDefault(p => p.ProviderType == item.Provider);
            if (provider == null) return;
            var confirm = await _dialogService.ShowDialogAsync("Delete Cloud Backup", $"Delete remote archive '{item.FileName}' from {item.Provider}?",
                DialogType.Question, showCancel: true);
            if (confirm is not (DialogResult.Ok or DialogResult.Yes) || !CurrentItem(item)) return;
            try
            {
                await provider.DeleteBackupAsync(item.ProviderFileId, CancellationToken.None);
                if (CurrentItem(item)) RemoteBackups.Remove(item);
            }
            catch (Exception) { _dialogService.ShowMessage("Delete Failed", "The provider did not confirm deletion. Refresh to check the backup.", DialogType.Error); }
        }

        private async Task RestoreRemoteBackupAsync(RemoteBackupItemViewModel? item)
        {
            var instance = _instance;
            if (item == null || instance == null || _backupService == null || !CurrentItem(item)) return;
            if (_isRunningCheck?.Invoke() == true)
            {
                _dialogService.ShowMessage("Cannot Restore", "Stop the server before restoring a remote cloud backup.", DialogType.Warning);
                return;
            }
            var provider = _providers.FirstOrDefault(p => p.ProviderType == item.Provider);
            if (provider == null) return;
            var confirm = await _dialogService.ShowDialogAsync("Restore Cloud Backup",
                $"Replace the world on '{instance.Name}' with '{item.FileName}' from {item.Provider}?",
                DialogType.Question, showCancel: true);
            if (confirm is not (DialogResult.Ok or DialogResult.Yes) || !CurrentItem(item)) return;
            System.IO.DirectoryInfo? staging = null;
            try
            {
                staging = System.IO.Directory.CreateTempSubdirectory("pocketmc-cloud-restore-");
                var tempZip = System.IO.Path.Combine(staging.FullName, "archive.zip");
                await _dialogService.ShowProgressDialogAsync("Restoring Cloud Backup", $"Downloading {item.FileName}...", async (IProgress<double> progress) =>
                {
                    await provider.DownloadBackupAsync(item.ProviderFileId, tempZip, CancellationToken.None, progress);
                    if (!CurrentItem(item) || _isRunningCheck?.Invoke() == true)
                        throw new InvalidOperationException("The selected server or linked account changed, or the server started. Restore was cancelled.");
                    var received = new System.IO.FileInfo(tempZip);
                    if (!received.Exists || received.Length == 0 || (item.SizeBytes > 0 && received.Length != item.SizeBytes))
                        throw new System.IO.IOException("The downloaded archive is incomplete. The original server was not changed.");
                    await _backupService.RestoreBackupAsync(instance, tempZip);
                });
                _dialogService.ShowMessage("Restore Completed", $"Restored the cloud backup to '{instance.Name}'.", DialogType.Information);
            }
            catch (Exception ex) { _dialogService.ShowMessage("Restore Failed", ex.Message, DialogType.Error); }
            finally
            {
                if (staging != null) try { staging.Delete(recursive: true); } catch (System.IO.IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
}
