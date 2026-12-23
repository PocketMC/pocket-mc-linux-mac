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
    public static string[] HostArguments(IEnumerable<string>? args) =>
        (args ?? []).Where(value => !value.StartsWith("pocketmc:", StringComparison.OrdinalIgnoreCase)).ToArray();

    // Only the primary GUI consumes private association data. Redact its managed argument list
    // afterwards; a second launch deliberately never transfers this query across processes.
    public static string? ConsumeAssociation(string[]? args)
    {
        string? first = null;
        if (args == null) return null;
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("pocketmc:", StringComparison.OrdinalIgnoreCase)) continue;
            if (first == null && PocketMC.RemoteControl.Services.DiscordAssociationService.IsAssociationLink(args[i]))
                first = args[i];
            args[i] = ForwardableArguments([args[i]]).FirstOrDefault() ?? string.Empty;
        }
        return first;
    }

    public static string[] ForwardableArguments(IEnumerable<string>? args) =>
        SelectRoute(args) is string route ? ["pocketmc://" + route] : [];
}
