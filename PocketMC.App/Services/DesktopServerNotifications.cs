using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PocketMC.Core.Services;

namespace PocketMC.App.Services;

/// <summary>Spawning Java is not server readiness: wait for the game engine banner, once per process.</summary>
public sealed class DesktopServerNotifications(ISettingsService settings,IInstanceService instances,
    IProcessRunner processes,IConsoleLogService console,INotificationService notices,ILogger<DesktopServerNotifications> logger):IHostedService
{
    private readonly ConcurrentDictionary<string,int> _seen=new(StringComparer.Ordinal);
    private static readonly Regex Ready=new(@"^(?:\[[^\]\r\n]{1,140}\]\s*:?\s*)*(?:Done \([0-9.,]+s?\)! For help, type|Server started\.?$)",
        RegexOptions.Compiled|RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(50));
    private volatile bool _stopped;
    public static bool IsEngineReadyBanner(string line)=>line.Length is >0 and <800 && Ready.IsMatch(line);
    public Task StartAsync(CancellationToken token)
    {
        _stopped=false;console.LogReceived+=OnLine;processes.StateChanged+=OnState;return Task.CompletedTask;
    }
    public Task StopAsync(CancellationToken token)
    {
        _stopped=true;console.LogReceived-=OnLine;processes.StateChanged-=OnState;_seen.Clear();return Task.CompletedTask;
    }
    private void OnState(string slug,string state)
    {
        if(state is "Stopped" or "Crashed")_seen.TryRemove(slug,out _);
    }
    private void OnLine(string slug,string line){if(!_stopped && IsEngineReadyBanner(line))_ = NotifyOnceAsync(slug);}
    public async Task NotifyOnceAsync(string slug)
    {
        try
        {
            if(_stopped||!processes.TryGetRunningInfo(slug,out int pid,out _)||pid<=0||!_seen.TryAdd(slug,pid))return;
            if(!settings.Settings.EnableServerOnlineNotifications)return;
            var instance=(await instances.ListInstancesAsync().ConfigureAwait(false)).FirstOrDefault(s=>s.Slug==slug);
            if(instance!=null && !_stopped && settings.Settings.EnableServerOnlineNotifications && processes.TryGetRunningInfo(slug,out var current,out _) && current==pid)
                notices.ShowServerOnline(instance.Name,instance.EngineVersion,instance.EngineType.ToString());
        }
        catch(Exception ex){logger.LogDebug(ex,"Could not deliver server readiness notification.");}
    }
}
