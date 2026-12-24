using PocketMC.Core.Models;

namespace PocketMC.Infrastructure.Services;

public static class CloudBackupPages
{
    public static bool IsArchive(string? name) => name?.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) == true;

    // Do not report (and especially do not prune) a partial directory as a complete backup list.
    public static async Task<IReadOnlyList<CloudRemoteBackupItem>> LoadAsync(
        Func<string?, CancellationToken, Task<(List<CloudRemoteBackupItem> Items, string? Next)>> fetch, CancellationToken ct)
    {
        var result = new List<CloudRemoteBackupItem>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var files = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (int page = 0; page < 1024; page++)
        {
            ct.ThrowIfCancellationRequested();
            var (items, next) = await fetch(cursor, ct);
            foreach (var item in items)
                if (!string.IsNullOrEmpty(item.ProviderFileId) && IsArchive(item.FileName) && files.Add(item.ProviderFileId)) result.Add(item);
            if (string.IsNullOrEmpty(next)) return result;
            if (!cursors.Add(next)) throw new IOException("Cloud storage returned a repeated page. No retention changes were made.");
            cursor = next;
        }
        throw new IOException("Cloud storage exceeded the backup listing limit. No retention changes were made.");
    }

    public static Uri GraphPageUri(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Host != "graph.microsoft.com" ||
            !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo) || !uri.AbsolutePath.StartsWith("/v1.0/", StringComparison.Ordinal) ||
            !uri.AbsolutePath.EndsWith("/children", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Unexpected OneDrive listing URL. No further pages were requested.");
        return uri;
    }
}
