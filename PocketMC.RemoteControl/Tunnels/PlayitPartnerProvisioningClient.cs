using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace PocketMC.RemoteControl.Tunnels;

public sealed class PlayitPartnerAgentVersion
{
    [JsonPropertyName("versionMajor")]
    public int VersionMajor { get; set; } = 0;

    [JsonPropertyName("versionMinor")]
    public int VersionMinor { get; set; } = 17;

    [JsonPropertyName("versionPatch")]
    public int VersionPatch { get; set; } = 1;

    public override string ToString() => $"{VersionMajor}.{VersionMinor}.{VersionPatch}";
}

public sealed class PlayitPartnerCreateAgentRequest
{
    [JsonPropertyName("setupCode")]
    public string SetupCode { get; set; } = string.Empty;

    [JsonPropertyName("agentName")]
    public string AgentName { get; set; } = "PocketMC-LinuxMac";

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.OSX) ? "macos" : "linux";

    [JsonPropertyName("agentVersion")]
    public PlayitPartnerAgentVersion AgentVersion { get; set; } = new();
}

public sealed class PlayitPartnerCreateAgentResponse
{
    [JsonPropertyName("accountId")]
    public long? AccountId { get; set; }

    [JsonPropertyName("agentId")]
    public string AgentId { get; set; } = string.Empty;

    [JsonPropertyName("agentSecretKey")]
    public string AgentSecretKey { get; set; } = string.Empty;

    [JsonPropertyName("agentOverLimit")]
    public bool AgentOverLimit { get; set; }

    [JsonPropertyName("connectedEmail")]
    public string? ConnectedEmail { get; set; }
}

public enum ProvisioningFailure
{
    None, InvalidInput, SetupCodeRejected, Unavailable, Authentication,
    RateLimited, OutcomeUnknown, Cancelled, AlreadyInProgress, Configuration
}

public sealed class PlayitPartnerCreateAgentResult
{
    public bool Success { get; set; }
    public PlayitPartnerCreateAgentResponse? Response { get; set; }
    public string? ErrorMessage { get; set; }
    public ProvisioningFailure Failure { get; set; }
    public string? RequestId { get; set; }
    public ProvisioningFailure? InitialFailure { get; set; }
}

public sealed class PlayitPartnerProvisioningClient
{
    private static int _inProgress;
    private static readonly TimeSpan HealthProbeTimeout = TimeSpan.FromSeconds(5);
    private static readonly HttpClient DefaultHttpClient = new(new HttpClientHandler { AllowAutoRedirect = false });
    private readonly HttpClient _httpClient;
    private readonly IReadOnlyList<string> _backendUrls;
    public PlayitPartnerProvisioningClient() : this(DefaultHttpClient) { }

    public PlayitPartnerProvisioningClient(HttpClient httpClient, IReadOnlyList<string>? backendUrls = null)
    {
        _httpClient = httpClient;
        _backendUrls = backendUrls ?? new[]
        {
            "https://pocket-mc-proxy-20d5.onrender.com",
            "https://pocket-mc-proxy-n2qx.onrender.com"
        };
    }

    public Uri GetSetupPageUri() => new("https://playit.gg/l/setup-third-party");
    public Uri GetStandaloneDownloadUri() => new("https://playit.gg/download");

    public static string MessageFor(ProvisioningFailure failure) => failure switch
    {
        ProvisioningFailure.InvalidInput => "Enter a Playit setup code first.",
        ProvisioningFailure.SetupCodeRejected => "Playit rejected the setup code. It may be expired, invalid, or already used. Check your Playit dashboard for an existing agent before generating a fresh code.",
        ProvisioningFailure.Configuration => "Playit could not accept PocketMC's partner configuration. Please contact support or use standalone Playit.",
        ProvisioningFailure.Authentication => "Playit provisioning is not authorized. Please contact PocketMC support or use standalone Playit.",
        ProvisioningFailure.RateLimited => "Playit is rate limiting requests. Wait before generating a fresh setup code.",
        ProvisioningFailure.Unavailable => "Playit provisioning is unavailable. Check your internet connection and try again with a fresh code.",
        ProvisioningFailure.Cancelled => "Playit setup was cancelled before submission.",
        ProvisioningFailure.AlreadyInProgress => "Another Playit setup is already in progress.",
        _ => "The request may have created an agent, but PocketMC could not confirm it. Check your Playit dashboard before trying again. Do not delete existing agents or tunnels. You can use the standalone Playit app."
    };

    private static PlayitPartnerCreateAgentResult Failed(ProvisioningFailure failure, string? requestId = null) => new()
    { Failure = failure, ErrorMessage = MessageFor(failure), RequestId = requestId };

