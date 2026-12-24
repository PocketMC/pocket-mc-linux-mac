using System.Diagnostics;

namespace PocketMC.Infrastructure.Services;

public class ProcessMetricsTracker
{
    public record ProcessMetrics(double CpuPercentage, long MemoryBytes);
    private sealed record Sample(long Timestamp, Dictionary<int, (long Started, TimeSpan Cpu)> Times);
    private readonly Dictionary<int, Sample> _samples = new();
    private readonly object _gate = new();
    private long _treeTimestamp;
    private Dictionary<int, List<int>> _children = new();

    public ProcessMetrics GetGroupMetrics(int parentPid)
    {
        if (parentPid <= 0) return new(0, 0);
        lock (_gate)
        {
            var now = Stopwatch.GetTimestamp();
            if (_treeTimestamp == 0 || Stopwatch.GetElapsedTime(_treeTimestamp, now).TotalSeconds >= 1)
            {
                // One topology snapshot per dashboard tick, not a separate ps for each server.
                _children = ReadUnixProcessTree();
                _treeTimestamp = now;
                foreach (var obsolete in _samples.Where(kv => Stopwatch.GetElapsedTime(kv.Value.Timestamp, now).TotalMinutes > 5)
                    .Select(kv => kv.Key).ToArray()) _samples.Remove(obsolete);
            }
            _samples.TryGetValue(parentPid, out var previous);
            var times = new Dictionary<int, (long Started, TimeSpan Cpu)>();
            var pending = new Stack<int>(); pending.Push(parentPid);
            var seen = new HashSet<int>();
            double usedMs = 0;
            long rss = 0;
            while (pending.TryPop(out var pid))
            {
                if (!seen.Add(pid)) continue;
                try
                {
                    using var process = Process.GetProcessById(pid);
                    if (process.HasExited) continue;
                    var current = (Started: process.StartTime.ToUniversalTime().Ticks, Cpu: process.TotalProcessorTime);
                    rss += process.WorkingSet64;
                    times[pid] = current;
                    if (previous != null && previous.Times.TryGetValue(pid, out var last) && last.Started == current.Started)
                        usedMs += Math.Max(0, (current.Cpu - last.Cpu).TotalMilliseconds);
                    if (_children.TryGetValue(pid, out var children))
                        foreach (var child in children) pending.Push(child);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
                {
                    // Process exited or became inaccessible between topology and sampling.
                }
            }
            _samples[parentPid] = new Sample(now, times);
            var elapsed = previous == null ? 0 : Stopwatch.GetElapsedTime(previous.Timestamp, now).TotalMilliseconds;
            return new(elapsed <= 0 ? 0 : Math.Clamp(100 * usedMs / elapsed, 0, 100d * Environment.ProcessorCount), rss);
        }
    }

    private static Dictionary<int, List<int>> ReadUnixProcessTree()
    {
        var children = new Dictionary<int, List<int>>();
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())) return children;
        try
        {
            using var ps = Process.Start(new ProcessStartInfo("ps", "-A -o pid=,ppid=")
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
            if (ps == null) return children;
            string? line;
            while ((line = ps.StandardOutput.ReadLine()) != null)
            {
                var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 2 || !int.TryParse(fields[0], out var pid) || !int.TryParse(fields[1], out var parent)) continue;
                if (!children.TryGetValue(parent, out var list)) children[parent] = list = new();
                list.Add(pid);
            }
            ps.WaitForExit();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Still report the root process on systems without ps.
        }
        return children;
    }
}
