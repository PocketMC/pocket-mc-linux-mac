using System.Net;
using System.Net.Http;
using System.Text;
using PocketMC.RemoteControl.Tunnels;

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

    private static PlayitPartnerProvisioningClient Make(FakeHandler h) => new(new HttpClient(h), Proxies);
    private static HttpResponseMessage Reply(HttpStatusCode code, string body) => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.True(request.Headers.Contains("X-Request-ID"));
            return callback(request, cancellationToken);
        }
    }
}
