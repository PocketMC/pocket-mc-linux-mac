using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using PocketMC.Core.Services;

namespace PocketMC.RemoteControl.Tunnels;

public sealed record PlayitRuntimeSpec(string Asset, string DownloadHash, string BinaryHash, bool Archived)
{
    public string Url => $"https://github.com/playit-cloud/playit-agent/releases/download/v2.1.0/{Asset}";
}

public class PlayitHttpsTunnelProvider : IRemoteTunnelProvider
{
    private readonly ISettingsService _settingsService;
    private readonly TunnelProcessGroupManager _processManager;
    private readonly HttpClient _httpClient;
    private readonly PlayitConnectionEvents _events;
    public bool IsConnected => IsRunning && _events.AgentConfirmed;

    public const string GameAgentId = "playit-game-agent";
    public string ProviderId => GameAgentId;
    public string DisplayName => "Playit.gg Game Tunnel Agent";
    public bool IsRunning => _processManager.IsRunning;
    public TunnelProcessGroupManager ProcessManager => _processManager;

    public PlayitHttpsTunnelProvider(ISettingsService settingsService, INotificationService? notifications = null)
    {
        _settingsService = settingsService;
        _processManager = new TunnelProcessGroupManager();
        _events = new(settingsService, notifications);
        _processManager.OutputLineReceived += _events.ObserveDaemonLine;
        _httpClient = new HttpClient();
    }

    private readonly SemaphoreSlim _lifecycle = new(1, 1);

    public Task<bool> StartAsync() => StartAsync(CancellationToken.None);

    public async Task<bool> StartAsync(CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_processManager.IsRunning) return true;
            var secret = _settingsService.Settings.PlayitPartnerConnection?.SecretKey;
            if (string.IsNullOrWhiteSpace(secret)) return false;
            var binPath = await DownloadBinaryAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(binPath)) return false;

            string settingsDir = _settingsService.GetSettingsDirectory();
            var secretPath = Path.Combine(settingsDir, "playit-secret.txt");
            await WritePrivateSecretAsync(secretPath, secret).ConfigureAwait(false);
            var startInfo = new ProcessStartInfo(binPath) { UseShellExecute = false, CreateNoWindow = true };
            startInfo.ArgumentList.Add("--secret-path");
            startInfo.ArgumentList.Add(secretPath);
            startInfo.ArgumentList.Add("--socket-path");
            startInfo.ArgumentList.Add(Path.Combine(settingsDir, $"playit-{Environment.ProcessId}.sock"));
            cancellationToken.ThrowIfCancellationRequested();
            _events.StartDaemonRun();
            _processManager.StartProcess(startInfo);
            return _processManager.IsRunning;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception or TaskCanceledException)
        {
            return false;
        }
        finally { _lifecycle.Release(); }
    }

    private static async Task WritePrivateSecretAsync(string destination, string secret)
    {
        var temporary = destination + $".{Guid.NewGuid():N}.tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var output = new FileStream(temporary, options))
                await output.WriteAsync(Encoding.UTF8.GetBytes(secret)).ConfigureAwait(false);
            File.Move(temporary, destination, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { _events.StopDaemonRun(); _processManager.StopProcessGroup(); }
        finally { _lifecycle.Release(); }
    }

    public Task<string> GetStatusAsync()
    {
        return Task.FromResult(_processManager.IsRunning ? "Running" : "Stopped");
    }

    // Playit v2.1.0 Linux release assets are the daemon, not the CLI. On macOS
    // the CLI and daemon are separate members of one universal archive.
    public static PlayitRuntimeSpec? ResolveDownloadSpec(OSPlatform platform, Architecture architecture)
    {
        if (architecture is not (Architecture.X64 or Architecture.Arm64)) return null;
        if (platform == OSPlatform.OSX)
            return new("playit-macos-universal.tar.gz", "f330bdb615b19b247f6149187eb03b2d4622ce60e6c1b0af6e87feb84366dc56",
                "c1eedc9b22d60f96174b43d7c9bab863473a9a70010ca2e17960f47083498903", true);
        if (platform != OSPlatform.Linux) return null;
        string hash = architecture == Architecture.Arm64 ? "b72725a627685e0064ba3c5ccf3ac5ba45278620e3fc1bba1bb5d9f8ec40a538"
                                                       : "86f36c295f281b575269c216d58268c4ebdb7efa7fe9d012542295cc7d043e24";
        return new(architecture == Architecture.Arm64 ? "playit-linux-aarch64" : "playit-linux-amd64", hash, hash, false);
    }

    private async Task<string> DownloadBinaryAsync(CancellationToken cancellationToken)
    {
        var platform = OperatingSystem.IsMacOS() ? OSPlatform.OSX : OperatingSystem.IsLinux() ? OSPlatform.Linux : OSPlatform.Windows;
        var spec = ResolveDownloadSpec(platform, RuntimeInformation.ProcessArchitecture);
        if (spec == null) return "";
        var binDir = Directory.CreateDirectory(Path.Combine(_settingsService.GetSettingsDirectory(), "bin")).FullName;
        var path = Path.Combine(binDir, "playitd-v2.1.0");
        if (File.Exists(path) && await MatchesAsync(path, spec.BinaryHash).ConfigureAwait(false)) return path;
        var download = Path.Combine(binDir, $".playit-{Guid.NewGuid():N}.download");
        var extracted = download + ".daemon";
        try
        {
            using var response = await _httpClient.GetAsync(spec.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return "";
            await using (var file = new FileStream(download, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await response.Content.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
            if (!await MatchesAsync(download, spec.DownloadHash).ConfigureAwait(false)) return "";
            var candidate = download;
            if (spec.Archived)
            {
                using var compressed = File.OpenRead(download);
                using var zip = new GZipStream(compressed, CompressionMode.Decompress);
                using var tar = new TarReader(zip);
                TarEntry? entry;
                while ((entry = tar.GetNextEntry()) != null)
                {
                    if (entry.Name != "playit-macos-universal/playitd" ||
                        entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.DataStream == null) continue;
                    await using var file = new FileStream(extracted, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await entry.DataStream.CopyToAsync(file).ConfigureAwait(false);
                    break;
                }
                if (!File.Exists(extracted) || !await MatchesAsync(extracted, spec.BinaryHash).ConfigureAwait(false)) return "";
                candidate = extracted;
            }
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(candidate, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.Move(candidate, path, overwrite: true);
            return path;
        }
        finally
        {
            File.Delete(download);
            File.Delete(extracted);
        }
    }

    private static async Task<bool> MatchesAsync(string path, string hash)
    {
        await using var binary = File.OpenRead(path);
        var actual = await SHA256.HashDataAsync(binary).ConfigureAwait(false);
        return string.Equals(Convert.ToHexString(actual), hash, StringComparison.OrdinalIgnoreCase);
    }
}
