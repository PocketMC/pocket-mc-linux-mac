using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace PocketMC.Core.Services;

public static class RuntimeProbe
{
    public static string? JavaMajor(string? output)
    {
        if (string.IsNullOrEmpty(output)) return null;
        var match = Regex.Match(output, @"\b(?:openjdk|java) version\s+""(?:1\.)?(\d+)", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    // Drain both pipes concurrently. Keep a bounded prefix; a noisy binary, hung
    // process, or child inheriting its pipes must not block the runtime manager.
    public static async Task<string?> VersionAsync(string executable, string argument, TimeSpan? timeout = null)
    {
        if (!File.Exists(executable)) return null;
        using var p = new Process { StartInfo = new ProcessStartInfo(executable)
        {
            ArgumentList = { argument }, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        }};
        using var deadline = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(3));
        try
        {
            p.Start();
            var stdout = DrainAsync(p.StandardOutput, deadline.Token);
            var stderr = DrainAsync(p.StandardError, deadline.Token);
            await Task.WhenAll(stdout, stderr, p.WaitForExitAsync(deadline.Token)).WaitAsync(deadline.Token).ConfigureAwait(false);
            return p.ExitCode == 0 ? await stdout + "\n" + await stderr : null;
        }
        catch (OperationCanceledException)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (InvalidOperationException) {} catch (System.ComponentModel.Win32Exception) {}
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    private static async Task<string> DrainAsync(StreamReader reader, CancellationToken token)
    {
        var output = new StringBuilder();
        var buffer = new char[2048];
        int n;
        while ((n = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
            output.Append(buffer, 0, Math.Min(n, 8192 - output.Length));
        return output.ToString();
    }
}
