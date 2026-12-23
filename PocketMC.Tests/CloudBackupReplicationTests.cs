using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Services;

namespace PocketMC.Tests;

public class CloudBackupReplicationTests
{
    private sealed class FakeDestination : ICloudBackupProvider
    {
        public CloudBackupProviderType ProviderType => CloudBackupProviderType.Dropbox;
        public int Uploads;
        public bool Connected = true;
        public List<CloudRemoteBackupItem> Items = new();
        public Task<CloudBackupConnectionStatus> GetStatusAsync(CancellationToken ct) => Task.FromResult(Connected ? CloudBackupConnectionStatus.Connected : CloudBackupConnectionStatus.Expired);
        public Task<CloudBackupUploadResult> UploadBackupAsync(CloudBackupUploadRequest request)
        {
            request.CancellationToken.ThrowIfCancellationRequested();
            var id = "upload-" + ++Uploads;
            Items.Add(new() { ProviderFileId = id, CreatedUtc = DateTimeOffset.UnixEpoch.AddHours(Uploads) });
            return Task.FromResult(new CloudBackupUploadResult { Success = true, ProviderFileId = id });
        }
        public Task<IReadOnlyList<CloudRemoteBackupItem>> ListBackupsAsync(Guid server, string name, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<CloudRemoteBackupItem>>(Items.ToArray());
        public Task DeleteBackupAsync(string fileId, CancellationToken ct)
        { Items.RemoveAll(x => x.ProviderFileId == fileId); return Task.CompletedTask; }
        public Task<CloudBackupAccount?> GetAccountAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task ConnectAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task DisconnectAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task ValidateAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadBackupAsync(string id, string path, CancellationToken ct, IProgress<double>? prog=null) => throw new NotSupportedException();
    }

    [Fact]
    public async Task BackupRespectsRevocationRelinkingRemoteRemovalAndRetentionBoundaries()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var settings = new SettingsService(dir.FullName);
            settings.Settings.CloudBackups.EnableCloudBackups = true;
            var target = new CloudBackupTarget { Provider = CloudBackupProviderType.Dropbox, Enabled = true, RetentionCount = 1, AutomaticPruningEnabled = false };
            settings.Settings.CloudBackups.Targets.Add(target);
            settings.Settings.CloudTokens["Dropbox"] = new() { Provider = target.Provider, ConnectionId = Guid.NewGuid() };
            var history = new CloudBackupUploadHistoryStore(settings, NullLogger<CloudBackupUploadHistoryStore>.Instance);
            var remote = new FakeDestination();
            remote.Items.Add(new() { ProviderFileId = "not-created-by-this-app", CreatedUtc = DateTimeOffset.UnixEpoch });
            var service = new CloudBackupService(new[]{remote}, history, settings, NullLogger<CloudBackupService>.Instance);
            var server = Guid.NewGuid(); var file = Path.Combine(dir.FullName,"world.zip"); File.WriteAllText(file,"a");
            Task Backup() => service.UploadBackupToEnabledProvidersAsync(server, "Server", file, true);
            await Backup(); await Backup(); Assert.Equal(1,remote.Uploads);
            remote.Items.RemoveAll(i => i.ProviderFileId == "upload-1"); await Backup(); Assert.Equal(2,remote.Uploads);
            remote.Connected = false; File.WriteAllText(file,"b"); await Backup(); Assert.Equal(2,remote.Uploads);
            remote.Connected = true; File.WriteAllText(file,"a");
            settings.Settings.CloudTokens["Dropbox"].ConnectionId = Guid.NewGuid(); await Backup(); Assert.Equal(3,remote.Uploads);
            File.WriteAllText(file,"b"); await Backup();
            Assert.Contains(remote.Items,i => i.ProviderFileId=="upload-3"); // pruning disabled
            target.AutomaticPruningEnabled = true; File.WriteAllText(file,"c"); await Backup();
            Assert.Equal(new[]{"not-created-by-this-app","upload-2","upload-5"}, remote.Items.Select(i=>i.ProviderFileId));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(HttpStatusCode.Created, "{\"id\":\"good\",\"size\":8}", true)]
    [InlineData(HttpStatusCode.Accepted, "{\"nextExpectedRanges\":[\"8-\"]}", false)]
    [InlineData(HttpStatusCode.OK, "{\"id\":\"partial\",\"size\":7}", false)]
    public async Task OneDriveRequiresFinalItemAndExpectedSize(HttpStatusCode status, string payload, bool complete)
    {
        using var response = new HttpResponseMessage(status) { Content = new StringContent(payload) };
        if (complete) Assert.Equal("good",await OneDriveBackupProvider.ReadCompletedItemIdAsync(response,8,default));
        else await Assert.ThrowsAsync<IOException>(() => OneDriveBackupProvider.ReadCompletedItemIdAsync(response,8,default));
    }
}
