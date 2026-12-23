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
        });
        nav.NavigateToDetailPage(marketplace, $"{category}: {_instance.Name}", PocketMC.App.Navigation.DetailRouteKind.PluginBrowser,
            PocketMC.App.Navigation.DetailBackNavigation.PreviousDetail);
    }

    [RelayCommand]
    private async Task ImportJavaDataPackAsync()
    {
        if (_instance is not { } instance || !CanChangeJavaPacks()) return;
        string? path = await _dialogService.OpenFileDialogAsync("Select Java data pack", "Data pack (*.zip)|*.zip");
        if (string.IsNullOrWhiteSpace(path) || !ReferenceEquals(instance, _instance)) return;
        await ChangeJavaPackAsync(instance, () => JavaDataPackLibrary.ImportAsync(instance, path), "Data pack installed.");
    }

    [RelayCommand]
    private async Task ToggleJavaDataPackAsync()
    {
        if (_instance is not { } instance || SelectedJavaDataPack is not { } item) return;
        await ChangeJavaPackAsync(instance, () => JavaDataPackLibrary.SetEnabledAsync(instance, item, !item.Enabled), item.Enabled ? "Data pack disabled." : "Data pack enabled.");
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
