using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using PocketMC.Infrastructure.Services.Providers.OAuth;
using Xunit;

namespace PocketMC.Tests;

public class CloudBackupRedirectTests
{
    [Theory]
    [InlineData("/callback")]
    [InlineData("/callback/")]
    public async Task ExistingCloudProvidersAcceptTheirRegisteredCallbackAndIgnoreFavicon(string callback)
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        var host = $"http://127.0.0.1:{port}";
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new HttpClient { BaseAddress = new Uri(host) };
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new LoopbackOAuthReceiver().ReceiveCodeAsync(host + "/callback", cancel.Token, "fixture-state",
            () => listening.SetResult());
        await listening.Task.WaitAsync(cancel.Token);
        using var stray = await client.GetAsync("/favicon.ico", cancel.Token);
        Assert.Equal(HttpStatusCode.NotFound, stray.StatusCode);
        using var success = await client.GetAsync(callback + "?state=fixture-state&code=fixture-code", cancel.Token);
        Assert.Equal(HttpStatusCode.OK, success.StatusCode);
        Assert.Equal(("fixture-code", (string?)null), await result);
    }
}
