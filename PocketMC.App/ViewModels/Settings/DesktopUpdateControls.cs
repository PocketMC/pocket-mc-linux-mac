using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Services;
using PocketMC.Infrastructure.Updates;
namespace PocketMC.App.ViewModels.Settings;

/// <summary>Discover → verify and stage → explicit local confirmation. Never updates on a timer.</summary>
public partial class DesktopUpdateControls(UpdateService checker,DesktopUpdatePackage packages,ISettingsService settings,
    IProcessRunner servers,IDialogService dialogs) : ObservableObject
{
    private StagedDesktopUpdate? _staged;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(CanPrepare),nameof(CanApply),nameof(CanRollback))] private bool _busy;
    [ObservableProperty] private string _message="";
    [ObservableProperty] private double _percent;
    public string TrustNote => packages.HasPublisherKey ? "Updates must pass this build’s publisher verification." :
        "This build has no publisher update key. Use Open Releases for manual updates.";
    public bool CanPrepare => !Busy && packages.HasPublisherKey && DesktopUpdatePackage.CurrentRid!=null;
    public bool CanApply => !Busy && _staged!=null && OperatingSystem.IsLinux();
    public bool CanRollback => !Busy && OperatingSystem.IsLinux();

    [RelayCommand] private async Task PrepareAsync(CancellationToken token)
    {
        if(!CanPrepare)return; Busy=true; Percent=0;
        try
        {
            Message="Checking the release channel…";
            var latest=await checker.CheckForUpdatesAsync(!string.Equals(settings.Settings.UpdateChannel,"Stable",StringComparison.OrdinalIgnoreCase),token);
            if(!latest.IsUpdateAvailable){Message="No newer release is available.";return;}
            Message=$"Verifying and preparing {latest.LatestVersionTag}…";
            if(_staged?.Tag==latest.LatestVersionTag) { await packages.VerifyStagedAsync(_staged,token); }
            else
            {
                var old=_staged;
                _staged=await packages.StageAsync(latest.LatestVersionTag,DesktopUpdatePackage.CurrentRid!,new Progress<double>(p=>Percent=p),token);
                if(old!=null) TryDiscard(old);
            }
            Percent=100;
            Message=OperatingSystem.IsLinux() ? $"{_staged.Tag} verified. Installation requires your confirmation and stopped servers." :
                $"{_staged.Tag} verified. Native in-app installation is not available on this platform; use Open Releases.";
        }
        catch(OperationCanceledException){Message="Download canceled; your installation is unchanged.";}
        catch(Exception e){Message=$"Update not prepared: {e.Message}";}
        finally{Busy=false;}
    }

    [RelayCommand] private Task ApplyAsync()=>ChangeAsync(false);
    [RelayCommand] private Task RollbackAsync()=>ChangeAsync(true);
    private async Task ChangeAsync(bool rollback)
    {
        if(Busy || (rollback ? !CanRollback : !CanApply))return; Busy=true;
        try
        {
            if(servers.GetRunningSlugs().Count>0){Message="Stop running servers before changing the PocketMC application.";return;}
            var answer=await dialogs.ShowDialogAsync(rollback?"Restore previous PocketMC?":"Install verified update?",
                rollback ? "Switch the app launcher back to its retained version? Your servers, worlds and backups are not changed." :
                $"Set {_staged!.Tag} as the next launch? Your current version stays available for rollback. Your data is not replaced.",
                DialogType.Question,true);
            if(answer!=DialogResult.Yes){Message="No changes made.";return;}
            if(servers.GetRunningSlugs().Count>0){Message="A server started; no changes made.";return;}
            string[] operation;
            if(rollback) operation=["rollback"];
            else
            {
                var artifact=await packages.VerifyStagedAsync(_staged!);
                operation=["apply",artifact.Path,artifact.Sha256,_staged!.Tag];
            }
            await RunInstalledHelperAsync(operation);
            Message=rollback?"Previous launcher restored. Quit and reopen PocketMC.":"Updated launcher is ready. Quit and reopen PocketMC.";
            if(!rollback && _staged!=null){TryDiscard(_staged);_staged=null;}
        }
        catch(Exception e){Message=$"Application change not completed: {e.Message}";}
        finally{Busy=false;}
    }

    private void TryDiscard(StagedDesktopUpdate staged)
    {
        // The launcher was already switched or a verified replacement has been staged.
        // A cleanup failure must not falsely report an installation failure.
        try{packages.Discard(staged);}catch(IOException){}catch(UnauthorizedAccessException){}
    }

    private static async Task RunInstalledHelperAsync(string[] operation)
    {
        if(!OperatingSystem.IsLinux())throw new PlatformNotSupportedException("Use the native package manager on this OS.");
        string exe=Environment.ProcessPath??throw new InvalidOperationException("Could not identify this installation.");
        using var shipped=typeof(DesktopUpdateControls).Assembly.GetManifestResourceStream("PocketMC.ApplyDesktopUpdate.sh")
            ?? throw new InvalidOperationException("This build does not include the native update helper.");
        var directory=Directory.CreateTempSubdirectory("pocketmc-update-");
        try
        {
            var file=Path.Combine(directory.FullName,"apply.sh");
            await using(var fs=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None)) await shipped.CopyToAsync(fs);
            var psi=new ProcessStartInfo("/bin/bash"){UseShellExecute=false,RedirectStandardError=true,RedirectStandardOutput=true};
            // Fixed system tools only. Prevent caller-specific non-interactive shell or Python hooks.
            psi.Environment.Remove("BASH_ENV");psi.Environment.Remove("ENV");psi.Environment.Remove("PYTHONPATH");psi.Environment.Remove("PYTHONHOME");
            psi.Environment["PATH"]="/usr/bin:/bin";
            psi.ArgumentList.Add(file);foreach(string arg in operation)psi.ArgumentList.Add(arg);psi.ArgumentList.Add(exe);
            using var process=Process.Start(psi)??throw new IOException("Could not run update helper.");
            var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();
            await Task.WhenAll(output,error,process.WaitForExitAsync());
            if(process.ExitCode!=0)
            {
                var last=(await error).Split('\n',StringSplitOptions.RemoveEmptyEntries).LastOrDefault()??"Use the official package manager for this installation.";
                var safe=new string(last.Where(c=>!char.IsControl(c)).Take(250).ToArray());
                throw new IOException(safe);
            }
        }
        finally{directory.Delete(true);}
    }
}
