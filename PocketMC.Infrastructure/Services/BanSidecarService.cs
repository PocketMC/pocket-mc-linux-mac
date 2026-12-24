using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMC.Core.Models;

namespace PocketMC.Infrastructure.Services;

public sealed class BanSidecarService
{
    public const string FileName = "bedrock-bans.json";
    private const string LegacyFileName = "pocketmc-bans.json";
    private static readonly SemaphoreSlim MutationLock=new(1,1);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly ILogger<BanSidecarService> _logger;

    public BanSidecarService(ILogger<BanSidecarService>? logger = null)
    {
        _logger = logger ?? NullLogger<BanSidecarService>.Instance;
    }

    public async Task<List<BannedPlayerEntry>> GetBannedPlayersAsync(string instancePath)
    {
        List<BedrockBanSidecarEntry> entries = await ReadEntriesAsync(instancePath);
        return entries.Select(entry => new BannedPlayerEntry
        {
            Name = entry.Name,
            Reason = entry.Reason,
            Created = entry.BannedAt.ToUniversalTime().ToString("O"),
            Expires = "forever",
            IsSidecar = true
        }).ToList();
    }

    public async Task AddBanAsync(string instancePath, string name, string reason)
    {
        await MutationLock.WaitAsync();
        try
        {
        List<BedrockBanSidecarEntry> entries = await ReadFileAsync(Path.Combine(instancePath,FileName));
        entries.RemoveAll(entry => string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase));
        entries.Add(new BedrockBanSidecarEntry
        {
            Name = name,
            Xuid = PlayerService.ReadIdentities(instancePath).GetValueOrDefault(name) ?? string.Empty,
            BannedAt = DateTime.UtcNow,
            Reason = reason,
            BannedBy = "console"
        });

        await WriteEntriesAsync(Path.Combine(instancePath,FileName), entries);
            await RemoveFromFileAsync(Path.Combine(instancePath,LegacyFileName),name);
        }
        finally { MutationLock.Release(); }
    }

    public async Task<string?> GetReconnectKickAsync(string instancePath,string serverLine)
    {
        var match=PlayerService.BdsIdentity.Match(serverLine);
        if(!match.Success || !match.Groups["verb"].Value.Equals("connected",StringComparison.OrdinalIgnoreCase)) return null;
        string name=match.Groups["name"].Value.Trim(), xuid=match.Groups["id"].Value;
        if(!CommandFormatter.TryFormatPlayerName(name,"Bedrock",out var formatted)) return null;
        PlayerService.RememberIdentity(instancePath,name,xuid);
        var entries=await ReadEntriesAsync(instancePath);
        var ban=entries.FirstOrDefault(e=> string.IsNullOrEmpty(e.Xuid) ? name.Equals(e.Name,StringComparison.OrdinalIgnoreCase) : e.Xuid==xuid);
        return ban==null ? null : CommandFormatter.AppendOptionalReason($"kick {formatted}",ban.Reason);
    }

    public async Task RemoveBanAsync(string instancePath, string name)
    {
        await MutationLock.WaitAsync();
        try
        {
            await RemoveFromFileAsync(Path.Combine(instancePath,FileName),name);
            await RemoveFromFileAsync(Path.Combine(instancePath,LegacyFileName),name);
        }
        finally { MutationLock.Release(); }
    }

    private async Task RemoveFromFileAsync(string path,string name)
    {
        var entries=await ReadFileAsync(path);
        if (entries.RemoveAll(entry=>entry.Name.Equals(name,StringComparison.OrdinalIgnoreCase))>0)
            await WriteEntriesAsync(path,entries);
    }

    private async Task<List<BedrockBanSidecarEntry>> ReadEntriesAsync(string instancePath)
    {
        var combined=await ReadFileAsync(Path.Combine(instancePath,FileName));
        combined.AddRange(await ReadFileAsync(Path.Combine(instancePath,LegacyFileName)));
        return combined.DistinctBy(entry=>string.IsNullOrEmpty(entry.Xuid)?entry.Name:entry.Xuid,StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task<List<BedrockBanSidecarEntry>> ReadFileAsync(string path)
    {
        if (new FileInfo(path).LinkTarget != null) throw new InvalidDataException("Unsupported linked ban sidecar.");
        if (!File.Exists(path))
        {
            return new List<BedrockBanSidecarEntry>();
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            List<BedrockBanSidecarEntry>? entries = await JsonSerializer.DeserializeAsync<List<BedrockBanSidecarEntry>>(stream, JsonOptions);
            return entries ?? new List<BedrockBanSidecarEntry>();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read Bedrock ban sidecar at {Path}.", path);
            throw;
        }
    }

    private async Task WriteEntriesAsync(string path, List<BedrockBanSidecarEntry> entries)
    {
        string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";

        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, entries, JsonOptions);
            }

            if (File.Exists(path))
            {
                File.Replace(tempPath, path, null);
            }
            else
            {
                File.Move(tempPath, path);
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private sealed class BedrockBanSidecarEntry
    {
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("xuid")]
        public string Xuid { get; set; } = string.Empty;

        public DateTime BannedAt { get; set; }
        public string Reason { get; set; } = string.Empty;
        public string BannedBy { get; set; } = "console";
        [JsonExtensionData] public Dictionary<string,JsonElement>? AdditionalFields { get; set; }
    }
}
