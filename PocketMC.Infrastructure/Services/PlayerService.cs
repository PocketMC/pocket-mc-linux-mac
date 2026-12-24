using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using PocketMC.Core.Models;
using PocketMC.Core.Services;

namespace PocketMC.Infrastructure.Services
{
    public class PlayerService : IPlayerService, IPlayerIdentityResolver, IDisposable
    {
        private readonly ISettingsService _settingsService;
        private readonly IConsoleLogService _logService;
        private readonly HttpClient _httpClient;
        private readonly ConcurrentDictionary<string, string> _uuidCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, HashSet<string>> _onlinePlayers = new();
        private readonly ConcurrentDictionary<string, FileSystemWatcher> _watchers = new();
        private readonly string _uuidCacheFilePath;
        private readonly object _cacheLock = new();
        private readonly System.Threading.SemaphoreSlim _playersFileLock = new(1, 1);
        private static readonly JsonSerializerOptions DiskJson = new() { WriteIndented = true };
        // BDS reports a real XUID in its own connect/disconnect records, not player chat.
        internal static readonly Regex BdsIdentity = new(@"^(?:(?:\[[^\]\r\n]+\]\s*)?(?:\[?INFO\]?[: ]+)?)Player (?<verb>connected|disconnected):\s*(?<name>[^,]+),\s*xuid:\s*(?<id>[0-9]{1,20})(?:,|\s|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

        // Regex patterns for player join/leave logs
        private static readonly Regex JavaJoinRegex = new(@"\[Server thread/INFO\]: (\w+) joined the game", RegexOptions.Compiled);
        private static readonly Regex JavaLeaveRegex = new(@"\[Server thread/INFO\]: (\w+) left the game", RegexOptions.Compiled);
        private static readonly Regex BedrockJoinRegex = new(@"Player connected: (\w+)", RegexOptions.Compiled);
        private static readonly Regex BedrockLeaveRegex = new(@"Player disconnected: (\w+)", RegexOptions.Compiled);
        private static readonly Regex PocketMineJoinRegex = new(@"\[Server thread/INFO\]: (\w+)\[/.*\] logged in", RegexOptions.Compiled);
        private static readonly Regex PocketMineLeaveRegex = new(@"\[Server thread/INFO\]: (\w+) left the game", RegexOptions.Compiled);
        private static readonly Regex AnsiRegex = new(@"\x1B\[[0-9;]*[a-zA-Z]", RegexOptions.Compiled);

        public PlayerService(
            ISettingsService settingsService,
            IConsoleLogService logService)
        {
            _settingsService = settingsService;
            _logService = logService;
            _httpClient = new HttpClient();
            _uuidCacheFilePath = Path.Combine(_settingsService.GetCacheDirectory(), "player_profile_uuids.json");

            LoadUuidCache();
            _logService.LogReceived += HandleLogLine;
            _logService.LogsCleared += ResetOnline;
        }

        private void LoadUuidCache()
        {
            lock (_cacheLock)
            {
                if (File.Exists(_uuidCacheFilePath))
                {
                    try
                    {
                        var json = File.ReadAllText(_uuidCacheFilePath);
                        var dictionary = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                        if (dictionary != null)
                        {
                            foreach (var kvp in dictionary)
                            {
                                _uuidCache[kvp.Key] = kvp.Value;
                            }
                        }
                    }
                    catch
                    {
                        // Cache load failed, start fresh
                    }
                }
            }
        }

        private void SaveUuidCache()
        {
            lock (_cacheLock)
            {
                try
                {
                    var json = JsonSerializer.Serialize(_uuidCache, new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(_uuidCacheFilePath, json);
                }
                catch
                {
                    // Fail silently
                }
            }
        }

        private async Task<string> ResolveUuidAsync(string username)
        {
            if (_uuidCache.TryGetValue(username, out var cached))
            {
                return cached;
            }

            try
            {
                var response = await _httpClient.GetFromJsonAsync<MojangProfile>($"https://api.mojang.com/users/profiles/minecraft/{username}");
                if (response != null && !string.IsNullOrEmpty(response.Id))
                {
                    var formatted = FormatUUID(response.Id);
                    _uuidCache[username] = formatted;
                    SaveUuidCache();
                    return formatted;
                }
            }
            catch
            {
                // Do not invent an offline identity for online-mode access lists.
            }

            throw new InvalidOperationException("Could not verify this player's Java profile. Retry when online or after they have joined the server.");
        }

        private string FormatUUID(string rawId)
        {
            if (rawId.Length != 32) return rawId;
            return $"{rawId.Substring(0, 8)}-{rawId.Substring(8, 4)}-{rawId.Substring(12, 4)}-{rawId.Substring(16, 4)}-{rawId.Substring(20)}";
        }

        internal static string GenerateOfflineUUID(string username)
        {
            using (var md5 = System.Security.Cryptography.MD5.Create())
            {
                byte[] hash = md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes("OfflinePlayer:" + username));
                // Set variant to IETF RFC 4122
                hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
                // Set version to 3 (name-based MD5)
                hash[6] = (byte)((hash[6] & 0x0F) | 0x30);
                return new Guid(hash, bigEndian: true).ToString();
            }
        }

        private class MojangProfile
        {
            public string Name { get; set; } = string.Empty;
            public string Id { get; set; } = string.Empty;
        }

        private static readonly string IdentityFile = "pocketmc-player-map.json";
        private static string? Str(JsonNode? obj, string key)
        {
            if (obj is not JsonObject o) return null;
            foreach (var pair in o)
                if (pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) return pair.Value?.ToString();
            return null;
        }
        private static async Task<JsonArray> ReadArrayAsync(string path)
        {
            if (!File.Exists(path)) return new JsonArray();
            return JsonNode.Parse(await File.ReadAllTextAsync(path)) as JsonArray ?? throw new InvalidDataException($"Invalid player list: {Path.GetFileName(path)}");
        }
        private static bool Eq(string? a,string? b) => string.Equals(a,b,StringComparison.OrdinalIgnoreCase);
        private static string ListFile(ServerInstance instance, bool ops) => Path.Combine(instance.Path,
            instance.EngineType switch { EngineType.PocketMine => ops ? "ops.txt" : "white-list.txt", EngineType.Bedrock => ops ? "permissions.json" : "allowlist.json", _ => ops ? "ops.json" : "whitelist.json" });
        private static readonly object IdentityGate = new();
        internal static Dictionary<string,string> ReadIdentities(string path)
        {
            lock(IdentityGate)
            {
                var file=Path.Combine(path,IdentityFile);
                var result=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                if(File.Exists(file)) foreach(var pair in JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(file)) ?? new()) result[pair.Key]=pair.Value;
                return result;
            }
        }
        internal static void RememberIdentity(string path,string name,string xuid)
        {
            lock(IdentityGate)
            {
                var ids=ReadIdentities(path);
                if(ids.GetValueOrDefault(name)==xuid) return;
                ids[name]=xuid;
                FileUtils.AtomicWriteAllText(Path.Combine(path,IdentityFile),JsonSerializer.Serialize(ids));
            }
        }
        private async Task<List<string>> GetList(ServerInstance instance, bool ops)
        {
            string path = ListFile(instance, ops);
            if (instance.EngineType == EngineType.PocketMine) return ReadTxtLines(path);
            var list = await ReadArrayAsync(path);
            if (instance.EngineType == EngineType.Bedrock && ops)
            {
                var names = ReadIdentities(instance.Path);
                return list.Where(n => Eq(Str(n, "permission"), "operator")).Select(n => Str(n,"xuid")).OfType<string>()
                    .Select(x => names.FirstOrDefault(xn => xn.Value == x).Key ?? x).ToList();
            }
            return list.Select(n => Str(n,"name")).OfType<string>().ToList();
        }
        public Task<List<string>> GetOpsAsync(ServerInstance instance) => GetList(instance,true);
        public Task<List<string>> GetWhitelistAsync(ServerInstance instance) => GetList(instance,false);
        public Task AddOpAsync(ServerInstance instance,string username) => ChangeList(instance,username,true,true);
        public Task RemoveOpAsync(ServerInstance instance,string username) => ChangeList(instance,username,true,false);
        public Task AddWhitelistAsync(ServerInstance instance,string username) => ChangeList(instance,username,false,true);
        public Task RemoveWhitelistAsync(ServerInstance instance,string username) => ChangeList(instance,username,false,false);
        private async Task ChangeList(ServerInstance instance,string username,bool ops,bool add)
        {
            if (!CommandFormatter.IsValidPlayerName(username, instance.EngineType.ToString())) throw new ArgumentException("Invalid player name.");
            username = username.Trim();
            await _playersFileLock.WaitAsync();
            try
            {
                var path = ListFile(instance, ops);
                if (instance.EngineType == EngineType.PocketMine)
                {
                    var names = File.Exists(path) ? (await File.ReadAllLinesAsync(path)).ToList() : new List<string>();
                    if (add && !names.Any(n=>Eq(n,username))) names.Add(username);
                    else if (!add) names.RemoveAll(n=>Eq(n,username)); else return;
                    await FileUtils.AtomicWriteAllTextAsync(path, string.Join(Environment.NewLine,names) + Environment.NewLine);
                    return;
                }
                var list = await ReadArrayAsync(path); // Never overwrite an unreadable or corrupt user file.
                bool bds = instance.EngineType == EngineType.Bedrock;
                if (bds && ops)
                {
                    var map = ReadIdentities(instance.Path);
                    string? xuid = map.GetValueOrDefault(username);
                    xuid ??= Str((await ReadArrayAsync(ListFile(instance,false))).FirstOrDefault(n => Eq(Str(n,"name"),username)), "xuid");
                    if (xuid == null && list.Any(n=>Str(n,"xuid")==username)) xuid = username;
                    if (string.IsNullOrEmpty(xuid)) throw new InvalidOperationException("The player's Xbox ID is not known. Have them join this server once before changing their permissions.");
                    var existing = list.OfType<JsonObject>().FirstOrDefault(n=>Str(n,"xuid")==xuid);
                    if (existing == null && add) list.Add(new JsonObject { ["xuid"]=xuid, ["permission"]="operator" });
                    else if (existing != null && add) existing["permission"]="operator";
                    else if (existing != null && Eq(Str(existing,"permission"),"operator")) existing["permission"]="member";
                    else return;
                }
                else
                {
                    var existing = list.FirstOrDefault(n=>Eq(Str(n,"name"),username));
                    if (existing != null && !add) list.Remove(existing);
                    else if (existing == null && add)
                    {
                        var entry=new JsonObject { ["name"]=username };
                        if (bds)
                        {
                            entry["ignoresPlayerLimit"]=false;
                            if ((ReadIdentities(instance.Path)).TryGetValue(username,out var xuid)) entry["xuid"]=xuid;
                        }
                        else
                        {
                            entry["uuid"]=await ResolveInstanceUuidAsync(instance, username);
                            if (ops) { entry["level"]=4; entry["bypassesPlayerLimit"]=false; }
                        }
                        list.Add(entry);
                    }
                    else return;
                }
                await FileUtils.AtomicWriteAllTextAsync(path, list.ToJsonString(DiskJson));
            } finally { _playersFileLock.Release(); }
        }
        public async Task<string> ResolveInstanceUuidAsync(ServerInstance instance,string name)
        {
            foreach (var file in new[] {"usercache.json","ops.json","whitelist.json","banned-players.json"})
            {
                var entry=(await ReadArrayAsync(Path.Combine(instance.Path,file))).FirstOrDefault(n => Eq(Str(n,"name"),name));
                if (Guid.TryParse(Str(entry,"uuid"),out var uuid)) return uuid.ToString();
            }
            string properties=Path.Combine(instance.Path,"server.properties");
            if (File.Exists(properties) && (await File.ReadAllLinesAsync(properties)).Any(l=>l.Trim().Equals("online-mode=false",StringComparison.OrdinalIgnoreCase)))
                return GenerateOfflineUUID(name);
            return await ResolveUuidAsync(name);
        }

