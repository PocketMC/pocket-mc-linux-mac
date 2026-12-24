using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using PocketMC.Core.Services;

namespace PocketMC.RemoteControl.Hosting;

public class RemoteConsoleWebSocketHandler(IConsoleLogService logService)
{
    private static readonly Regex AnsiStripRegex = new(@"\x1B(?:[@-Z\\-_]|\[[0-?]*[ -/]*[@-~])", RegexOptions.Compiled);

    public async Task HandleWebSocketAsync(HttpContext context, WebSocket socket, string instanceId, Func<bool>? authorized = null)
    {
        var lines = Channel.CreateBounded<string>(new BoundedChannelOptions(256)
        { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        bool Allowed() => authorized == null || authorized();
        async Task Send(string line)
        {
            if (!Allowed()) { stopping.Cancel(); return; }
            var text = Encoding.UTF8.GetBytes(AnsiStripRegex.Replace(line, string.Empty) + "\n");
            await socket.SendAsync(text.AsMemory(), WebSocketMessageType.Text, true, stopping.Token);
        }
        void Publish(string slug, string line) { if (slug == instanceId) lines.Writer.TryWrite(line); }
        async Task WatchClient()
        {
            var buffer = new byte[1024];
            while (!stopping.IsCancellationRequested && socket.State == WebSocketState.Open)
                if ((await socket.ReceiveAsync(buffer.AsMemory(), stopping.Token)).MessageType == WebSocketMessageType.Close) break;
        }
        async Task Stream()
        {
            foreach (var line in logService.GetLogs(instanceId))
            {
                stopping.Token.ThrowIfCancellationRequested();
                await Send(line);
            }
            await foreach (var line in lines.Reader.ReadAllAsync(stopping.Token)) await Send(line);
        }

        logService.LogReceived += Publish;
        try
        {
            var sender = Stream();
            var receiver = WatchClient();
            await Task.WhenAny(sender, receiver);
            stopping.Cancel();
            await Task.WhenAll(sender, receiver);
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            stopping.Cancel();
            logService.LogReceived -= Publish;
            lines.Writer.TryComplete();
        }
    }
}
