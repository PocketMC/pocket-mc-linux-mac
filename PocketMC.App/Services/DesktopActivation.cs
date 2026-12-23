namespace PocketMC.App.Services;

/// <summary>Desktop links may navigate, never authorize account changes or server commands.</summary>
public static class DesktopActivation
{
    public static string? SelectRoute(IEnumerable<string>? args)
    {
        foreach(var value in args ?? [])
        {
            if (value.Length > 8192 || !Uri.TryCreate(value,UriKind.Absolute,out var uri) ||
                !uri.Scheme.Equals("pocketmc",StringComparison.OrdinalIgnoreCase) ||
                uri.UserInfo.Length != 0 || !uri.IsDefaultPort || (uri.AbsolutePath.Length != 0 && uri.AbsolutePath != "/")) continue;
            var route = uri.Host.ToLowerInvariant() switch {
                "open" or "dashboard" => "dashboard", "tunnel"=>"tunnel", "settings"=>"settings",
                "remote" or "associate-discord" => "remote", "news"=>"news", "runtimes"=>"runtimes", "about"=>"about", _=>null
            };
            if (route != null) return route;
        }
        return null;
    }
    public static string[] ForwardableArguments(IEnumerable<string>? args) =>
        SelectRoute(args) is string route ? ["pocketmc://" + route] : [];
}
