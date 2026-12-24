using System.IO.Compression;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Services;

namespace PocketMC.Tests;

public sealed class LocalBackupParityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("pocketmc-backup-tests-").FullName;
    private readonly FakeConsoleLogService _logs = new();
    private readonly Runner _runner;
    private readonly BackupService _service;
    private readonly ServerInstance _instance;

    public LocalBackupParityTests()
    {
        _instance = new() { Name = "Deterministic", Slug = "test", Path = _root, EngineType = EngineType.Paper };
        var settings = new FakeSettingsService();
        _runner = new(_logs);
        var cloud = new CloudBackupService(Array.Empty<ICloudBackupProvider>(),
            new(settings, NullLogger<CloudBackupUploadHistoryStore>.Instance), settings, NullLogger<CloudBackupService>.Instance);
        _service = new BackupService(_runner, settings, cloud, _logs, NullLogger<BackupService>.Instance);
        Directory.CreateDirectory(Path.Combine(_root, "demo"));
        File.WriteAllText(Path.Combine(_root, "server.properties"), "level-name=demo\n");
        File.WriteAllText(Path.Combine(_root, "demo", "level.dat"), "original");
        File.WriteAllText(Path.Combine(_root, "demo", "session.lock"), "lock");
    }
    private string BackupDir => _instance.CustomBackupDirectory ?? Path.Combine(_root, "backups");
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task LiveBackupFlushesThenResumesAndRestoresConfiguredWorld()
    {
        var saved = await _service.CreateBackupAsync(_instance, BackupTrigger.Manual);
        Assert.Equal(new[] { "save-off", "save-all flush", "save-on" }, _runner.Commands);
        var path = Path.Combine(BackupDir, saved.FileName);
        using (var zip = ZipFile.OpenRead(path))
        {
            Assert.NotNull(zip.GetEntry("demo/level.dat"));
            Assert.Null(zip.GetEntry("demo/session.lock"));
        }
        _runner.State = "Stopped";
        File.WriteAllText(Path.Combine(_root, "demo", "level.dat"), "changed");
        await _service.RestoreBackupAsync(_instance, path);
        Assert.Equal("original", File.ReadAllText(Path.Combine(_root, "demo", "level.dat")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BedrockPublicBackupCopiesInlineAndSplitFileListUsingConfirmedLengthsOrRefusesFailedResume(bool fail)
    {
        _instance.EngineType=EngineType.Bedrock;
        string bd=Path.Combine(_root,"worlds","demo");Directory.CreateDirectory(Path.Combine(bd,"db"));
        File.WriteAllText(Path.Combine(bd,"level.dat"),"level-tail");File.WriteAllText(Path.Combine(bd,"db","CURRENT"),"current-more");
        if(fail) _runner.FailOn="save resume";
        if (fail)
        {
            var failure=await Assert.ThrowsAsync<InvalidOperationException>(()=>_service.CreateBackupAsync(_instance,BackupTrigger.Manual));
            Assert.Contains("resume",failure.Message);Assert.Empty(Directory.GetFiles(BackupDir,"*.zip"));
            Assert.Empty(Directory.GetDirectories(_root,".backup-stage-*"));
        } else {
            var result=await _service.CreateBackupAsync(_instance,BackupTrigger.Manual);
            var path=Path.Combine(BackupDir,result.FileName);
            using(var zip=ZipFile.OpenRead(path)){Assert.Equal(5,zip.GetEntry("worlds/demo/level.dat")!.Length);Assert.Equal(7,zip.GetEntry("worlds/demo/db/CURRENT")!.Length);}
            _runner.State="Stopped";await _service.RestoreBackupAsync(_instance,path);
            Assert.Equal("current",File.ReadAllText(Path.Combine(bd,"db","CURRENT")));
        }
        Assert.Equal(new[]{"save hold","save query","save resume"},_runner.Commands);
    }
    [Fact]
    public async Task FailedFlushResumesAndLeavesNoBackup()
    {
        _runner.FailOn = "save-all flush";
        await Assert.ThrowsAsync<IOException>(() => _service.CreateBackupAsync(_instance, BackupTrigger.Scheduled));
        Assert.Equal(new[] { "save-off", "save-all flush", "save-on" }, _runner.Commands);
        Assert.Empty(Directory.EnumerateFiles(BackupDir, "*.zip"));
        Assert.Empty(Directory.EnumerateFiles(BackupDir, "*.partial"));
    }

    [Fact]
    public async Task ResumeFailureCannotPublishBackup()
    {
        _runner.FailOn = "save-on";
        var error = await Assert.ThrowsAsync<IOException>(() => _service.CreateBackupAsync(_instance, BackupTrigger.Manual));
        Assert.Contains("save-on", error.Message);
        Assert.Empty(Directory.EnumerateFiles(BackupDir, "*.zip"));
        Assert.Empty(Directory.EnumerateFiles(BackupDir, "*.partial"));
    }

    [Fact]
    public async Task AlreadyOffDoesNotReenableOperatorDisabledSaving()
    {
        _runner.AlreadyOff = true;
        await _service.CreateBackupAsync(_instance, BackupTrigger.Manual);
        Assert.Equal(new[] { "save-off", "save-all flush" }, _runner.Commands);
    }

    [Theory]
    [InlineData("Starting", EngineType.Paper)]
    [InlineData("Stopping", EngineType.Paper)]
    [InlineData("Running", EngineType.PocketMine)]
    [InlineData("Running", EngineType.Pumpkin)]
    public async Task UnsupportedStateOrEngineDoesNotAttemptLiveCopy(string state, EngineType type)
    {
        _instance.EngineType = type;
        Directory.CreateDirectory(Path.Combine(_root, "worlds"));
        _runner.State = state;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.CreateBackupAsync(_instance, BackupTrigger.Manual));
        Assert.Empty(_runner.Commands);
        Assert.Empty(Directory.EnumerateFiles(BackupDir, "*.zip"));
    }

    [Fact]
    public async Task SharedStorageRetainsManualUnownedAndNewestScheduledBackup()
    {
        _runner.State = "Stopped";
        _instance.CustomBackupDirectory = Path.Combine(_root, "shared");
        Directory.CreateDirectory(BackupDir);
        var unowned = Path.Combine(BackupDir, $"world-{Guid.NewGuid():N}-test.zip");
        File.WriteAllText(unowned, "other instance");
        _instance.MaxBackupsToKeep = 1;
        _instance.ExcludeManualBackupsFromKeepLimit = true;
        _instance.EnableAutomatedBackupRetention = false;
        var manual = await _service.CreateBackupAsync(_instance, BackupTrigger.Manual);
        await _service.CreateBackupAsync(_instance, BackupTrigger.Scheduled);
        await _service.CreateBackupAsync(_instance, BackupTrigger.Scheduled);
        Assert.Equal(4, Directory.EnumerateFiles(BackupDir, "*.zip").Count());
        _instance.EnableAutomatedBackupRetention = true;
        await _service.CreateBackupAsync(_instance, BackupTrigger.Scheduled);
        Assert.Equal(3, Directory.EnumerateFiles(BackupDir, "*.zip").Count());
        Assert.True(File.Exists(Path.Combine(BackupDir, manual.FileName)));
        Assert.Equal("other instance", File.ReadAllText(unowned));
    }

    [Fact]
    public async Task RestoresAllJavaWorldsButPreservesUnrelatedFiles()
    {
        _runner.State = "Stopped";
        foreach (string relative in new[] { "demo_nether/DIM-1/region", "demo_the_end/DIM1/region", "arena/level.dat", "config/settings.yml" })
        {
            string file = Path.Combine(_root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, relative);
        }
        var saved = await _service.CreateBackupAsync(_instance, BackupTrigger.Manual);
        var zipPath = Path.Combine(BackupDir, saved.FileName);
        using (var zip = ZipFile.OpenRead(zipPath))
        {
            Assert.NotNull(zip.GetEntry(".pocketmc-worlds.json"));
            Assert.NotNull(zip.GetEntry("demo_nether/DIM-1/region"));
            Assert.NotNull(zip.GetEntry("arena/level.dat"));
            Assert.Null(zip.GetEntry("config/settings.yml"));
        }
        Directory.Delete(Path.Combine(_root, "demo_nether"), true);
        File.WriteAllText(Path.Combine(_root, "arena", "level.dat"), "changed");
        await _service.RestoreBackupAsync(_instance, zipPath);
        Assert.Equal("demo_nether/DIM-1/region", File.ReadAllText(Path.Combine(_root, "demo_nether", "DIM-1", "region")));
        Assert.Equal("arena/level.dat", File.ReadAllText(Path.Combine(_root, "arena", "level.dat")));
        Assert.Equal("config/settings.yml", File.ReadAllText(Path.Combine(_root, "config", "settings.yml")));
    }

    [Theory]
    [InlineData("level.dat")]
    [InlineData("Old World/level.dat")]
    public async Task LegacyBackupsRestoreToCurrentConfiguredWorld(string entry)
    {
        _runner.State = "Stopped";
        var path = Path.Combine(_root, "legacy.zip");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var output = new StreamWriter(archive.CreateEntry(entry).Open())) output.Write("legacy");
        await _service.RestoreBackupAsync(_instance, path);
        Assert.Equal("legacy", File.ReadAllText(Path.Combine(_root, "demo", "level.dat")));
    }

    [Fact]
    public async Task InvalidMultiworldManifestNeverPromotesValidFirstWorld()
    {
        _runner.State = "Stopped";
        string path = Path.Combine(_root, "incomplete.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using (var manifest = new StreamWriter(zip.CreateEntry(".pocketmc-worlds.json").Open()))
                manifest.Write("[\"demo\",\"missingworld\"]");
            using var file = new StreamWriter(zip.CreateEntry("demo/level.dat").Open());
            file.Write("replacement");
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.RestoreBackupAsync(_instance, path));
        Assert.Equal("original", File.ReadAllText(Path.Combine(_root, "demo", "level.dat")));
        Assert.Empty(Directory.GetDirectories(_root, ".restore-stage-*"));
    }

    [Fact]
    public void UnreadableTransactionJournalCannotReportSuccessfulCommit()
    {
        var journal = Path.Combine(_root, ".pocketmc-file-transaction.json");
        File.WriteAllText(journal, "{incomplete");
        Assert.Throws<System.Text.Json.JsonException>(() => InstanceFileTransaction.Complete(_root));
        Assert.True(File.Exists(journal));
    }

    [Fact]
    public void NewReplacementNeverOverwritesUnreadablePendingRecoveryJournal()
    {
        var journal=Path.Combine(_root,".pocketmc-file-transaction.json");
        File.WriteAllText(journal,"{interrupted");string before=File.ReadAllText(Path.Combine(_root,"demo","level.dat"));
        var stage=Path.Combine(_root,"staged");File.WriteAllText(stage,"new");
        Assert.Throws<System.Text.Json.JsonException>(()=>InstanceFileTransaction.Commit(_root,new[]{new InstanceFileTransaction.Replacement(stage,"demo/level.dat")}));
        Assert.Equal("{interrupted",File.ReadAllText(journal));Assert.True(File.Exists(stage));Assert.Equal(before,File.ReadAllText(Path.Combine(_root,"demo","level.dat")));
    }

    private sealed class Runner(FakeConsoleLogService logs) : IProcessRunner
    {
        public List<string> Commands { get; } = new();
        public string State { get; set; } = "Running";
        public bool AlreadyOff { get; set; }
        public string? FailOn { get; set; }
        public Task SendCommandAsync(ServerInstance instance, string command)
        {
            Commands.Add(command);
            if (FailOn == command) throw new IOException("command transport failed");
            if(command=="save hold") return Task.CompletedTask;
            if(command=="save query"){logs.WriteLog(instance.Slug,"[2026-12-23 INFO] [Server] Data saved. Files are now ready to be copied. worlds/demo/level.dat:5");
                logs.WriteLog(instance.Slug,"[Server] db/CURRENT:7");return Task.CompletedTask;}
            if(command=="save resume"){logs.WriteLog(instance.Slug,"[Server] Changes to the world are resumed.");return Task.CompletedTask;}
            var reply = command switch
            {
                "save-off" when AlreadyOff => "Saving is already turned off",
                "save-off" => "Automatic saving is now disabled",
                "save-all flush" => "Saved the game",
                "save-on" => "Automatic saving is now enabled",
                _ => throw new InvalidOperationException(command)
            };
            logs.WriteLog(instance.Slug, "[10:15:45] [Server thread/INFO]: " + reply);
            return Task.CompletedTask;
        }
        public bool TryGetRunningInfo(string slug, out int pgid, out string state) { pgid = 1; state = State; return State != "Stopped"; }
        public event Action<string,string>? StateChanged { add {} remove {} }
        public Task StartAsync(ServerInstance i, bool isAutoRestart = false) => throw new NotSupportedException();
        public Task StopAsync(ServerInstance i) => throw new NotSupportedException();
        public Task StopAllAsync() => throw new NotSupportedException();
        public IReadOnlyList<string> GetRunningSlugs() => Array.Empty<string>();
        public DateTime? GetSessionStartTime(string s) => null;
    }
}
