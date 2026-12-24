using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PocketMC.App.Services;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Services;

namespace PocketMC.App.ViewModels.Settings;

public partial class SettingsAddonsVM
{
    public bool SupportsJavaDataPacks => _instance != null && JavaDataPackLibrary.Supports(_instance.EngineType);
    public ObservableCollection<JavaDataPack> JavaDataPacks { get; } = new();
    [ObservableProperty] private JavaDataPack? _selectedJavaDataPack;
    [ObservableProperty] private string _javaPackMessage = "";
    [ObservableProperty] private string _javaPackFilter = "";
    partial void OnJavaPackFilterChanged(string value) => LoadJavaDataPacks();

    private void LoadJavaDataPacks()
    {
        SelectedJavaDataPack = null;
        JavaDataPacks.Clear();
        if (_instance == null || !SupportsJavaDataPacks || !Directory.Exists(_instance.Path)) return;
        try
        {
            foreach (var entry in JavaDataPackLibrary.List(_instance).Where(p => p.Name.Contains(JavaPackFilter, StringComparison.OrdinalIgnoreCase)))
                JavaDataPacks.Add(entry);
        }
        catch (Exception ex) { JavaPackMessage = ex.Message; }
    }

    [RelayCommand]
    private void BrowseJavaDataPacks() => OpenPackCatalog("Data packs");

    public event Action<string,string>? ResourcePackChosen;
    [RelayCommand]
    private void BrowseJavaResourcePacks() => OpenPackCatalog("Resource packs");

    private void OpenPackCatalog(string category)
    {
        if (!SupportsJavaDataPacks || _instance == null) return;
        var nav = App.Services?.GetService(typeof(PocketMC.App.Navigation.IAppNavigationService)) as PocketMC.App.Navigation.IAppNavigationService;
        var marketplace = App.Services?.GetService(typeof(MarketplaceViewModel)) as MarketplaceViewModel;
        if (nav == null || marketplace == null) return;
        var target = _instance;
        marketplace.Initialize(target, category, (url, hash) =>
        {
            if (ReferenceEquals(target, _instance)) ResourcePackChosen?.Invoke(url, hash);
        }, profile => { if (ReferenceEquals(target,_instance)) ResourceProfile=profile; });
        nav.NavigateToDetailPage(marketplace, $"{category}: {_instance.Name}", PocketMC.App.Navigation.DetailRouteKind.PluginBrowser,
            PocketMC.App.Navigation.DetailBackNavigation.PreviousDetail);
    }

    [ObservableProperty] private JavaResourcePackProfile? _resourceProfile;
    public void LoadResourceProfile(string url,string hash)
    {
        try { ResourceProfile=_instance==null || !SupportsJavaDataPacks?null:JavaResourcePackProfile.Read(_instance.Path,url,hash);}
        catch(Exception ex){ ResourceProfile=null; JavaPackMessage=ex.Message; }
    }
    private void StageResource(JavaResourcePackProfile? selection)
    {
        ResourceProfile=selection;
        ResourcePackChosen?.Invoke(selection is { IsEnabled:true }?selection.DownloadUrl:"",selection is { IsEnabled:true }?selection.Sha1Hash:"");
        JavaPackMessage="Review the changes in Advanced, then save.";
    }
    [RelayCommand]
    private void ToggleClientPack()
    {
        if(ResourceProfile is {} p) StageResource(p with {IsEnabled=!p.IsEnabled});
    }
    [RelayCommand]
    private void RemoveClientPack() => StageResource(null);
    [RelayCommand]
    private async Task IdentifyLocalClientPackAsync()
    {
        if (_instance is not {} target) return;
        string? file=await _dialogService.OpenFileDialogAsync("Identify resource ZIP on Modrinth (checksum only)","Resource pack (*.zip)|*.zip");
        if(file==null || !ReferenceEquals(_instance,target)) return;
        try
        {
            var mr=App.Services?.GetService(typeof(ModrinthService)) as ModrinthService ?? throw new InvalidOperationException("Modrinth is unavailable.");
            var profile=await JavaResourcePackProfile.LookupFileAsync(file,target.EngineVersion,mr);
            if(ReferenceEquals(_instance,target)) StageResource(profile);
        }
        catch(Exception ex){ if(ReferenceEquals(_instance,target)) JavaPackMessage=ex.Message;}
    }
    [RelayCommand]
    private async Task CheckClientPackAsync()
    {
        if(_instance is not {} target || ResourceProfile is not {} installed) return;
        try
        {
            var type=installed.Provider=="CurseForge"?typeof(CurseForgeService):typeof(ModrinthService);
            var provider=App.Services?.GetService(type) as IAddonProvider ?? throw new InvalidOperationException("Marketplace is unavailable.");
            var next=await installed.CheckUpdateAsync(provider,target.EngineVersion);
            if(!ReferenceEquals(target,_instance)||!ReferenceEquals(installed,ResourceProfile)) return;
            if(next.VersionId==installed.VersionId){JavaPackMessage="Client resource pack is up to date.";return;}
            StageResource(next);
        }
        catch(Exception ex){if(ReferenceEquals(_instance,target)) JavaPackMessage=ex.Message;}
    }

