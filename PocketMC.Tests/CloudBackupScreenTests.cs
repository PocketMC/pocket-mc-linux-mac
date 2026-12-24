using PocketMC.App.ViewModels.Settings;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Services;

namespace PocketMC.Tests;

public class CloudBackupScreenTests
{
    private sealed class Provider : ICloudBackupProvider
    {
        public CloudBackupProviderType ProviderType => CloudBackupProviderType.OneDrive;
        public TaskCompletionSource? ListGate, DownloadGate;
        public List<string> Deleted = new();
        public Task<CloudBackupConnectionStatus> GetStatusAsync(CancellationToken ct) => Task.FromResult(CloudBackupConnectionStatus.Connected);
        public async Task<IReadOnlyList<CloudRemoteBackupItem>> ListBackupsAsync(Guid id, string name, CancellationToken ct)
        {
            if (name == "A" && ListGate != null) await ListGate.Task;
            return new[]{new CloudRemoteBackupItem{ Provider = ProviderType, FileName = name + ".zip", ProviderFileId = name, SizeBytes=3 }};
        }
        public async Task DownloadBackupAsync(string id, string path, CancellationToken ct, IProgress<double>? progress = null)
        { if (DownloadGate != null) await DownloadGate.Task; await File.WriteAllTextAsync(path,"zip",ct); }
        public Task DeleteBackupAsync(string id, CancellationToken ct) { Deleted.Add(id); return Task.CompletedTask; }
        public Task<CloudBackupAccount?> GetAccountAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task ConnectAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task DisconnectAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task ValidateAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<CloudBackupUploadResult> UploadBackupAsync(CloudBackupUploadRequest request) => throw new NotSupportedException();
    }
    private sealed class Backups : IBackupService
    {
        public List<Guid> Restored = new();
        public Task RestoreBackupAsync(ServerInstance instance, string zip, Action<string>? onProgress=null, IProgress<double>? progress=null)
        { Restored.Add(instance.Id); return Task.CompletedTask; }
        public Task<BackupMetadataEntry> CreateBackupAsync(ServerInstance instance, BackupTrigger trigger, string? label=null, string? notes=null, Action<string>? onProgress=null, IProgress<double>? progress=null) => throw new NotSupportedException();
        public bool? VerifyBackupIntegrity(ServerInstance instance, string file, string? path=null) => throw new NotSupportedException();
    }
    private sealed class Dialogs : IDialogService
    {
        public List<string> Titles = new();
        public Task<DialogResult> ShowDialogAsync(string title,string message,DialogType type=DialogType.Information,bool showCancel=false,string? primaryButtonText=null,string? secondaryButtonText=null,string? cancelButtonText=null,string? linkText=null,string? linkUrl=null) => Task.FromResult(DialogResult.Yes);
        public void ShowMessage(string title,string message,DialogType type=DialogType.Information) => Titles.Add(title);
        public Task ShowProgressDialogAsync(string title,string message,Func<IProgress<double>,Task> fn) => fn(new Progress<double>());
        public Task ShowProgressDialogAsync(string title,string message,Func<IProgress<ProgressDialogUpdate>,Task> fn) => throw new NotSupportedException();
        public Task<string?> OpenFolderDialogAsync(string title) => throw new NotSupportedException();
        public Task<string?> OpenFileDialogAsync(string title,string filter="") => throw new NotSupportedException();
        public Task<string[]> OpenFilesDialogAsync(string title,string filter="") => throw new NotSupportedException();
        public Task<(string? Username,string? Password)> PromptCredentialsAsync(string title,string msg,bool user,bool pass) => throw new NotSupportedException();
    }
    [Fact]
    public async Task NavigationAndRelinkingCannotRedirectArchiveRestoreOrDelete()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            var settings=new SettingsService(dir.FullName);
            settings.Settings.CloudBackups.EnableCloudBackups=true;
            settings.Settings.CloudTokens["OneDrive"]=new(){ ConnectionId=Guid.NewGuid() };
            var provider=new Provider();
            var dialogs=new Dialogs(); var backups=new Backups();
            var vm=new ServerCloudBackupViewModel(settings,new[]{provider},dialogs,backups);
            var a=new ServerInstance { Name="A" }; var b=new ServerInstance { Name="B" };
            vm.SetInstance(a);
            var original=Assert.Single(vm.RemoteBackups);
            provider.DownloadGate=new(TaskCreationOptions.RunContinuationsAsynchronously);
            var reverting=vm.RestoreRemoteBackupCommand.ExecuteAsync(original);
            vm.SetInstance(b);
            provider.DownloadGate.SetResult();
            await reverting.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Empty(backups.Restored);
            Assert.Contains("Restore Failed",dialogs.Titles);
            var current=Assert.Single(vm.RemoteBackups); Assert.Equal("B.zip",current.FileName);
            await vm.RestoreRemoteBackupCommand.ExecuteAsync(current);
            Assert.Equal(new[]{b.Id},backups.Restored);
            settings.Settings.CloudTokens["OneDrive"].ConnectionId=Guid.NewGuid();
            await vm.DeleteRemoteBackupCommand.ExecuteAsync(current);
            Assert.Empty(provider.Deleted);
            // Late data from an old, in-flight refresh cannot repopulate the new list.
            provider.ListGate=new(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.SetInstance(a); var late=vm.RefreshAsync(); vm.SetInstance(b);
            provider.ListGate.SetResult(); await late;
            Assert.Equal("B.zip",Assert.Single(vm.RemoteBackups).FileName);
        }
        finally { dir.Delete(true); }
    }
}