    public async Task<PlayitPartnerCreateAgentResult> CreateAgentAsync(string setupCode, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(setupCode)) return Failed(ProvisioningFailure.InvalidInput);
        if (cancellationToken.IsCancellationRequested) return Failed(ProvisioningFailure.Cancelled);
        if (Interlocked.CompareExchange(ref _inProgress, 1, 0) != 0) return Failed(ProvisioningFailure.AlreadyInProgress);
        var requestId = Guid.NewGuid().ToString("N");
        ProvisioningFailure? initialFailure = null;
        PlayitPartnerCreateAgentResult Fail(ProvisioningFailure failure)
        {
            var result = Failed(failure, requestId);
            result.InitialFailure = initialFailure;
            return result;
        }
        try
        {
            foreach (var baseUrl in _backendUrls)
            {
                if (cancellationToken.IsCancellationRequested) return Fail(ProvisioningFailure.Cancelled);
                // A read-only probe carries no setup code. An unhealthy proxy must never
                // receive a potentially one-time provisioning request.
                if (!await IsHealthyAsync(baseUrl, cancellationToken))
                {
                    if (cancellationToken.IsCancellationRequested) return Fail(ProvisioningFailure.Cancelled);
                    initialFailure ??= ProvisioningFailure.Unavailable;
                    continue;
                }
                if (cancellationToken.IsCancellationRequested) return Fail(ProvisioningFailure.Cancelled);
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(baseUrl.TrimEnd('/') + "/"), "api/playit/partner/create-agent"));
                request.Headers.UserAgent.ParseAdd("PocketMC-Desktop-LinuxMac");
                request.Headers.Add("X-Request-ID", requestId);
                request.Content = JsonContent.Create(new PlayitPartnerCreateAgentRequest { SetupCode = setupCode.Trim() });
                try
                {
                    using var response = await _httpClient.SendAsync(request, cancellationToken);
                    if (response.IsSuccessStatusCode)
                    {
                        var payload = await response.Content.ReadFromJsonAsync<PlayitPartnerCreateAgentResponse>(cancellationToken: cancellationToken);
                        if (payload != null && !string.IsNullOrWhiteSpace(payload.AgentSecretKey) && !string.IsNullOrWhiteSpace(payload.AgentId))
                            return new() { Success = true, Response = payload, RequestId = requestId };
                        return Fail(ProvisioningFailure.OutcomeUnknown);
                    }
                    var body = await response.Content.ReadAsStringAsync(cancellationToken);
                    var failure = Classify(response.StatusCode, body, out bool notSubmitted, out var correlationId);
                    if (correlationId != null) requestId = correlationId;
                    // Only a recognized proxy envelope proving no upstream request was sent
                    // permits another proxy attempt. Never fail over to evade rate/auth limits.
                    if (notSubmitted)
                    {
                        initialFailure ??= failure;
                        continue;
                    }
                    return Fail(failure);
                }
                catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.NameResolutionError)
                {
                    // DNS lookup failed before connecting or transmitting any HTTP request.
                    // It is safe to try the other proxy. Other transport errors are ambiguous.
                    initialFailure ??= ProvisioningFailure.Unavailable;
                    continue;
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or NotSupportedException or System.IO.IOException)
                {
                    return Fail(ProvisioningFailure.OutcomeUnknown);
                }
            }
            return Fail(initialFailure ?? ProvisioningFailure.Unavailable);
        }
        finally { Volatile.Write(ref _inProgress, 0); }
    }

    private async Task<bool> IsHealthyAsync(string baseUrl, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(HealthProbeTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(baseUrl.TrimEnd('/') + "/"), "health"));
        try
        {
            // Headers suffice; do not wait for or expose an unhealthy response body.
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.IO.IOException)
        {
            return false;
        }
    }
    private static ProvisioningFailure Classify(HttpStatusCode status, string body, out bool notSubmitted, out string? correlationId)
    {
        notSubmitted = false;
        correlationId = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (Guid.TryParse(Read(root, "correlationId"), out var parsed)) correlationId = parsed.ToString("N");
                var code = Read(root, "error");
                var message = Read(root, "message");
                if (code is "setup_code_not_found" or "setup_code_rejected" or "invalid_setup_code" || message == "SetupCodeNotFound")
                    return ProvisioningFailure.SetupCodeRejected;
                if (code is "configuration_error" or "partner_configuration_error")
                {
                    notSubmitted = Read(root, "outcome") == "not_submitted" && (int)status >= 500;
                    return ProvisioningFailure.Configuration;
                }
                if (code == "rate_limited") return ProvisioningFailure.RateLimited;
                if (code == "authentication_error") return ProvisioningFailure.Authentication;
            }
        }
        catch (JsonException) { }
        if (status == HttpStatusCode.TooManyRequests) return ProvisioningFailure.RateLimited;
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return ProvisioningFailure.Authentication;
        return ProvisioningFailure.OutcomeUnknown;
    }

    private static string? Read(JsonElement element, string key) => element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
