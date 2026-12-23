using Microsoft.AspNetCore.Http;
using PocketMC.Infrastructure.Services;

namespace PocketMC.RemoteControl.Services;

// A session only owns its own uploads. No partial upload is placed in a live world.
// Limits apply across all sessions, not per request or account.
internal sealed class RemoteChunkUploads
{
    public const int MaxChunk = 16 * 1024 * 1024;
    private const long MaxFile = 500L * 1024 * 1024;
    private const long MaxStagedTotal = 1024L * 1024 * 1024;
    private readonly record struct Key(Guid Instance, Guid Upload, string Session);
    private sealed record Part(string File, string Relative, int Count, int Next, long Size, DateTimeOffset Updated);
    private readonly Dictionary<Key, Part> parts = new();
    private readonly SemaphoreSlim gate = new(1, 1);
    private string? scratch;

    public async Task<IResult> AcceptAsync(Guid instance, string root, string relative, string session, Guid uploadId,
        int index, int count, IFormFile chunk, Func<bool> authorized, CancellationToken token)
    {
        if (index < 0 || count <= 0 || count > 200 || index >= count || chunk.Length > MaxChunk || chunk.Length < 0)
            return Results.BadRequest(new { error = "Invalid chunk dimensions." });
        await gate.WaitAsync(token);
        var key = new Key(instance, uploadId, session);
        try
        {
            foreach (var old in parts.Where(p => p.Value.Updated < DateTimeOffset.UtcNow.AddMinutes(-30)).Select(p => p.Key).ToArray()) Discard(old);
            if (!authorized()) return Results.Unauthorized();
            var destination = PathSafety.ValidateContainedPath(root, relative);
            if (destination == null) return Results.BadRequest(new { error = "Invalid upload destination." });
            parts.TryGetValue(key, out var part);
            if (part == null)
            {
                if (index != 0) return Results.Conflict(new { error = "Upload is missing or expired. Retry from the beginning." });
                if (parts.Count >= 8) return Results.StatusCode(StatusCodes.Status429TooManyRequests);
                scratch ??= Directory.CreateTempSubdirectory("pocketmc-upload-").FullName;
                var localFile = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (new FileStream(localFile, options)) { }
                part = new(localFile, relative, count, 0, 0, DateTimeOffset.UtcNow);
                parts.Add(key, part);
            }
            if (part.Next != index || part.Count != count || part.Relative != relative)
                return Results.Conflict(new { error = "Chunk sequence or destination changed. Retry with a fresh upload." });
            if (part.Size + chunk.Length > MaxFile || parts.Values.Sum(p => p.Size) + chunk.Length > MaxStagedTotal)
            { Discard(key); return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }

            await using (var output = new FileStream(part.File, FileMode.Append, FileAccess.Write, FileShare.None))
                await chunk.CopyToAsync(output, token);
            parts[key] = part with { Next = index + 1, Size = part.Size + chunk.Length, Updated = DateTimeOffset.UtcNow };
            if (index + 1 != count) return Results.Ok(new { success = true, completed = false, nextChunkIndex = index + 1 });

            if (!authorized()) { Discard(key); return Results.Unauthorized(); }
            string parent = Path.GetDirectoryName(destination)!;
            Directory.CreateDirectory(parent);
            if (PathSafety.ValidateContainedPath(root, relative) != destination) { Discard(key); return Results.BadRequest(); }
            string temporary = Path.Combine(parent, $".pocketmc-upload-{Guid.NewGuid():N}");
            try
            {
                await using (var input = File.OpenRead(part.File))
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await input.CopyToAsync(output, token);
                token.ThrowIfCancellationRequested();
                if (!authorized()) return Results.Unauthorized();
                if (PathSafety.ValidateContainedPath(root, relative) != destination) return Results.BadRequest();
                File.Move(temporary, destination, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
                Discard(key);
            }
            return Results.Ok(new { success = true, completed = true, uploaded = 1 });
        }
        catch { Discard(key); throw; }
        finally { gate.Release(); }
    }

    private void Discard(Key key)
    {
        if (parts.Remove(key, out var part)) File.Delete(part.File);
    }

    public async Task ClearAsync()
    {
        await gate.WaitAsync();
        try
        {
            foreach (var key in parts.Keys.ToArray()) Discard(key);
            if (scratch != null) { Directory.Delete(scratch, false); scratch = null; }
        }
        finally { gate.Release(); }
    }
}
