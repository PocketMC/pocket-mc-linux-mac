using System.Net;
using System.Net.Http;
using System.Text;
using PocketMC.RemoteControl.Tunnels;
using PocketMC.App.ViewModels;
using PocketMC.Infrastructure.Services;

namespace PocketMC.Tests;

// The client has a process-wide single-submit guard; don't overlap unrelated tests.
[CollectionDefinition("Playit provisioning", DisableParallelization = true)]
public class PlayitProvisioningCollection { }

[Collection("Playit provisioning")]
public class PlayitPartnerProvisioningTests
{
    private const string Code = "SYNTHETIC-SECRET";
    private static readonly string[] Proxies = ["https://first.example", "https://second.example"];

    [Fact]
    public async Task SuccessSendsOnlyOnePostAndReturnsCredentials()
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(Reply(HttpStatusCode.OK, "{\"agentId\":\"agent\",\"agentSecretKey\":\"synthetic-secret\"}")));
        var result = await Make(handler).CreateAgentAsync(Code);
        Assert.True(result.Success);
        Assert.Equal("agent", result.Response!.AgentId);
        Assert.Equal(1, handler.Calls);
        Assert.NotNull(result.RequestId);
    }

    [Theory]
    [InlineData(400, "{\"error\":\"upstream_error\",\"message\":\"SetupCodeNotFound\"}", ProvisioningFailure.SetupCodeRejected)]
    [InlineData(401, "ignored synthetic-secret", ProvisioningFailure.Authentication)]
    [InlineData(403, "ignored synthetic-secret", ProvisioningFailure.Authentication)]
    [InlineData(429, "ignored synthetic-secret", ProvisioningFailure.RateLimited)]
    [InlineData(500, "ignored synthetic-secret", ProvisioningFailure.OutcomeUnknown)]
    [InlineData(503, "ignored synthetic-secret", ProvisioningFailure.OutcomeUnknown)]
    [InlineData(200, "malformed synthetic-secret", ProvisioningFailure.OutcomeUnknown)]
    [InlineData(200, "{\"agentId\":\"agent\"}", ProvisioningFailure.OutcomeUnknown)]
    public async Task NeverReplayDefinitiveOrAmbiguousResponse(int status, string body, ProvisioningFailure expected)
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(Reply((HttpStatusCode)status, body)));
        var result = await Make(handler).CreateAgentAsync(Code);
        Assert.False(result.Success);
        Assert.Equal(expected, result.Failure);
        Assert.Equal(1, handler.Calls);
        Assert.DoesNotContain(Code, result.ErrorMessage!);
        Assert.DoesNotContain("synthetic-secret", result.ErrorMessage!);
    }

    [Fact]
    public async Task DnsFailureBeforeSubmissionAllowsOtherProxy()
    {
        var handler = new FakeHandler((r, _) => r.RequestUri!.Host == "first.example"
            ? Task.FromException<HttpResponseMessage>(new HttpRequestException(HttpRequestError.NameResolutionError, Code))
            : Task.FromResult(Reply(HttpStatusCode.OK, "{\"agentId\":\"agent\",\"agentSecretKey\":\"synthetic-secret\"}")));
        Assert.True((await Make(handler).CreateAgentAsync(Code)).Success);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task ExplicitNotSubmittedAllowsFallbackButPreservesInitialFailure()
    {
        var handler = new FakeHandler((r, _) => Task.FromResult(r.RequestUri!.Host == "first.example"
            ? Reply(HttpStatusCode.ServiceUnavailable, "{\"error\":\"configuration_error\",\"outcome\":\"not_submitted\"}")
            : Reply(HttpStatusCode.ServiceUnavailable, "unclassified")));
        var result = await Make(handler).CreateAgentAsync(Code);
        Assert.Equal(ProvisioningFailure.OutcomeUnknown, result.Failure);
        Assert.Equal(ProvisioningFailure.Configuration, result.InitialFailure);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task ExplicitRateLimitCannotBeBypassed()
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(Reply(HttpStatusCode.TooManyRequests, "{\"error\":\"rate_limited\",\"outcome\":\"not_submitted\"}")));
        Assert.Equal(ProvisioningFailure.RateLimited, (await Make(handler).CreateAgentAsync(Code)).Failure);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task TimeoutOrLostResponseIsAmbiguousAndDoesNotReplay()
    {
        var handler = new FakeHandler((_, _) => Task.FromException<HttpResponseMessage>(new TaskCanceledException(Code)));
        var result = await Make(handler).CreateAgentAsync(Code);
        Assert.Equal(ProvisioningFailure.OutcomeUnknown, result.Failure);
        Assert.Equal(1, handler.Calls);
        Assert.DoesNotContain(Code, result.ErrorMessage!);
    }

    [Fact]
    public async Task MissingInputAndPreCancelledRequestSendNothing()
    {
        var handler = new FakeHandler((_, _) => throw new InvalidOperationException("unexpected POST"));
        var client = Make(handler);
        Assert.Equal(ProvisioningFailure.InvalidInput, (await client.CreateAgentAsync(" ")).Failure);
        Assert.Equal(ProvisioningFailure.Cancelled, (await client.CreateAgentAsync(Code, new CancellationToken(true))).Failure);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task ConcurrentSubmissionAcrossClientsIsRejectedAndCancellationDoesNotReplay()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHandler(async (_, cancellation) => {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, cancellation);
            throw new InvalidOperationException();
        });
        using var cts = new CancellationTokenSource();
        var first = Make(handler).CreateAgentAsync(Code, cts.Token);
        await entered.Task;
        var duplicate = await Make(handler).CreateAgentAsync(Code);
        Assert.Equal(ProvisioningFailure.AlreadyInProgress, duplicate.Failure);
        cts.Cancel();
        Assert.Equal(ProvisioningFailure.OutcomeUnknown, (await first).Failure);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task WizardPersistsAgentButNeverPersistsConsumedSetupCode()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var settings = new SettingsService(root);
            var handler = new FakeHandler((_, _) => Task.FromResult(Reply(HttpStatusCode.OK, "{\"agentId\":\"agent\",\"agentSecretKey\":\"synthetic-secret\"}")));
            var wizard = new PlayitSetupWizardViewModel(Make(handler), settings) { SetupCode = Code, CurrentStep = 2 };
            await wizard.ConnectCommand.ExecuteAsync(null);
            Assert.Equal(3, wizard.CurrentStep);
            Assert.Empty(wizard.SetupCode);
            var restored = new SettingsService(root).Settings.PlayitPartnerConnection!;
            Assert.Equal("synthetic-secret", restored.SecretKey);
            Assert.Equal("agent", restored.AgentId);
            Assert.True(restored.IsConfirmed);
            Assert.Null(restored.ClaimCode);
            Assert.DoesNotContain(Code, File.ReadAllText(Path.Combine(root, "settings.json")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task WizardRejectedCodePreservesExistingCredentials()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var settings = new SettingsService(root);
            settings.Settings.PlayitPartnerConnection = new() { SecretKey = "old", AgentId = "old-agent", IsConfirmed = true };
            settings.Save();
            var handler = new FakeHandler((_, _) => Task.FromResult(Reply(HttpStatusCode.BadRequest, "{\"error\":\"setup_code_not_found\",\"outcome\":\"rejected\"}")));
            var wizard = new PlayitSetupWizardViewModel(Make(handler), settings) { SetupCode = Code, CurrentStep = 2 };
            await wizard.ConnectCommand.ExecuteAsync(null);
            Assert.Equal(0, wizard.CurrentStep);
            Assert.Empty(wizard.SetupCode);
            Assert.DoesNotContain(Code, wizard.ErrorMessage);
            Assert.Equal("old-agent", new SettingsService(root).Settings.PlayitPartnerConnection!.AgentId);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task WizardPersistenceFailureRestoresPreviouslyLinkedConnectionInMemory()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var settings = new SettingsService(root);
            var previous = new PocketMC.Core.Models.PlayitPartnerConnection { SecretKey = "old", AgentId = "old-agent", IsConfirmed = true };
            settings.Settings.PlayitPartnerConnection = previous;
            settings.Save();
            var path = Path.Combine(root, "settings.json");
            File.Delete(path);
            Directory.CreateDirectory(path);
            var handler = new FakeHandler((_, _) => Task.FromResult(Reply(HttpStatusCode.OK, "{\"agentId\":\"agent\",\"agentSecretKey\":\"synthetic-secret\"}")));
            var wizard = new PlayitSetupWizardViewModel(Make(handler), settings) { SetupCode = Code, CurrentStep = 2 };
            await wizard.ConnectCommand.ExecuteAsync(null);
            Assert.Equal(0, wizard.CurrentStep);
            Assert.Same(previous, settings.Settings.PlayitPartnerConnection);
            Assert.Empty(wizard.SetupCode);
            Assert.DoesNotContain("synthetic-secret", wizard.ErrorMessage);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnhealthyOrTimedOutPrimaryProbesBackupBeforeOnlyPost(bool timeout)
    {
        var handler = new FakeHandler((r, _) =>
        {
            Assert.Equal("second.example", r.RequestUri!.Host);
            return Task.FromResult(Reply(HttpStatusCode.OK, "{\"agentId\":\"agent\",\"agentSecretKey\":\"synthetic-secret\"}"));
        }, (r, _) => r.RequestUri!.Host == "second.example"
            ? Task.FromResult(Reply(HttpStatusCode.OK, "{}"))
            : timeout
                ? Task.FromException<HttpResponseMessage>(new TaskCanceledException())
                : Task.FromResult(Reply(HttpStatusCode.ServiceUnavailable, "unavailable")));
        Assert.True((await Make(handler).CreateAgentAsync(Code)).Success);
        Assert.Equal(2, handler.HealthCalls);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(new[] { "GET first.example", "GET second.example", "POST second.example" }, handler.Sequence);
    }

    [Fact]
    public async Task AllUnhealthyProxiesSendNoPost()
    {
        var handler = new FakeHandler((_, _) => throw new InvalidOperationException("unexpected POST"),
            (_, _) => Task.FromResult(Reply(HttpStatusCode.ServiceUnavailable, "unavailable")));
        var result = await Make(handler).CreateAgentAsync(Code);
        Assert.Equal(ProvisioningFailure.Unavailable, result.Failure);
        Assert.Equal(2, handler.HealthCalls);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task CancellationDuringHealthProbeSendsNoPost()
    {
        using var cts = new CancellationTokenSource();
        var handler = new FakeHandler((_, _) => throw new InvalidOperationException("unexpected POST"), (_, _) =>
        {
            cts.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(cts.Token);
        });
        Assert.Equal(ProvisioningFailure.Cancelled, (await Make(handler).CreateAgentAsync(Code, cts.Token)).Failure);
        Assert.Equal(1, handler.HealthCalls);
        Assert.Equal(0, handler.Calls);
    }
    private static PlayitPartnerProvisioningClient Make(FakeHandler h) => new(new HttpClient(h), Proxies);
    private static HttpResponseMessage Reply(HttpStatusCode code, string body) => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? health = null) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public int HealthCalls { get; private set; }
        public List<string> Sequence { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sequence.Add($"{request.Method.Method} {request.RequestUri!.Host}");
            if (request.Method == HttpMethod.Get)
            {
                HealthCalls++;
                Assert.Equal("/health", request.RequestUri.AbsolutePath);
                Assert.Null(request.Content);
                Assert.False(request.Headers.Contains("X-Request-ID"));
                return health?.Invoke(request, cancellationToken) ?? Task.FromResult(Reply(HttpStatusCode.OK, "{}"));
            }
            Calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.True(request.Headers.Contains("X-Request-ID"));
            return callback(request, cancellationToken);
        }
    }
}