    [RelayCommand]
    private async Task ImportJavaDataPackAsync()
    {
        if (_instance is not { } instance || !CanChangeJavaPacks()) return;
        var files = await _dialogService.OpenFilesDialogAsync("Select Java data packs", "Data pack (*.zip)|*.zip");
        if (files.Length == 0 || !ReferenceEquals(instance,_instance)) return;
        var errors = new System.Collections.Generic.List<string>();
        int imported=0;
        foreach(var file in files)
        {
            try { await Task.Run(()=>JavaDataPackLibrary.ImportAsync(instance,file)); imported++; }
            catch(Exception ex){ errors.Add(Path.GetFileName(file)+": "+ex.Message); }
        }
        if(ReferenceEquals(instance,_instance)){LoadJavaDataPacks();JavaPackMessage=$"Imported {imported} of {files.Length} pack(s). "+string.Join("; ",errors);}

    }

    [RelayCommand]
    private async Task ToggleJavaDataPackAsync()
    {
        if (_instance is not { } instance || SelectedJavaDataPack is not { } item) return;
        await ChangeJavaPackAsync(instance, () => JavaDataPackLibrary.SetEnabledAsync(instance, item, !item.Enabled), item.Enabled ? "Data pack disabled." : "Data pack enabled.");
    }

    [ObservableProperty] private string _javaPackDetails="";
    partial void OnSelectedJavaDataPackChanged(JavaDataPack? value) => _ = LoadJavaPackDetailsAsync(value);
    private async Task LoadJavaPackDetailsAsync(JavaDataPack? pack)
    {
        JavaPackDetails="";
        if(pack==null || _instance is not {} target) return;
        try
        {
            var description=await Task.Run(()=>
            {
                var(meta,id,compat)=JavaDataPackLibrary.Describe(target,pack);
                var source=JavaDataPackMarketplace.FindTracked(target,pack);
                var lines=new[]{meta.Description,
                    source==null ? "Local pack; source unverified." : $"{source.Provider} · {source.Project} · {source.Version}",
                    compat.IsIncompatible ? compat.Reason : meta.MinecraftVersionRange == null ? null : "Minecraft: "+meta.MinecraftVersionRange,
                    id.RequiredDependencies.Count==0 ? null : "Required: "+string.Join(", ",id.RequiredDependencies),
                    id.OptionalDependencies.Count==0 ? null : "Optional: "+string.Join(", ",id.OptionalDependencies)};
                return string.Join("\n",lines.Where(t=>!string.IsNullOrWhiteSpace(t)));
            });
            if(ReferenceEquals(target,_instance)&&ReferenceEquals(pack,SelectedJavaDataPack)) JavaPackDetails=description;
        }catch(Exception ex){if(ReferenceEquals(target,_instance)&&ReferenceEquals(pack,SelectedJavaDataPack)) JavaPackDetails=ex.Message;}
    }

