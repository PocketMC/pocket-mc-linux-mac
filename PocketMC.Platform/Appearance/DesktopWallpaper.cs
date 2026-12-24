using System.Diagnostics;
using System.Text;

namespace PocketMC.Platform.Appearance;

/// Reads wallpaper preferences only. Never launches a shell, changes desktop preferences,
/// downloads a remote URI, or asks macOS to automate System Events/Finder.
public sealed class DesktopWallpaper
{
    public delegate Task<string?> Query(string executable, string[] arguments, CancellationToken token);
    private readonly Query _query;
    public DesktopWallpaper(Query? query = null) => _query = query ?? RunQueryAsync;

    public Task<string?> DiscoverAsync(bool dark, CancellationToken token) => DiscoverAsync(
        OperatingSystem.IsMacOS() ? "mac" : OperatingSystem.IsLinux() ? "linux" : "other",
        Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? Environment.GetEnvironmentVariable("DESKTOP_SESSION") ?? "",
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        dark, token);

    public async Task<string?> DiscoverAsync(string platform, string desktop, string configRoot, bool dark, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (platform == "mac")
        {
            const string query = "ObjC.import('AppKit'); var u=$.NSWorkspace.sharedWorkspace.desktopImageURLForScreen($.NSScreen.mainScreen); " +
                                 "u && !u.isNil() && u.isFileURL ? ObjC.unwrap(u.path) : ''";
            return LocalFile(await _query("/usr/bin/osascript", new[] { "-l", "JavaScript", "-e", query }, token));
        }
        if (platform != "linux") return null;
        bool Has(string id) => desktop.Contains(id, StringComparison.OrdinalIgnoreCase);

        if (Has("KDE") || Has("plasma"))
        {
            var config = Path.Combine(configRoot, "plasma-org.kde.plasma.desktop-appletsrc");
            if (!File.Exists(config) || new FileInfo(config).Length > 8 * 1024 * 1024) return null;
            var lines = await File.ReadAllLinesAsync(config, token);
            var imageSection = false;
            string? standard = null, darkImage = null;
            foreach (var line in lines.Append("[end]"))
            {
                if (line.StartsWith('['))
                {
                    if (imageSection && (dark ? darkImage ?? standard : standard ?? darkImage) is { } image) return image;
                    imageSection = line.StartsWith("[Containments][", StringComparison.Ordinal) &&
                        line.EndsWith("][Wallpaper][org.kde.image][General]", StringComparison.Ordinal);
                    standard = darkImage = null;
                }
                else if (imageSection && line.StartsWith("Image=", StringComparison.Ordinal)) standard = LocalFile(line[6..]);
                else if (imageSection && line.StartsWith("ImageDark=", StringComparison.Ordinal)) darkImage = LocalFile(line[10..]);
            }
            return null;
        }
        if (Has("xfce"))
        {
            var properties = await _query("/usr/bin/xfconf-query", new[] { "-c", "xfce4-desktop", "-l" }, token);
            var keys = (properties ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var key in keys.Where(k => k.StartsWith("/backdrop/", StringComparison.Ordinal) &&
                k.EndsWith("/last-image", StringComparison.Ordinal)).OrderByDescending(k => k.Contains("/workspace0/")).Take(4))
            {
                if (LocalFile(await _query("/usr/bin/xfconf-query", new[] { "-c", "xfce4-desktop", "-p", key }, token)) is { } path) return path;
            }
            return null;
        }
        if (Has("GNOME") || Has("Unity") || Has("Budgie") || Has("Cinnamon") || Has("MATE"))
        {
            var schema = Has("Cinnamon") ? "org.cinnamon.desktop.background" : Has("MATE") ? "org.mate.background" : "org.gnome.desktop.background";
            var keys = Has("MATE") ? new[] { "picture-filename" } : dark ? new[] { "picture-uri-dark", "picture-uri" } : new[] { "picture-uri" };
            foreach (var key in keys)
                if (LocalFile(await _query("/usr/bin/gsettings", new[] { "get", schema, key }, token)) is { } path) return path;
        }
        return null;
    }

    public static string? LocalFile(string? raw)
    {
        var value = raw?.Trim();
        if (string.IsNullOrEmpty(value)) return null;
        if (value.Length >= 2 && value[0] == value[^1] && value[0] is '\'' or '"')
            value = value[1..^1].Replace("\\'", "'").Replace("\\\\", "\\");
        if (value.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || !uri.IsFile ||
                (uri.Host.Length != 0 && !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))) return null;
            value = uri.LocalPath;
        }
        if (!Path.IsPathFullyQualified(value) || value.StartsWith("//", StringComparison.Ordinal) ||
            value.Any(char.IsControl)) return null;
        return File.Exists(value) ? value : null;
    }

    private static async Task<string?> RunQueryAsync(string executable, string[] arguments, CancellationToken token)
    {
        if (!File.Exists(executable)) return null;
        var start = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        using var proc = new Process { StartInfo = start };
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            if (!proc.Start()) return null;
            var stdout = ReadBoundedAsync(proc.StandardOutput, wait.Token);
            var stderr = ReadBoundedAsync(proc.StandardError, wait.Token);
            await Task.WhenAll(proc.WaitForExitAsync(wait.Token), stdout, stderr);
            return proc.ExitCode == 0 ? await stdout : null;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (System.ComponentModel.Win32Exception) { return null; }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader input, CancellationToken token)
    {
        var text = new StringBuilder(); var buffer = new char[2048];
        int count;
        while ((count = await input.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            if (text.Length < 65536) text.Append(buffer, 0, Math.Min(count, 65536 - text.Length));
        }
        return text.ToString();
    }
}
