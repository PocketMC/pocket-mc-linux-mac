using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using PocketMC.Core.Services;

namespace PocketMC.RemoteControl.Services;

public enum DiscordLinkResult { Linked, Invalid, Declined, Busy, Unavailable, LocalSaveFailed }

/// <summary>Authority comes from an explicit local confirmation, never from opening a URI.</summary>
public sealed class DiscordAssociationService
{
    // These are the two PocketMC-published deployments in pocketmc.yml, not user-provided API hosts.
    private static readonly string[] Origins = ["https://pocketmc-welcome-bot-k1gq.onrender.com", "https://pocketmc-welcome-bot-1e5d.onrender.com"];
    private static readonly HttpClient Publisher = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(12) };
    private readonly ISettingsService settings;
    private readonly ISecretStore secrets;
    private readonly HttpClient publisher;
    private readonly SemaphoreSlim gate = new(1, 1);
    private string? lastDelivery;

    public DiscordAssociationService(ISettingsService settings, ISecretStore secrets, HttpClient? transport = null)
        => (this.settings, this.secrets, publisher) = (settings, secrets, transport ?? Publisher);

    private sealed class Credential
    {
        public string Recipient { get; init; } = "";
        public string Origin { get; init; } = "";
        public string Token { get; init; } = "";
    }

    private static string? Origin(string? value) => Origins.FirstOrDefault(origin =>
        string.Equals(value, origin, StringComparison.OrdinalIgnoreCase) || string.Equals(value, origin + "/", StringComparison.OrdinalIgnoreCase));
    private static bool Id(string? value, out ulong id)
    {
        id = 0;
        return value is { Length: >= 17 and <= 20 } && value[0] != '0' && value.All(char.IsAsciiDigit) &&
            ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out id);
    }
    private static bool Token(string? value) => value is { Length: >= 1 and <= 1024 } && value.All(c => c >= '!' && c <= '~');
    private static string Key(Guid handle) => "discord-link-" + handle.ToString("N");
    public bool IsLinked => settings.Settings.DiscordCredentialId is Guid id && id != Guid.Empty &&
        Id(settings.Settings.DiscordUserId, out _) && Origin(settings.Settings.DiscordApiUrl) != null;

    private static Credential? Parse(string? input)
    {
        if (input is not { Length: > 0 and <= 8192 } || input.Any(char.IsWhiteSpace) ||
            !Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.Scheme != "pocketmc" || uri.Host != "associate-discord" ||
            uri.UserInfo.Length != 0 || !uri.IsDefaultPort || uri.Fragment.Length != 0 || uri.AbsolutePath is not ("" or "/")) return null;
        Dictionary<string,string> parts = new(StringComparer.Ordinal);
        foreach (var pair in uri.Query.TrimStart('?').Split('&'))
        {
            var halves = pair.Split('=', 2);
            if (halves.Length != 2 || halves[0] is not ("userId" or "apiKey" or "apiUrl") ||
                !parts.TryAdd(halves[0], Uri.UnescapeDataString(halves[1]))) return null;
        }
        if (!parts.TryGetValue("userId", out var user) || !Id(user, out _) ||
            !parts.TryGetValue("apiUrl", out var url) || Origin(url) is not string origin ||
            !parts.TryGetValue("apiKey", out var token) || !Token(token)) return null;
        return new() { Recipient = user, Origin = origin, Token = token };
    }

    public static bool IsAssociationLink(string? raw) => Parse(raw) != null;

    public async Task<DiscordLinkResult> LinkAsync(string? raw, Func<string,string,Task<bool>> confirm, CancellationToken ct = default)
    {
        var credential = Parse(raw);
        if (credential == null) return DiscordLinkResult.Invalid;
        if (!await gate.WaitAsync(0, ct)) return DiscordLinkResult.Busy;
        var handle = Guid.NewGuid();
        bool staged = false, accepted = false, saved = false;
        try
        {
            // Never expose the token to presentation code or log the original URI.
            if (!await confirm(credential.Recipient, new Uri(credential.Origin).Host)) return DiscordLinkResult.Declined;
            ct.ThrowIfCancellationRequested();
            staged = true;
            await secrets.SetAsync(Key(handle), JsonSerializer.Serialize(credential));
            using var request = Build(credential, "/assign-role", new { user_id = ulong.Parse(credential.Recipient, CultureInfo.InvariantCulture) });
            using var response = await publisher.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) return DiscordLinkResult.Unavailable;
            accepted = true;
            var s = settings.Settings;
            var old = (s.DiscordUserId, s.DiscordApiUrl, s.DiscordApiKey, s.DiscordCredentialId, s.EnableDiscordNotifications);
            try
            {
                (s.DiscordUserId, s.DiscordApiUrl, s.DiscordApiKey, s.DiscordCredentialId, s.EnableDiscordNotifications)
                    = (credential.Recipient, credential.Origin, null, handle, false);
                settings.Save();
            }
            catch
            {
                (s.DiscordUserId, s.DiscordApiUrl, s.DiscordApiKey, s.DiscordCredentialId, s.EnableDiscordNotifications) = old;
                throw;
            }
            saved = true;
            lastDelivery = null;
            if (old.DiscordCredentialId.HasValue) await ForgetAsync(old.DiscordCredentialId.Value);
            return DiscordLinkResult.Linked;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return accepted ? DiscordLinkResult.LocalSaveFailed : DiscordLinkResult.Unavailable; }
        finally
        {
            if (staged && !saved) await ForgetAsync(handle);
            gate.Release();
        }
    }

    private async Task ForgetAsync(Guid id) { try { await secrets.DeleteAsync(Key(id)); } catch { /* no live reference */ } }

    public async Task UnlinkAsync()
    {
        await gate.WaitAsync();
        try
        {
            var s = settings.Settings;
            var previous = (s.DiscordUserId,s.DiscordApiUrl,s.DiscordApiKey,s.DiscordCredentialId,s.EnableDiscordNotifications);
            try
            {
                (s.DiscordUserId,s.DiscordApiUrl,s.DiscordApiKey,s.DiscordCredentialId,s.EnableDiscordNotifications) = (null,null,null,null,false);
                settings.Save();
            }
            catch
            {
                (s.DiscordUserId,s.DiscordApiUrl,s.DiscordApiKey,s.DiscordCredentialId,s.EnableDiscordNotifications) = previous;
                throw;
            }
            lastDelivery = null;
            if (previous.DiscordCredentialId.HasValue) await ForgetAsync(previous.DiscordCredentialId.Value);
        }
        finally { gate.Release(); }
    }

    private static HttpRequestMessage Build(Credential c, string path, object payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, c.Origin + path) { Content = JsonContent.Create(payload) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", c.Token);
        return request;
    }

    public async Task<bool> SendDashboardAsync(string publicUrl, CancellationToken ct = default)
    {
        if (publicUrl.Length > 2048 || !Uri.TryCreate(publicUrl, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo.Length != 0 || uri.IsLoopback || uri.Fragment.Length != 0 || uri.Query.Length != 0) return false;
        await gate.WaitAsync(ct);
        try
        {
            var s = settings.Settings;
            if (!s.EnableDiscordNotifications || !IsLinked || s.DiscordCredentialId is not Guid handle) return false;
            var delivery = handle.ToString("N") + "|" + uri.AbsoluteUri;
            if (lastDelivery == delivery) return false;
            var stored = await secrets.GetAsync(Key(handle));
            if (string.IsNullOrEmpty(stored)) return false;
            var c = JsonSerializer.Deserialize<Credential>(stored);
            // Imported settings cannot substitute another recipient or publisher for a device-local grant.
            if (c == null || c.Recipient != s.DiscordUserId || Origin(s.DiscordApiUrl) != c.Origin ||
                Origin(c.Origin) == null || !Token(c.Token) || !s.EnableDiscordNotifications) return false;
            using var request = Build(c, "/send-dm", new { user_id = c.Recipient, message = $"Hey! Your PocketMC Remote Control Dashboard is now online at: {uri.AbsoluteUri}" });
            using var reply = await publisher.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!reply.IsSuccessStatusCode) return false;
            lastDelivery = delivery;
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return false; }
        finally { gate.Release(); }
    }
}