    [RelayCommand]
    private async Task ReviewSelectedPackDependenciesAsync()
    {
        if(_instance is not {} target || SelectedJavaDataPack is not {} pack || !CanChangeJavaPacks()) return;
        try
        {
            var local=JavaDataPackMarketplace.FindTracked(target,pack);
            if(local==null)
            {
                var consent=await _dialogService.ShowDialogAsync("Identify local pack?", "Look up its checksum on Modrinth to find the exact version's dependencies? The file is not uploaded.",DialogType.Question,showCancel:true);
                if(consent is not (DialogResult.Yes or DialogResult.Ok) || !ReferenceEquals(target,_instance)) return;
            }
            Type type=local?.Provider=="CurseForge"?typeof(CurseForgeService):typeof(ModrinthService);
            var provider=App.Services?.GetService(type) as IAddonProvider ?? throw new InvalidOperationException("Provider unavailable.");
            var http=App.Services?.GetService(typeof(System.Net.Http.HttpClient)) as System.Net.Http.HttpClient ?? throw new InvalidOperationException("Marketplace unavailable.");
            var api=new JavaDataPackMarketplace(http);
            var(identified,_)=await api.CheckUpdateAsync(target,pack,provider);
            if(!ReferenceEquals(target,_instance)) return;
            var choice=await _dialogService.ShowDialogAsync("Repair required packs?", $"Keep {pack.Name} at its installed version and install the required packs. If this pack is enabled, disabled requirements will be re-enabled. Extra mods, plugins and resource packs need separate approval.",DialogType.Question,showCancel:true);
            if(choice is not (DialogResult.Yes or DialogResult.Ok)) return;
            await ChangeJavaPackAsync(target,()=>api.InstallAsync(target,provider,identified.Project,pinnedRootVersion:identified.Version,
                approveCompanions:deps=>PackCompanionConfirmation.AskAsync(_dialogService,deps)),"Required data packs are ready.");
        }catch(Exception ex){if(ReferenceEquals(target,_instance)) JavaPackMessage=ex.Message;}
    }

    [RelayCommand]
    private async Task UpdateAllJavaPacksAsync()
    {
        if (_instance is not {} target || !CanChangeJavaPacks()) return;
        var http=App.Services?.GetService(typeof(System.Net.Http.HttpClient)) as System.Net.Http.HttpClient;
        if(http==null){JavaPackMessage="Marketplace is unavailable.";return;}
        var worker=new JavaDataPackMarketplace(http);
        var updates=new System.Collections.Generic.List<(IAddonProvider Provider,ManagedDataPack Local,MarketplaceVersion Latest)>();
        var errors=new System.Collections.Generic.List<string>();
        int untracked=0;
        try
        {
            foreach(var entry in JavaDataPackLibrary.List(target))
            {
                var tracked=JavaDataPackMarketplace.FindTracked(target,entry);
                if(tracked==null){untracked++;continue;} // no unidentified local hashes submitted in a batch
                var type=tracked.Provider=="Modrinth"?typeof(ModrinthService):typeof(CurseForgeService);
                if(App.Services?.GetService(type) is not IAddonProvider provider) { errors.Add(entry.Name+": provider unavailable.");continue; }
                try { var(local,latest)=await worker.CheckUpdateAsync(target,entry,provider);
                    if(local.Version!=latest.Id) updates.Add((provider,local,latest)); }
                catch(Exception ex){errors.Add(entry.Name+": "+ex.Message);}
            }
            if(!ReferenceEquals(target,_instance)) return;
            if(updates.Count>0)
            {
                var decision=await _dialogService.ShowDialogAsync("Apply compatible pack updates?",
                    string.Join("\n",updates.Select(u=>u.Local.FileName+" → "+u.Latest.FileName))+"\nEach pack is updated separately. Edited files are kept.",DialogType.Question,showCancel:true);
                if(decision is not (DialogResult.Ok or DialogResult.Yes)) return;
            }
            int changed=0;
            foreach(var update in updates)
            {
                if(!ReferenceEquals(target,_instance) || !CanChangeJavaPacks()) break;
                try { await worker.InstallAsync(target,update.Provider,update.Local.Project,approvedVersion:update.Latest.Id,
                    approveCompanions:deps=>PackCompanionConfirmation.AskAsync(_dialogService,deps));changed++; }
                catch(Exception ex){ errors.Add(update.Local.FileName+": "+ex.Message); }
            }
            if(ReferenceEquals(target,_instance)){LoadJavaDataPacks();JavaPackMessage=$"Updated {changed} pack(s); {untracked} local pack(s) have no tracked source. "+string.Join("; ",errors);}
        }catch(Exception ex){if(ReferenceEquals(target,_instance)) JavaPackMessage=ex.Message;}
    }

