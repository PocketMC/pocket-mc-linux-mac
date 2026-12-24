using System.Text.RegularExpressions;
using PocketMC.Core.Models;
using PocketMC.Core.Services;

namespace PocketMC.Infrastructure.Services;

/// <summary>Holds a Java world stable for the duration of a backup copy.</summary>
internal static class JavaBackupSnapshot
{
    // Accept server feedback, not a player's chat line containing similar text.
    private static readonly Regex Prefix = new(@"^(?:\[[^\]\r\n]{1,140}\]\s*)+:\s*", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static bool Matches(string response, params string[] expected) =>
        response.Split('\n').Select(line => Prefix.Replace(line.Trim(), "").TrimEnd('.', '!', '\r', ' '))
            .Any(line => expected.Contains(line, StringComparer.OrdinalIgnoreCase));

    private static bool IsOff(string s) => Matches(s, "Automatic saving is now disabled", "Turned off world auto-saving", "Saving is already turned off", "Saving is already disabled");
    private static bool WasOff(string s) => Matches(s, "Saving is already turned off", "Saving is already disabled");
    private static bool IsSaved(string s) => Matches(s, "Saved the game", "Saved the world", "Saved all chunks", "Saved the world to disk", "Save complete", "World saved");
    private static bool IsOn(string s) => Matches(s, "Automatic saving is now enabled", "Turned on world auto-saving", "Saving is already turned on", "Saving is already enabled");

    public static async Task RunAsync(ServerInstance instance, IProcessRunner runner, IConsoleLogService logs,
        RconClient? rcon, Func<Task> copy, TimeSpan timeout)
    {
        async Task<string> ViaConsole(string command, Func<string, bool> matches)
        {
            var ack = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Received(string slug, string line)
            {
                if (slug == instance.Slug && matches(line)) ack.TrySetResult(line);
            }
            logs.LogReceived += Received;
            try
            {
                await runner.SendCommandAsync(instance, command).WaitAsync(timeout);
                return await ack.Task.WaitAsync(timeout);
            }
            finally { logs.LogReceived -= Received; }
        }

        async Task<string> Send(string command, Func<string, bool> matches)
        {
            if (rcon == null) return await ViaConsole(command, matches);
            string reply = await rcon.ExecuteCommandAsync(command);
            if (!matches(reply)) throw new IOException($"The server did not confirm '{command}'.");
            return reply;
        }

        bool resume = true;
        try
        {
            string disabled = await Send("save-off", IsOff);
            resume = !WasOff(disabled); // Do not change the operator's pre-existing save setting.
            await Send("save-all flush", IsSaved);
            await copy();
        }
        finally
        {
            if (resume)
            {
                try { await Send("save-on", IsOn); }
                catch (Exception e)
                {
                    if (rcon != null)
                    {
                        try { await ViaConsole("save-on", IsOn); }
                        catch (Exception fallback) { throw new IOException("World saving could not be confirmed. Run save-on on the server immediately.", new AggregateException(e, fallback)); }
                    }
                    else throw new IOException("World saving could not be confirmed. Run save-on on the server immediately.", e);
                }
            }
        }
    }
}
