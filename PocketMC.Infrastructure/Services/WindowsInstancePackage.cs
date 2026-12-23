using System.IO.Compression;
using System.Text.Json;
using PocketMC.Core.Models;

namespace PocketMC.Infrastructure.Services;

/// <summary>Reader for the Windows manifest.json + pocket-mc.json + server/ archive layout.</summary>
internal static class WindowsInstancePackage
{
    public static void Write(ServerInstance instance, string destination, bool includeWorlds, bool includeSensitive)
    {
        var root = Path.GetFullPath(instance.Path);
        var target = Path.GetFullPath(destination);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        if (Path.GetRelativePath(root, target).Split(Path.DirectorySeparatorChar)[0] != "..")
            throw new InvalidOperationException("Save the export outside the instance directory.");
        var properties = Path.Combine(root, "server.properties");
        var text = File.Exists(properties) ? File.ReadAllText(properties) : $"server-port={instance.ServerPort ?? 25565}";
        string world = "world";
        foreach (var line in text.Split('\n'))
            if (line.TrimStart().StartsWith("level-name=")) world = line[(line.IndexOf('=') + 1)..].Trim();
        var tmp = $"{target}.{Guid.NewGuid():N}.tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        try
        {
            using (var archive = ZipFile.Open(tmp, ZipArchiveMode.Create))
            {
                void WriteText(string path, string value)
                {
                    using var w = new StreamWriter(archive.CreateEntry(path).Open()); w.Write(value);
                }
                var bedrock = instance.EngineType is EngineType.Bedrock or EngineType.PocketMine;
                var type = instance.EngineType switch { EngineType.VanillaJava => "Vanilla", EngineType.Bedrock => "BDS", EngineType.PocketMine => "PocketMine-MP", _ => instance.EngineType.ToString() };
                WriteText("manifest.json", JsonSerializer.Serialize(new
                {
                    exportVersion = "1.0", origin = new { pocketMcVersion = typeof(InstanceService).Assembly.GetName().Version?.ToString(), timestamp = DateTimeOffset.UtcNow },
                    serverMeta = new { name = instance.Name, description = instance.Description, icon = File.Exists(Path.Combine(root, "server-icon.png")) ? "meta/icon.png" : null },
                    software = new { platform = bedrock ? "Bedrock" : "Java", type, minecraftVersion = instance.EngineVersion, loaderVersion = instance.LoaderVersion },
                    runtime = new { type = bedrock || instance.EngineType == EngineType.Pumpkin ? "Native" : "Java" }, addons = Array.Empty<object>()
                }));
                WriteText("pocket-mc.json", JsonSerializer.Serialize(new { instance.Name, ServerType = type, MinecraftVersion = instance.EngineVersion,
                    instance.LoaderVersion, instance.MinRamMb, instance.MaxRamMb, instance.ServerPort, instance.GeyserBedrockPort, instance.SimpleVoiceChatPort }));
                if (!includeSensitive)
                    text = System.Text.RegularExpressions.Regex.Replace(text, @"(?im)^(?![#!])([^=\r\n]*(?:password|token|secret|api[-_.]?key)[^=\r\n]*)=[^\r\n]*", "$1=");
                WriteText("server/server.properties", text);

                var portableFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "eula.txt","whitelist.json","ops.json","banned-players.json","banned-ips.json",
                    "bukkit.yml","spigot.yml","paper.yml","paper-global.yml","paper-world-defaults.yml","commands.yml","permissions.yml","addon_manifest.json","allowlist.json",
                    "permissions.json","valid_known_packs.json","pocketmine.yml","pumpkin.toml" };
                var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var path in Directory.EnumerateFiles(root, "*", options))
                {
                    string rel = Path.GetRelativePath(root, path).Replace('\\','/');
                    var segments = rel.Split('/');
                    var top = segments[0];
                    if (Path.GetFileName(path).Equals("session.lock", StringComparison.OrdinalIgnoreCase)) continue;
                    if (rel == "server-icon.png") { archive.CreateEntryFromFile(path, "meta/icon.png"); continue; }
                    bool worldFile = segments.Length > 1 && (top == "worlds" || top == world || top == world + "_nether" || top == world + "_the_end");
                    bool addon = segments.Length > 1 && top is "mods" or "plugins";
                    bool pack = segments.Length > 1 && top is "resource_packs" or "behavior_packs";
                    bool safeAddon = addon && (rel.EndsWith(".jar",StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".jar.disabled",StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".phar",StringComparison.OrdinalIgnoreCase));
                    if (!((worldFile && includeWorlds) || safeAddon || (includeSensitive && (addon || top == "config")) || pack ||
                        (segments.Length == 1 && portableFiles.Contains(top)))) continue;
                    archive.CreateEntryFromFile(path, "server/" + rel);
                }
            }
            File.Move(tmp, target, true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    public static ServerInstance Read(ZipArchive archive, string name, string slug, string targetDir)
    {
        var manifestEntry = archive.GetEntry("manifest.json")!;
        var metadataEntry = archive.GetEntry("pocket-mc.json") ?? throw new InvalidDataException("The PocketMC export is missing pocket-mc.json.");
        if (archive.GetEntry("server/server.properties") == null) throw new InvalidDataException("The PocketMC export is missing server/server.properties.");
        using var manifest = ReadDocument(manifestEntry);
        var root = manifest.RootElement;
        if (root.GetProperty("exportVersion").GetString() != "1.0")
            throw new InvalidDataException("Unsupported PocketMC export version.");
        var software = root.GetProperty("software");
        var type = software.GetProperty("type").GetString()?.Trim();
        var engine = type?.ToLowerInvariant() switch
        {
            "vanilla" or "vanillajava" or "vanilla (official)" => EngineType.VanillaJava,
            "bds" or "bedrock" or "bedrock (bds)" or "bedrock dedicated server" => EngineType.Bedrock,
            "pocketmine" or "pocketmine-mp" or "pocketmine-mp (php)" => EngineType.PocketMine,
            "paper" or "paper (high performance)" => EngineType.Paper, "fabric" => EngineType.Fabric, "forge" => EngineType.Forge,
            "neoforge" => EngineType.NeoForge, "pumpkin" => EngineType.Pumpkin,
            _ => throw new InvalidDataException($"Unsupported engine '{type}' in the Windows export.")
        };
        var version = software.GetProperty("minecraftVersion").GetString();
        if (string.IsNullOrWhiteSpace(version)) throw new InvalidDataException("Missing engine version in the Windows export.");

        var result = new ServerInstance { Id = Guid.NewGuid(), Name = name, Slug = slug, Path = targetDir,
            EngineType = engine, EngineVersion = version, CreatedAt = DateTime.UtcNow };
        if (software.TryGetProperty("loaderVersion", out var loader)) result.LoaderVersion = loader.GetString();
        if (root.TryGetProperty("serverMeta", out var meta) && meta.TryGetProperty("description", out var description))
            result.Description = description.GetString() ?? "";

        // Windows paths, credentials, launch commands and tunnel IDs are deliberately not imported.
        using var metadata = ReadDocument(metadataEntry);
        foreach (var pair in metadata.RootElement.EnumerateObject())
        {
            if (pair.Value.ValueKind != JsonValueKind.Number || !pair.Value.TryGetInt32(out int value) || value <= 0) continue;
            switch (pair.Name.ToLowerInvariant())
            {
                case "minrammb": result.MinRamMb = value; break;
                case "maxrammb": result.MaxRamMb = value; break;
                case "serverport" when value <= 65535: result.ServerPort = value; break;
                case "geyserbedrockport" when value <= 65535: result.GeyserBedrockPort = value; break;
                case "simplevoicechatport" when value <= 65535: result.SimpleVoiceChatPort = value; break;
            }
        }
        return result;
    }

    private static JsonDocument ReadDocument(ZipArchiveEntry entry)
    {
        if (entry.Length > 8 * 1024 * 1024) throw new InvalidDataException("The PocketMC package metadata is too large.");
        using var stream = entry.Open();
        return JsonDocument.Parse(stream);
    }
}