    [RelayCommand]
    private async Task CheckJavaDataPackUpdateAsync()
    {
        if (_instance is not { } instance || SelectedJavaDataPack is not { } item || !CanChangeJavaPacks()) return;
        try
        {
            var http = App.Services?.GetService(typeof(System.Net.Http.HttpClient)) as System.Net.Http.HttpClient;
            if (http == null) throw new InvalidOperationException("Marketplace not available.");
            var source = JavaDataPackMarketplace.FindTracked(instance,item);
            if (source == null)
            {
                var consent = await _dialogService.ShowDialogAsync("Identify local pack?", "Look up this file's checksum on Modrinth? The file isn't uploaded.", DialogType.Question, showCancel:true);
                if (consent is not (DialogResult.Yes or DialogResult.Ok)) return;
            }
            Type kind = source?.Provider == "CurseForge" ? typeof(CurseForgeService) : typeof(ModrinthService);
            var provider = App.Services?.GetService(kind) as IAddonProvider ?? throw new InvalidOperationException("Provider unavailable.");
            var market = new JavaDataPackMarketplace(http);
            var (installed, latest) = await market.CheckUpdateAsync(instance,item,provider);
            if (!ReferenceEquals(instance,_instance)) return;
            if (installed.Version == latest.Id) { JavaPackMessage = $"{item.Name} is up to date."; return; }
            var answer = await _dialogService.ShowDialogAsync("Update data pack?",
                $"Replace “{item.Name}” with “{latest.FileName}” from {provider.Name}? Its enabled/disabled state will be kept.", DialogType.Question, showCancel:true);
            if (answer is not (DialogResult.Yes or DialogResult.Ok)) return;
            await ChangeJavaPackAsync(instance, () => market.InstallAsync(instance,provider,installed.Project,approvedVersion:latest.Id,
                approveCompanions:deps => PackCompanionConfirmation.AskAsync(_dialogService,deps)), "Data pack updated.");
        }
        catch (Exception ex) { if (ReferenceEquals(instance,_instance)) JavaPackMessage=ex.Message; }
    }

    [RelayCommand]
    private async Task RemoveJavaDataPackAsync()
    {
        if (_instance is not { } instance || SelectedJavaDataPack is not { } item || !CanChangeJavaPacks()) return;
        var decision = await _dialogService.ShowDialogAsync("Remove data pack?", $"Remove '{item.Name}' from this world?", DialogType.Question, showCancel: true);
        if (decision != DialogResult.Ok && decision != DialogResult.Yes) return;
        await ChangeJavaPackAsync(instance, () => JavaDataPackLibrary.RemoveAsync(instance, item), "Data pack removed.");
    }

    private bool CanChangeJavaPacks()
    {
        if (_isRunningCheck?.Invoke() != true) return SupportsJavaDataPacks;
        JavaPackMessage = "Stop the server before changing its data packs.";
        return false;
    }

    private async Task ChangeJavaPackAsync(ServerInstance instance, Func<Task> operation, string completed)
    {
        if (!ReferenceEquals(_instance, instance) || !CanChangeJavaPacks()) return;
        try
        {
            await Task.Run(operation);
            if (!ReferenceEquals(_instance, instance)) return;
            JavaPackMessage = completed;
            LoadJavaDataPacks();
        }
        catch (Exception ex) { if (ReferenceEquals(_instance, instance)) JavaPackMessage = ex.Message; }
    }
}
