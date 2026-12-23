namespace PocketMC.Infrastructure.Services;

/// <summary>Resource packs are downloaded by players' clients, not loaded as world data packs.</summary>
public static class ServerResourcePackProperties
{
    public static string ReadUrl(string? value) => (value ?? "").Trim().Replace(@"\:", ":").Replace(@"\=", "=");

    public static bool TryApply(IDictionary<string, string> props, string? url, string? sha1, bool required, out string error)
    {
        error = "";
        string address = ReadUrl(url), digest = (sha1 ?? "").Trim();
        if (address.Length != 0 && (address.Any(char.IsControl) || !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) || uri.UserInfo.Length != 0))
        {
            error = "Use a full HTTP or HTTPS link that players can download without signing in."; return false;
        }
        if (address.Length != 0 && digest.Length != 0 && (digest.Length != 40 || !digest.All(Uri.IsHexDigit)))
        {
            error = "The optional resource pack SHA-1 must contain exactly 40 hexadecimal characters."; return false;
        }
        props["resource-pack"] = address;
        props["resource-pack-sha1"] = address.Length == 0 ? "" : digest.ToLowerInvariant();
        props["require-resource-pack"] = address.Length != 0 && required ? "true" : "false";
        return true;
    }
}
