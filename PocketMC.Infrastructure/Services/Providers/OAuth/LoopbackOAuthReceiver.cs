using System;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PocketMC.Infrastructure.Services.Providers.OAuth;

public sealed class LoopbackOAuthReceiver
{
    public async Task<(string? code, string? error)> ReceiveCodeAsync(
        string redirectUri, CancellationToken ct, string expectedState, Action? onListening = null)
    {
        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out var redirect) || redirect.Scheme != Uri.UriSchemeHttp ||
            !IPAddress.TryParse(redirect.Host, out var address) || !IPAddress.IsLoopback(address) ||
            redirect.Port <= 0 || redirect.UserInfo.Length != 0 || redirect.Query.Length != 0 ||
            string.IsNullOrWhiteSpace(expectedState))
            throw new ArgumentException("An HTTP loopback callback and expected state are required.");
        ct.ThrowIfCancellationRequested();
        using var listener = new HttpListener();
        // HttpListener requires a trailing slash on its prefix. Register only
        // the loopback origin, then match the exact registered OAuth path.
        listener.Prefixes.Add(redirect.GetLeftPart(UriPartial.Authority) + "/");
        listener.Start();
        using var subscription = ct.Register(listener.Stop);
        try
        {
            onListening?.Invoke();
            while (true)
            {
                var context = await listener.GetContextAsync().ConfigureAwait(false);
                var request = context.Request;
                using var response = context.Response;
                if (request.HttpMethod != "GET" || request.Url == null ||
                    !string.Equals(request.Url.AbsolutePath.TrimEnd('/'), redirect.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal))
                {
                    response.StatusCode = (int)HttpStatusCode.NotFound;
                    response.ContentLength64 = 0;
                    continue;
                }

                var query = request.QueryString;
                var stateValues = query.GetValues("state");
                var codes = query.GetValues("code");
                var errors = query.GetValues("error");
                string? code = null;
                string? error;
                if (stateValues?.Length != 1 || stateValues[0] != expectedState) error = "invalid_state";
                else if (errors is {Length: > 0}) error = "authorization_denied";
                else if (codes?.Length != 1 || string.IsNullOrWhiteSpace(codes[0])) error = "missing_code";
                else { code = codes[0]; error = null; }
                var message = error == null ? "Account connected. Return to PocketMC." : "Authorization failed. Return to PocketMC and try again.";
                var html = Encoding.UTF8.GetBytes("<!doctype html><meta charset=utf-8><title>PocketMC</title><p>" + message + "</p>");
                response.StatusCode = error == null ? (int)HttpStatusCode.OK : (int)HttpStatusCode.BadRequest;
                response.ContentType = "text/html; charset=utf-8";
                response.Headers["Cache-Control"] = "no-store";
                response.ContentLength64 = html.Length;
                await response.OutputStream.WriteAsync(html, ct).ConfigureAwait(false);
                return (code, error);
            }
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is HttpListenerException or ObjectDisposedException or OperationCanceledException)
        {
            return (null, "cancelled");
        }
    }
}