        public Task<List<string>> GetOnlinePlayersAsync(ServerInstance instance)
        {
            var list = _onlinePlayers.GetOrAdd(instance.Slug, _ => new HashSet<string>());
            lock (list)
            {
                return Task.FromResult(list.ToList());
            }
        }

        private void HandleLogLine(string slug, string line)
        {
            var cleanLine = AnsiRegex.Replace(line, string.Empty);
            var joinSet = _onlinePlayers.GetOrAdd(slug, _ => new HashSet<string>());

            var bds = BdsIdentity.Match(cleanLine);
            if (bds.Success && CommandFormatter.IsValidPlayerName(bds.Groups["name"].Value, "Bedrock"))
            {
                string name=bds.Groups["name"].Value.Trim();
                lock(joinSet) { if(Eq(bds.Groups["verb"].Value,"connected")) joinSet.Add(name); else joinSet.Remove(name); }
                if (Path.GetFileName(slug)==slug && slug is not "." and not "..")
                {
                    string path=Path.Combine(_settingsService.GetInstancesDirectory(),slug);
                    try { RememberIdentity(path,name,bds.Groups["id"].Value); }
                    catch(IOException) { } catch(JsonException) { } catch(UnauthorizedAccessException) { }
                }
                return;
            }
            var parsed=PlayerListParser.TryParse(cleanLine);
            if (parsed is { IsComplete:true })
            { lock(joinSet) { joinSet.Clear(); foreach(var name in parsed.OnlinePlayerNames) joinSet.Add(name); } return; }

            // Check Java patterns
            var match = JavaJoinRegex.Match(cleanLine);
            if (match.Success)
            {
                lock (joinSet) { joinSet.Add(match.Groups[1].Value); }
                return;
            }
            match = JavaLeaveRegex.Match(cleanLine);
            if (match.Success)
            {
                lock (joinSet) { joinSet.Remove(match.Groups[1].Value); }
                return;
            }

            // Check Bedrock patterns
            match = BedrockJoinRegex.Match(cleanLine);
            if (match.Success)
            {
                lock (joinSet) { joinSet.Add(match.Groups[1].Value); }
                return;
            }
            match = BedrockLeaveRegex.Match(cleanLine);
            if (match.Success)
            {
                lock (joinSet) { joinSet.Remove(match.Groups[1].Value); }
                return;
            }

            // Check PocketMine patterns
            match = PocketMineJoinRegex.Match(cleanLine);
            if (match.Success)
            {
                lock (joinSet) { joinSet.Add(match.Groups[1].Value); }
                return;
            }
            match = PocketMineLeaveRegex.Match(cleanLine);
            if (match.Success)
            {
                lock (joinSet) { joinSet.Remove(match.Groups[1].Value); }
                return;
            }
        }

        private List<string> ReadTxtLines(string path)
        {
            if (!File.Exists(path)) return new List<string>();
            try
            {
                return File.ReadAllLines(path)
                    .Select(l => l.Trim())
                    .Where(l => !string.IsNullOrEmpty(l))
                    .ToList();
            }
            catch
            {
                return new List<string>();
            }
        }

        private void ResetOnline(string slug) => _onlinePlayers.TryRemove(slug, out _);

        public void Dispose()
        {
            _logService.LogReceived -= HandleLogLine;
            _logService.LogsCleared -= ResetOnline;
            _httpClient.Dispose();
            foreach (var w in _watchers.Values)
            {
                w.Dispose();
            }
        }

    }
}
