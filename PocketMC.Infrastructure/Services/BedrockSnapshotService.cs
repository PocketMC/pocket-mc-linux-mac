using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using System.Threading.Tasks;
using PocketMC.Core.Models;
using PocketMC.Core.Services;

namespace PocketMC.Infrastructure.Services;

public static class BedrockSnapshotService
{
    private static readonly Regex Ready = new(@"^Data saved\.\s*Files are now ready to be copied\.\s*",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    private static readonly Regex Resumed = new(@"^Changes to the (?:level|world) are resumed\.?$", RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    private static readonly Regex Prefix = new(@"^\s*(?:\[[^\]\r\n]+\]\s*)+",RegexOptions.CultureInvariant);
    private const int MaxFiles=500_000;
    private const long MaxSnapshotBytes=64L*1024*1024*1024;
    public static async Task<string> StageAsync(
        IProcessRunner processRunner,
        IConsoleLogService logService,
        ServerInstance instance,
        string worldDirectory,
        string stagingDirectory,
        CancellationToken cancellationToken = default,
        TimeSpan? responseTimeout = null)
    {
        if (!processRunner.TryGetRunningInfo(instance.Slug, out _, out string state) ||
            !string.Equals(state, "Running", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("BDS must be running before taking a live snapshot.");
        }

        var lines = Channel.CreateBounded<string>(256);
        int overflow = 0;

        void Receive(string slug, string line)
        {
            if (!string.Equals(slug, instance.Slug, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (line.Length > 1_048_576 || !lines.Writer.TryWrite(line))
            {
                Interlocked.Exchange(ref overflow,1);
            }
        }

        logService.LogReceived += Receive;
        bool holdAttempted = false;

        try
        {
            holdAttempted = true;
            await processRunner.SendCommandAsync(instance, "save hold")
                .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(responseTimeout ?? TimeSpan.FromSeconds(30));

            var entries = new List<(string Path, long Length)>();
            bool ready = false;
            long totalBytes=0;
            void Parse(string message)
            {
                string text=NormalizeConsoleLine(message);
                var marker=Ready.Match(text);
                if(marker.Success){ready=true;text=text[marker.Length..].Trim();}
                if(!ready || text.Length==0) return;
                // Normal server activity can be interleaved; file responses end
                // in a decimal snapshot length (including zero).
                if(!Regex.IsMatch(text,@":\s*\d+\s*(?:,|$)")) return;
                foreach(string entry in text.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
                {
                    int delimiter=entry.LastIndexOf(':');
                    if(delimiter<=0 || !long.TryParse(entry[(delimiter+1)..].Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out long length))
                        throw new InvalidDataException("BDS returned an invalid file list.");
                    totalBytes=checked(totalBytes+length);
                    if(entries.Count>=MaxFiles || totalBytes>MaxSnapshotBytes) throw new InvalidDataException("BDS snapshot exceeds supported bounds.");
                    entries.Add((entry[..delimiter].Trim(),length));
                }
            }
            while (entries.Count == 0)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (!processRunner.TryGetRunningInfo(instance.Slug, out _, out string currentState) ||
                    !string.Equals(currentState,"Running",StringComparison.OrdinalIgnoreCase) || Volatile.Read(ref overflow)!=0)
                    throw new InvalidOperationException("BDS snapshot output was interrupted or exceeded its safe limit.");
                await processRunner.SendCommandAsync(instance,"save query").WaitAsync(TimeSpan.FromSeconds(5),deadline.Token);
                using var window=CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                window.CancelAfter(TimeSpan.FromSeconds(1));
                try{while(entries.Count==0) Parse(await lines.Reader.ReadAsync(window.Token));}
                catch(OperationCanceledException) when(!deadline.IsCancellationRequested){}
            }
            // Some BDS versions emit the list across several console lines.
            // Collect following lines until a brief quiet window; don't publish
            // the first partial response as a complete snapshot.
            while(true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                using var quiet=CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                quiet.CancelAfter(TimeSpan.FromMilliseconds(150));
                try{Parse(await lines.Reader.ReadAsync(quiet.Token));}
                catch(OperationCanceledException) when(!deadline.IsCancellationRequested){break;}
            }
            if (Volatile.Read(ref overflow)!=0) throw new InvalidDataException("Incomplete BDS console file list.");
            using var copyBudget=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            copyBudget.CancelAfter(TimeSpan.FromMinutes(20));
            string worldRelative = Path.GetRelativePath(instance.Path, worldDirectory)
                .Replace('\\', '/')
                .TrimEnd('/');
            string worldLeaf = Path.GetFileName(worldDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

            string stagedWorldDir = PathSafety.ValidateContainedPath(stagingDirectory, worldRelative)
                ?? throw new InvalidDataException("Unsafe staged world path.");

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            byte[] buffer = new byte[81920];

            foreach ((string rawEntryPath, long expectedLength) in entries)
            {
                copyBudget.Token.ThrowIfCancellationRequested();
                string relative = rawEntryPath.Replace('\\', '/');
                string? worldRelativeFile = ExtractWorldRelativePath(relative, worldRelative, worldLeaf);
                if (worldRelativeFile == null || !seen.Add(worldRelativeFile))
                {
                    throw new InvalidDataException("The BDS snapshot contains a duplicate file or a file outside the configured world.");
                }

                string source = PathSafety.ValidateContainedPath(worldDirectory, worldRelativeFile)
                    ?? throw new InvalidDataException("Unsafe BDS snapshot source.");
                string destination = PathSafety.ValidateContainedPath(stagedWorldDir, worldRelativeFile)
                    ?? throw new InvalidDataException("Unsafe BDS snapshot destination.");

                if (LinkedComponent(worldDirectory,worldRelativeFile))
                {
                    throw new InvalidDataException("Symbolic links are not permitted in BDS snapshot sources.");
                }

                if (LinkedComponent(stagingDirectory,Path.GetRelativePath(stagingDirectory,destination)))
                {
                    throw new InvalidDataException("Symbolic links are not permitted in BDS snapshot destinations.");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (input.Length < expectedLength)
                {
                    throw new EndOfStreamException("A BDS snapshot file is shorter than the confirmed length.");
                }

                await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                long remaining = expectedLength;
                while (remaining > 0)
                {
                    int readCount = await input.ReadAsync(
                        buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)),
                        copyBudget.Token);
                    if (readCount == 0)
                    {
                        throw new EndOfStreamException("BDS snapshot copying ended before the confirmed length.");
                    }

                    await output.WriteAsync(buffer.AsMemory(0, readCount), copyBudget.Token);
                    remaining -= readCount;
                }
            }

            if (!File.Exists(Path.Combine(stagedWorldDir, "level.dat")))
            {
                throw new InvalidDataException("The confirmed BDS snapshot does not contain level.dat; a stopped backup is required.");
            }

            return stagedWorldDir;
        }
        finally
        {
            try
            {
                if (holdAttempted)
                {
                    while (lines.Reader.TryRead(out _))
                    {
                    }

                    using var resumeTimeout = new CancellationTokenSource(responseTimeout ?? TimeSpan.FromSeconds(10));
                    await processRunner.SendCommandAsync(instance, "save resume").WaitAsync(resumeTimeout.Token);
                    while (true)
                    {
                        string line = NormalizeConsoleLine(await lines.Reader.ReadAsync(resumeTimeout.Token));
                        if (Resumed.IsMatch(line))
                        {
                            break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "BDS did not confirm that world saving resumed. Run save resume on the server immediately. The backup was not published.",
                    ex);
            }
            finally
            {
                logService.LogReceived -= Receive;
                lines.Writer.TryComplete();
            }
        }
    }

    private static string NormalizeConsoleLine(string line) => Prefix.Replace(line, "").Trim();
    private static bool LinkedComponent(string root,string relative)
    {
        string current=root;
        foreach(var part in relative.Replace('\\','/').Split('/').Prepend(""))
        {
            current=Path.Combine(current,part);
            if(new FileInfo(current).LinkTarget!=null || PathSafety.HasReparsePoint(current)) return true;
        }
        return false;
    }
    private static string? ExtractWorldRelativePath(string normalizedEntry, string worldRelative, string worldLeaf)
    {
        if (PathSafety.ContainsTraversal(normalizedEntry))
        {
            return null;
        }

        string relPrefix = worldRelative + "/";
        if (normalizedEntry.StartsWith(relPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return normalizedEntry[relPrefix.Length..];
        }

        if (!string.IsNullOrEmpty(worldLeaf) &&
            !string.Equals(worldRelative, worldLeaf, StringComparison.OrdinalIgnoreCase))
        {
            string leafPrefix = worldLeaf + "/";
            if (normalizedEntry.StartsWith(leafPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return normalizedEntry[leafPrefix.Length..];
            }
        }

        // BDS also emits paths relative to the configured world (including
        // level.dat and db files). Never reinterpret another "worlds/" prefix.
        if(normalizedEntry.StartsWith("worlds/",StringComparison.OrdinalIgnoreCase)) return null;
        return normalizedEntry;
    }
}
