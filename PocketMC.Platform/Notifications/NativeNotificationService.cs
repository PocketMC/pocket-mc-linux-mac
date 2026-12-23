using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using PocketMC.Core.Services;

namespace PocketMC.Platform.Notifications;

public sealed class NativeNotificationService : INotificationService
{
    private readonly ILogger<NativeNotificationService>? _logger;
    private readonly string? _iconPath;

    public NativeNotificationService(ILogger<NativeNotificationService>? logger = null, string? iconPath = null)
    {
        _logger = logger;
        _iconPath = iconPath;
    }

    public static ProcessStartInfo BuildCommand(bool mac,string title,string message,string? icon=null)
    {
        // Dynamic server data is never interpolated into AppleScript or a command line.
        var psi=new ProcessStartInfo(mac?"/usr/bin/osascript":"notify-send"){UseShellExecute=false,CreateNoWindow=true};
        if(mac)
        {
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("on run argv\n display notification (item 2 of argv) with title (item 1 of argv) subtitle \"PocketMC\"\nend run");
        }
        else
        {
            psi.ArgumentList.Add("-a");psi.ArgumentList.Add("PocketMC");
            if(!string.IsNullOrWhiteSpace(icon)){psi.ArgumentList.Add("-i");psi.ArgumentList.Add(icon);}
        }
        psi.ArgumentList.Add("--");psi.ArgumentList.Add(title);psi.ArgumentList.Add(message);
        return psi;
    }

    public void ShowInformation(string title, string message)
    {
        SendNotification(title, message);
    }

    public void ShowServerOnline(string serverName, string version, string loaderType)
    {
        SendNotification("Server Online", $"{serverName} ({loaderType} {version}) is now online.");
    }

    public void ShowSummaryComplete(string instanceId, string serverName)
    {
        SendNotification("AI Summary Complete", $"Session summary saved for '{serverName}'.");
        // notify-send / osascript do not report clicks here. A delivered toast is not a click.
    }

    public void ShowAgentConnected()
    {
        SendNotification("Agent Connected", "Your Playit Agent is ready.");
    }

    public void ShowTunnelCreated(int serverPort, string address)
    {
        SendNotification("Tunnel Created", $"Playit assigned {address} to port {serverPort}. Keep the game agent running for players to connect.");
    }

    public void ShowRemoteControlStarted()
    {
        SendNotification("Remote Control", "Your remote control web panel is running.");
    }

    private void SendNotification(string title,string message)=>_ = SendAsync(title,message);
    private async Task SendAsync(string title,string message)
    {
        try
        {
            if(!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())return;
            using var process=Process.Start(BuildCommand(OperatingSystem.IsMacOS(),title,message,_iconPath));
            if(process==null)return;
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try{await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);}
            catch(OperationCanceledException){if(!process.HasExited)process.Kill();}
        }
        catch(Exception ex){_logger?.LogDebug(ex,"Native notification unavailable.");}
    }
}
