using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PocketMC.Core.Services;

namespace PocketMC.Platform.Lifecycle;

public sealed class SingleInstanceService : ISingleInstanceService
{
    private const int MaxRequestBytes = 4096;
    private readonly string _ipcDir;
    private readonly ILogger<SingleInstanceService>? _logger;
    private FileStream? _lease;
    private readonly CancellationTokenSource _stop = new();
    private Task? _listener;
    private bool _disposed;
    public bool IsFirstInstance => _lease != null;

    public SingleInstanceService(string? customSocketPath = null, ILogger<SingleInstanceService>? logger = null)
    {
        _ipcDir = (customSocketPath ?? GetDefaultSocketPath()) + ".ipc";
        _logger = logger;
    }

    // Per-user path, deliberately not /tmp/<predictable-user>. Kept under the old
    // method name for API compatibility. No dependency on a desktop session bus.
    public static string GetDefaultSocketPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "pocketmc", "activation");

    public bool TryAcquireLock()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lease != null) return true;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(_ipcDir);
        else Directory.CreateDirectory(_ipcDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if ((File.GetAttributes(_ipcDir) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Refusing a linked activation directory.");
        if (!OperatingSystem.IsWindows() && ((int)File.GetUnixFileMode(_ipcDir) & 63) != 0)
            throw new IOException("PocketMC's activation directory is not private to this account.");

        try
        {
            // The OS releases this advisory lock, including after a crash; never
            // unlink a lock file a competing process might already have opened.
            _lease = new FileStream(Path.Combine(_ipcDir, "owner.lock"), FileMode.OpenOrCreate,
                                    FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException) { return false; }
    }

    public void StartListening(Action<string[]> onArgumentsReceived)
    {
        if (!IsFirstInstance || _disposed || _listener != null) return;
        var token = _stop.Token;
        _listener = Task.Run(async () =>
        {
            using var signal = new SemaphoreSlim(0, 1);
            void Signal() { try { signal.Release(); } catch (SemaphoreFullException) { } catch (ObjectDisposedException) { } }
            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(_ipcDir, "*.request") { NotifyFilter = NotifyFilters.FileName };
                watcher.Renamed += (_, _) => Signal();
                watcher.Created += (_, _) => Signal();
                watcher.Error += (_, _) => Signal();
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                _logger?.LogDebug(ex, "Falling back to polling for local activations.");
            }

            using (watcher)
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        foreach (var path in Directory.EnumerateFiles(_ipcDir, "*.request"))
                        {
                            if (token.IsCancellationRequested) break;
                            try
                            {
                                var info = new FileInfo(path);
                                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > MaxRequestBytes ||
                                    DateTime.UtcNow - info.LastWriteTimeUtc > TimeSpan.FromSeconds(30)) continue;
                                var args = JsonSerializer.Deserialize<string[]>(await File.ReadAllBytesAsync(path, token));
                                if (args is { Length: <= 16 }) onArgumentsReceived(args);
                            }
                            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
                            { _logger?.LogDebug(ex, "Ignoring unreadable local activation."); }
                            finally { try { File.Delete(path); } catch (IOException) { } }
                        }
                        await signal.WaitAsync(watcher == null ? TimeSpan.FromMilliseconds(300) : TimeSpan.FromSeconds(2), token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger?.LogDebug(ex, "Local activation directory temporarily unavailable.");
                        await Task.Delay(300, token);
                    }
                }
            }
        }, token);
    }

    public async Task<bool> SendArgumentsToExistingInstanceAsync(string[] args)
    {
        if (_disposed || IsFirstInstance || args.Length > 16) return false;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(args);
        if (bytes.Length > MaxRequestBytes) return false;
        string stage = Path.Combine(_ipcDir, Guid.NewGuid().ToString("N") + ".tmp");
        string request = Path.ChangeExtension(stage, ".request");
        try
        {
            await File.WriteAllBytesAsync(stage, bytes);
            File.Move(stage, request); // Listener sees either the entire payload or none.
            for (var i = 0; i < 100; i++)
            {
                if (!File.Exists(request)) return true;
                await Task.Delay(40);
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { _logger?.LogDebug(ex, "Could not hand off activation."); return false; }
        finally
        {
            try { File.Delete(stage); File.Delete(request); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public void RegisterUrlProtocol()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath))
            {
                return;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                RegisterLinuxDesktopEntry(exePath);
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                RegisterWindowsProtocol(exePath);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Failed to register custom URL protocol.");
        }
    }

    private static void RegisterLinuxDesktopEntry(string exePath)
    {
        try
        {
            string appsDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local", "share", "applications");
            Directory.CreateDirectory(appsDir);

            string desktopFilePath = Path.Combine(appsDir, "pocketmc.desktop");
            string content = $@"[Desktop Entry]
Name=PocketMC
Comment=Minecraft Server Manager
Exec=""{exePath}"" %u
Icon=pocketmc
Terminal=false
Type=Application
Categories=Game;Utility;
MimeType=x-scheme-handler/pocketmc;
";
            File.WriteAllText(desktopFilePath, content);

            // Register default scheme handler via xdg-mime if available
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "xdg-mime",
                    Arguments = "default pocketmc.desktop x-scheme-handler/pocketmc",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var proc = Process.Start(psi);
                proc?.WaitForExit(2000);
            }
            catch
            {
                // xdg-mime might not be installed
            }
        }
        catch
        {
            // Non-critical
        }
    }

    private static void RegisterWindowsProtocol(string exePath)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;

        try
        {
            using var classesKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Classes", true);
            if (classesKey == null) return;

            using var schemeKey = classesKey.CreateSubKey("pocketmc");
            if (schemeKey == null) return;

            schemeKey.SetValue("", "PocketMC URL Protocol");
            schemeKey.SetValue("URL Protocol", "");

            using var defaultIconKey = schemeKey.CreateSubKey("DefaultIcon");
            defaultIconKey?.SetValue("", $"\"{exePath}\",0");

            using var commandKey = schemeKey.CreateSubKey(@"shell\open\command");
            commandKey?.SetValue("", $"\"{exePath}\" \"%1\"");
        }
        catch
        {
            // Non-critical
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _stop.Cancel();
        try { _listener?.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        finally
        {
            _lease?.Dispose();
            _lease = null;
            _stop.Dispose();
        }
    }
}
