using System.IO.Compression;
using System.Text.Json;
using PocketMC.Core.Models;

namespace PocketMC.Infrastructure.Services;

// Windows backup format: .pocketmc-worlds.json lists instance-relative world roots.
internal static class LocalWorldArchive
{
    internal sealed record Root(string Path, string Relative);
    private const string Layout = ".pocketmc-worlds.json";
    private const int MaxEntries = 500_000, MaxDepth = 64, MaxLayoutBytes = 1024 * 1024;
    private const long MaxBytes = 64L * 1024 * 1024 * 1024;
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
        { "plugins", "mods", "libraries", "config", "backups", "runtime", "logs", "versions", "cache", "crash-reports", "resourcepacks", "datapacks" };

    internal static IReadOnlyList<Root> Inventory(ServerInstance instance, string world)
    {
        List<Root> roots = new();
        string main = Path.GetRelativePath(instance.Path, world).Replace(Path.DirectorySeparatorChar, '/');
        void Add(string path)
        {
            string relative = Path.GetRelativePath(instance.Path, path).Replace(Path.DirectorySeparatorChar, '/');
            if (roots.Any(r => r.Relative == relative)) return;
            if (roots.Any(r => string.Equals(r.Relative, relative, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Two world names differ only in case; cannot create a portable backup.");
            CheckRoot(instance, relative, main);
            RequireNoLinks(instance.Path, relative);
            roots.Add(new(path, relative));
        }
        Add(world);
        if (instance.EngineType is EngineType.PocketMine or EngineType.Bedrock) return roots;
        foreach (string suffix in new[] { "_nether", "_the_end" })
            if (Directory.Exists(world + suffix)) Add(world + suffix);
        foreach (var path in Directory.EnumerateDirectories(instance.Path).OrderBy(p => p, StringComparer.Ordinal))
        {
            string name = Path.GetFileName(path);
            if (name.StartsWith('.') || Protected.Contains(name) || PathSafety.HasReparsePoint(path)) continue;
            if (HasLevel(path)) Add(path);
        }
        return roots;
    }

    private static bool HasLevel(string path) => File.Exists(Path.Combine(path, "level.dat")) || File.Exists(Path.Combine(path, "level.dat_old"));

    private static void RequireNoLinks(string root, string relative)
    {
        string cursor = root;
        foreach (string part in relative.Split('/').Prepend(""))
        {
            cursor = Path.Combine(cursor, part);
            if (PathSafety.HasReparsePoint(cursor) || new DirectoryInfo(cursor).LinkTarget != null)
                throw new InvalidDataException("Linked world paths cannot be backed up or replaced.");
        }
    }

    private static void CheckRoot(ServerInstance instance, string relative, string main)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Contains('\\') ||
            PathSafety.ValidateContainedPath(instance.Path, relative) == null)
            throw new InvalidDataException("Invalid world root.");
        var parts = relative.Split('/');
        if (parts.Any(p => p.Length == 0 || p.StartsWith('.') || p.Any(char.IsControl)) || Protected.Contains(parts[0]))
            throw new InvalidDataException("World layout includes a protected or invalid directory.");
        if (instance.EngineType is EngineType.PocketMine or EngineType.Bedrock)
        {
            if (relative != main) throw new InvalidDataException("Backup layout does not match the configured world.");
        }
        else if (parts.Length != 1) throw new InvalidDataException("Java world roots must be instance directories.");
    }

    internal static void Write(IReadOnlyList<Root> roots, string destination, IProgress<double>? progress)
    {
        var layout = JsonSerializer.SerializeToUtf8Bytes(roots.Select(r => r.Relative).ToArray());
        if (layout.Length > MaxLayoutBytes) throw new InvalidDataException("World layout is too large.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Layout };
        var files = new List<(FileInfo File, string Name, long Length)>();
        long total = layout.Length;
        foreach (var root in roots)
        {
            var directories = new Stack<string>();
            directories.Push(root.Path);
            int count = 0;
            while (directories.TryPop(out var directory))
            {
                if (PathSafety.HasReparsePoint(directory)) throw new InvalidDataException("Linked world directory.");
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    var attributes = File.GetAttributes(path);
                    if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Linked world entry.");
                    string name = root.Relative + "/" + Path.GetRelativePath(root.Path, path).Replace(Path.DirectorySeparatorChar, '/');
                    if (name.Contains('\\') || name.Split('/').Length > MaxDepth) throw new InvalidDataException("Non-portable world path.");
                    if (attributes.HasFlag(FileAttributes.Directory)) { directories.Push(path); continue; }
                    if (string.Equals(Path.GetFileName(path), "session.lock", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!names.Add(name)) throw new InvalidDataException("Duplicate world file name.");
                    var info = new FileInfo(path);
                    long length = info.Length;
                    total = checked(total + length);
                    if (total > MaxBytes || names.Count > MaxEntries) throw new InvalidDataException("World exceeds portable backup size limits.");
                    files.Add((info, name, length));
                    count++;
                }
            }
            if (count == 0) throw new InvalidDataException("World contains no files.");
        }
        using var archive = ZipFile.Open(destination, ZipArchiveMode.Create);
        using (var output = archive.CreateEntry(Layout).Open()) output.Write(layout);
        long copied = layout.Length;
        foreach (var (file, name, length) in files)
        {
            using var input = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
            using var output = archive.CreateEntry(name, CompressionLevel.Fastest).Open();
            input.CopyTo(output);
            if (input.Position != length || input.Length != length) throw new IOException("World changed while backing up.");
            copied += length;
            progress?.Report(copied * 100d / total);
        }
    }

    internal static void CheckZip(ZipArchive archive)
    {
        if (archive.Entries.Count > MaxEntries) throw new InvalidDataException("Backup has too many files.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long bytes = 0;
        foreach (var entry in archive.Entries)
        {
            string name = entry.FullName.TrimEnd('/');
            if (name.Contains('\\') || name.Contains(':') || name.Any(char.IsControl) || PathSafety.ContainsTraversal(name) ||
                name.Split('/').Any(p => p.Length == 0 || p == ".") || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 ||
                name.Split('/').Length > MaxDepth || !names.Add(name))
                throw new InvalidDataException("Backup has ambiguous or excessively nested names.");
            if (name == Layout && entry.Length > MaxLayoutBytes) throw new InvalidDataException("World layout is too large.");
            bytes = checked(bytes + entry.Length);
            if (bytes > MaxBytes) throw new InvalidDataException("Backup exceeds the supported size.");
        }
    }

    internal static IReadOnlyList<InstanceFileTransaction.Replacement> Replacements(ServerInstance instance, string world, string stage)
    {
        string main = Path.GetRelativePath(instance.Path, world).Replace(Path.DirectorySeparatorChar, '/');
        var result = new List<InstanceFileTransaction.Replacement>();
        var layout = Path.Combine(stage, Layout);
        if (!File.Exists(layout))
        {
            // Legacy flat world; permit a single wrapping directory, never guess between worlds.
            string source = stage;
            if (instance.EngineType != EngineType.PocketMine && !HasLevel(stage))
            {
                var candidates = Directory.GetDirectories(stage).Where(HasLevel).ToArray();
                if (candidates.Length != 1) throw new InvalidDataException("Backup has no unambiguous world root.");
                source = candidates[0];
            }
            Add(source, main);
        }
        else
        {
            var roots = JsonSerializer.Deserialize<string[]>(File.ReadAllText(layout));
            if (roots == null || roots.Length == 0 || roots.Any(string.IsNullOrWhiteSpace) ||
                roots.Distinct(StringComparer.OrdinalIgnoreCase).Count() != roots.Length)
                throw new InvalidDataException("Invalid world layout.");
            foreach (var root in roots)
            {
                CheckRoot(instance, root, main);
                Add(PathSafety.ValidateContainedPath(stage, root) ?? throw new InvalidDataException("Invalid staged world."), root);
            }
        }
        return result;

        void Add(string source, string relative)
        {
            CheckRoot(instance, relative, main);
            RequireNoLinks(instance.Path, relative);
            var target = PathSafety.ValidateContainedPath(instance.Path, relative)!;
            if (!Directory.Exists(source) || File.Exists(target)) throw new InvalidDataException("Invalid world directory.");
            bool IsWorld(string dir) => HasLevel(dir) ||
                (instance.EngineType == EngineType.PocketMine && Directory.EnumerateDirectories(dir).Any(HasLevel)) ||
                (instance.EngineType is not (EngineType.Bedrock or EngineType.PocketMine) &&
                    ((relative == main + "_nether" && Directory.Exists(Path.Combine(dir, "DIM-1"))) ||
                    (relative == main + "_the_end" && Directory.Exists(Path.Combine(dir, "DIM1")))));
            if (!IsWorld(source)) throw new InvalidDataException("Backup world is missing level data.");
            if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any() && !IsWorld(target))
                throw new InvalidDataException("Refusing to overwrite an existing non-world directory.");
            result.Add(new(source, relative));
        }
    }
}
