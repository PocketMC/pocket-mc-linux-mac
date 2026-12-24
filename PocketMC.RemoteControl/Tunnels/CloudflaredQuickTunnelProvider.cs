using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Utils;

namespace PocketMC.RemoteControl.Tunnels;

public sealed record CloudflaredDownloadSpec(string Url, bool IsTarGz);

public class CloudflaredQuickTunnelProvider : IRemoteTunnelProvider
{
    private readonly ISettingsService _settingsService;
    private readonly TunnelProcessGroupManager _processManager;
    private readonly HttpClient _httpClient;
    private volatile string _publicUrl = "";
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private static readonly Regex TunnelAddress = new(
        @"https://[a-z0-9-]+\.trycloudflare\.com(?![a-z0-9.-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public string ProviderId => "cloudflared-quick";
    public string DisplayName => "Cloudflared Quick Tunnel";
    public string PublicUrl => IsRunning ? _publicUrl : "";
    public bool IsRunning => _publicUrl.Length != 0 && _processManager.IsRunning;

    public CloudflaredQuickTunnelProvider(ISettingsService settingsService)
    {
        _settingsService = settingsService;
        _processManager = new TunnelProcessGroupManager();
        _httpClient = new HttpClient();
    }

    public Task<bool> StartAsync() => StartAsync(CancellationToken.None);

    public async Task<bool> StartAsync(CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var remote = _settingsService.Settings.RemoteControl;
            if (!remote.Enabled || remote.AccessMode != PocketMC.Core.Models.RemoteAccessMode.CloudflaredQuickTunnel ||
                !remote.RequireAuthentication || string.IsNullOrWhiteSpace(remote.PasswordHash))
                return false;
            if (IsRunning) return true;
            _publicUrl = "";
            var binPath = await DownloadBinaryAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(binPath)) return false;
            var port = _settingsService.Settings.RemoteControl.Port;
            var startInfo = new ProcessStartInfo(binPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("tunnel");
            startInfo.ArgumentList.Add("--url");
            startInfo.ArgumentList.Add($"http://127.0.0.1:{(port == 0 ? 8080 : port)}");
            var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnLine(string line)
            {
                var match = TunnelAddress.Match(line);
                if (match.Success) ready.TrySetResult(match.Value);
            }
            // The process manager is the only reader of the redirected pipes.
            // Subscribe before launch: the agent may print its URL immediately.
            _processManager.OutputLineReceived += OnLine;
            try
            {
                _processManager.StartProcess(startInfo);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                var exit = _processManager.WaitForExitAsync(deadline.Token);
                await Task.WhenAny(ready.Task, exit).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!ready.Task.IsCompletedSuccessfully || !_processManager.IsRunning)
                {
                    RecordStatus("Agent exited or timed out before providing a dashboard address.");
                    return false;
                }
                _publicUrl = await ready.Task.ConfigureAwait(false);
                RecordStatus("Dashboard tunnel ready.");
                await deadline.CancelAsync().ConfigureAwait(false);
                return true;
            }
            finally
            {
                _processManager.OutputLineReceived -= OnLine;
                if (_publicUrl.Length == 0) _processManager.StopProcessGroup();
            }
        }
        finally { _lifecycle.Release(); }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            _publicUrl = "";
            _processManager.StopProcessGroup();
        }
        finally { _lifecycle.Release(); }
    }

    private void RecordStatus(string message)
    {
        // Only bounded, application-authored status messages. Never persist provider
        // output, access URLs, or credentials in the diagnostics file.
        try
        {
            var directory = Directory.CreateDirectory(_settingsService.GetLogsDirectory()).FullName;
            var file = new FileInfo(Path.Combine(directory, "tunnels.log"));
            if (file.Exists && file.Length > 1024 * 1024)
                file.MoveTo(file.FullName + ".previous", true);
            File.AppendAllText(Path.Combine(directory, "tunnels.log"), $"{DateTimeOffset.UtcNow:O} {message}{Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public Task<string> GetStatusAsync()
    {
        if (_processManager.IsRunning && !string.IsNullOrEmpty(_publicUrl))
        {
            return Task.FromResult($"Running: {_publicUrl}");
        }
        return Task.FromResult("Stopped");
    }

    public static CloudflaredDownloadSpec ResolveDownloadSpec(OSPlatform platform, Architecture arch)
    {
        if (platform == OSPlatform.OSX)
        {
            string url = arch == Architecture.Arm64
                ? "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-darwin-arm64.tgz"
                : "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-darwin-amd64.tgz";
            return new CloudflaredDownloadSpec(url, IsTarGz: true);
        }

        if (platform == OSPlatform.Linux)
        {
            string url = arch == Architecture.Arm64
                ? "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-linux-arm64"
                : "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-linux-amd64";
            return new CloudflaredDownloadSpec(url, IsTarGz: false);
        }

        return new CloudflaredDownloadSpec(string.Empty, IsTarGz: false);
    }

    private async Task<string> DownloadBinaryAsync(CancellationToken cancellationToken)
    {
        var binDir = Path.Combine(_settingsService.GetSettingsDirectory(), "bin");
        Directory.CreateDirectory(binDir);

        var platform = RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
            ? OSPlatform.OSX
            : (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? OSPlatform.Linux : OSPlatform.Windows);

        var spec = ResolveDownloadSpec(platform, RuntimeInformation.ProcessArchitecture);
        if (string.IsNullOrWhiteSpace(spec.Url))
        {
            return string.Empty;
        }

        string binPath = Path.Combine(binDir, "cloudflared");
        if (!File.Exists(binPath))
        {
            using var response = await _httpClient.GetAsync(spec.Url, cancellationToken);
            if (!response.IsSuccessStatusCode) return string.Empty;

            if (spec.IsTarGz)
            {
                string tempArchive = Path.Combine(binDir, $"cloudflared-{Guid.NewGuid():N}.tgz");
                string extractDir = Path.Combine(binDir, $"cf-extract-{Guid.NewGuid():N}");
                try
                {
                    byte[] bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                    await File.WriteAllBytesAsync(tempArchive, bytes);
                    SafeZipExtractor.ExtractTarGz(tempArchive, extractDir);

                    string? extractedBin = Directory.EnumerateFiles(extractDir, "cloudflared", SearchOption.AllDirectories)
                        .FirstOrDefault();
                    if (string.IsNullOrWhiteSpace(extractedBin) || !File.Exists(extractedBin))
                    {
                        return string.Empty;
                    }

                    File.Move(extractedBin, binPath, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(tempArchive)) File.Delete(tempArchive); } catch { }
                    try { if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true); } catch { }
                }
            }
            else
            {
                byte[] bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                await File.WriteAllBytesAsync(binPath, bytes);
            }

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && File.Exists(binPath))
            {
                File.SetUnixFileMode(binPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
        }
        return binPath;
    }
}
