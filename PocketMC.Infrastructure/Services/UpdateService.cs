using System.Text.Json;
using System.Text.RegularExpressions;
using PocketMC.Core.Services;

namespace PocketMC.Infrastructure.Services;

/// <summary>Discovers actual desktop releases. Installation stays with the native package manager.</summary>
public class UpdateService(string currentVersion, HttpClient httpClient) : IUpdateService
{
    public const string ReleasesPage = "https://github.com/PocketMC/pocket-mc-linux-mac/releases";
    private const string Feed = "https://api.github.com/repos/PocketMC/pocket-mc-linux-mac/releases";
    public Task<UpdateCheckResult> CheckForUpdatesAsync() => CheckForUpdatesAsync(false);

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(bool includePreview, CancellationToken token = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, includePreview ? Feed : Feed + "/latest");
        request.Headers.UserAgent.ParseAdd("PocketMC-UpdateChecker/1.0");
        using var response = await httpClient.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode(); // A failed check is not an up-to-date result.
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        var root = json.RootElement;
        IEnumerable<JsonElement> releases = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToArray() : [root];
        var installed = ReleaseVersion.Parse(currentVersion) ?? throw new FormatException("Installed version is not recognized.");
        var best = installed;
        string? latest = null;
        foreach (var release in releases)
        {
            if (release.ValueKind != JsonValueKind.Object || IsTrue(release, "draft") || (!includePreview && IsTrue(release, "prerelease"))) continue;
            string? tag = release.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var next = ReleaseVersion.Parse(tag);
            if (next == null || (!includePreview && next.Pre.Length != 0) || next.CompareTo(best) <= 0) continue;
            latest = tag;
            best = next;
        }
        return new UpdateCheckResult {
            CurrentVersion = currentVersion, IsUpdateAvailable = latest != null, LatestVersionTag = latest ?? "",
            ReleaseUrl = latest != null ? ReleasesPage + "/tag/" + Uri.EscapeDataString(latest) : ReleasesPage
        };
    }

    public static bool IsNewerRelease(string candidate,string installed) =>
        ReleaseVersion.Parse(candidate) is { } c && ReleaseVersion.Parse(installed) is { } baseline && c.CompareTo(baseline)>0;

    private static bool IsTrue(JsonElement obj, string name) => obj.TryGetProperty(name, out var val) && val.ValueKind == JsonValueKind.True;

    private sealed record ReleaseVersion(Version Numbers, string[] Pre) : IComparable<ReleaseVersion>
    {
        public static ReleaseVersion? Parse(string? tag)
        {
            if (tag == null || tag.Length > 150) return null;
            var match = Regex.Match(tag, @"^v?(\d+(?:\.\d+){1,3})(?:-([A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*))?(?:\+[A-Za-z0-9.-]+)?$", RegexOptions.CultureInvariant);
            if (!match.Success || !Version.TryParse(match.Groups[1].Value, out var v)) return null;
            return new(new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision)), match.Groups[2].Success ? match.Groups[2].Value.Split('.') : []);
        }
        public int CompareTo(ReleaseVersion? other)
        {
            if (other == null) return 1;
            int cmp = Numbers.CompareTo(other.Numbers);
            if (cmp != 0) return cmp;
            if (Pre.Length == 0 || other.Pre.Length == 0) return (Pre.Length == 0).CompareTo(other.Pre.Length == 0);
            for (int i=0; i<Math.Min(Pre.Length,other.Pre.Length); i++)
            {
                string a=Pre[i], b=other.Pre[i];
                bool an=a.All(char.IsAsciiDigit), bn=b.All(char.IsAsciiDigit);
                if (an != bn) return an ? -1 : 1;
                if (an && a.Length != b.Length) return a.Length.CompareTo(b.Length);
                if ((cmp=string.CompareOrdinal(a,b)) != 0) return cmp;
            }
            return Pre.Length.CompareTo(other.Pre.Length);
        }
    }
}
