using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using PocketMC.App.Services;
using PocketMC.App.ViewModels;
using PocketMC.Core.Services;

namespace PocketMC.App.Views;

public partial class MainWindow : Window
{
    public static readonly DirectProperty<MainWindow, Thickness> TitleBarContentMarginProperty =
        AvaloniaProperty.RegisterDirect<MainWindow, Thickness>(
            nameof(TitleBarContentMargin),
            o => o.TitleBarContentMargin);

    private readonly Avalonia.Threading.DispatcherTimer _wallpaperRefresh = new() { Interval = TimeSpan.FromSeconds(60) };
    private DateTime _lastBackdropRequest;
    private int _backdropRevision;
    private Thickness _titleBarContentMargin;
    private MainWindowViewModel? _subscribedVm;
    private bool _checkedForDesktopUpdate;

    public Thickness TitleBarContentMargin
    {
        get => _titleBarContentMargin;
        private set => SetAndRaise(TitleBarContentMarginProperty, ref _titleBarContentMargin, value);
    }

    public MainWindow()
    {
        InitializeComponent();
        TitleBarContentMargin = GetDefaultTitleBarMargin();
        _wallpaperRefresh.Tick += (_, _) => { if (IsVisible && WindowState != WindowState.Minimized) ApplyBackdropFromSettings(); };
        Activated += (_, _) => { if (IsVisible && (DateTime.UtcNow - _lastBackdropRequest).TotalSeconds > 10) ApplyBackdropFromSettings(); };
    }

    public MainWindow(MainWindowViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }

    public static Thickness GetDefaultTitleBarMargin(OSPlatform? platform = null)
    {
        if (platform.HasValue)
        {
            if (platform.Value == OSPlatform.OSX) return new Thickness(80, 0, 0, 0);
            if (platform.Value == OSPlatform.Linux) return new Thickness(0, 0, 0, 0);
            return new Thickness(0, 0, 140, 0);
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return new Thickness(80, 0, 0, 0);
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return new Thickness(0, 0, 0, 0);
        }

        return new Thickness(0, 0, 140, 0);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_subscribedVm != null)
        {
            _subscribedVm.BackdropRefreshRequested -= ApplyBackdropFromSettings;
            _subscribedVm.UiScalingChanged -= ApplyClientZoom;
            _subscribedVm = null;
        }

        if (DataContext is MainWindowViewModel vm)
        {
            _subscribedVm = vm;
            _subscribedVm.BackdropRefreshRequested += ApplyBackdropFromSettings;
            _subscribedVm.UiScalingChanged += ApplyClientZoom;
            ApplyClientZoom();
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        RestoreShellGeometry();
        base.OnOpened(e);

        try
        {
            var accent = App.Services?.GetService<AccentColorService>();
            accent?.ObservePlatform(Application.Current?.PlatformSettings);
            accent?.ApplyCurrentAccent();
            ApplyBackdropFromSettings();
            if (!_checkedForDesktopUpdate && DataContext is MainWindowViewModel vm)
            {
                _checkedForDesktopUpdate = true;
                _ = vm.CheckDesktopUpdateAsync(); // Non-blocking; no package installation.
            }
        }
        catch
        {
            // Non-critical visual fallback
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel && ShouldHideInsteadOfClosing(e.CloseReason, e.IsProgrammatic,
                App.Services?.GetService<ISettingsService>()?.Settings.MinimizeToTrayOnClose == true))
        {
            e.Cancel = true;
            Hide(); // Tray Open or launching PocketMC again will restore this window.
        }
    }

    public static bool ShouldHideInsteadOfClosing(WindowCloseReason reason, bool isProgrammatic, bool enabled)
        => enabled && !isProgrammatic && reason == WindowCloseReason.WindowClosing;

    protected override void OnClosed(EventArgs e)
    {
        _wallpaperRefresh.Stop();
        ++_backdropRevision;
        App.Services?.GetService<WallpaperBackdropService>()?.Detach(WallpaperBlurLayer, WallpaperTintOverlay);
        SaveShellGeometry();
        if (_subscribedVm != null)
        {
            _subscribedVm.BackdropRefreshRequested -= ApplyBackdropFromSettings;
            _subscribedVm.UiScalingChanged -= ApplyClientZoom;
            _subscribedVm.Dispose();
            _subscribedVm = null;
        }

        base.OnClosed(e);
    }

    public void ApplyBackdropFromSettings() => _ = RefreshWallpaperAsync();

    private async Task RefreshWallpaperAsync()
    {
        int revision = ++_backdropRevision;
        _lastBackdropRequest = DateTime.UtcNow;
        try
        {
            var wallpaperService = App.Services?.GetService<WallpaperBackdropService>();
            var settings = App.Services?.GetService<ISettingsService>()?.Settings;
            var vm = DataContext as MainWindowViewModel;

            if (wallpaperService == null)
            {
                if (vm != null)
                {
                    vm.IsWallpaperActive = false;
                }
                return;
            }

            if (settings != null && string.Equals(settings.WindowBackdrop, "None", StringComparison.OrdinalIgnoreCase))
            {
                _wallpaperRefresh.Stop();
                wallpaperService.Detach(WallpaperBlurLayer, WallpaperTintOverlay);
                if (vm != null)
                {
                    vm.IsWallpaperActive = false;
                }
                return;
            }

            double blur = settings?.WallpaperBlurRadius ?? 80.0;
            double tint = settings?.WallpaperTintOpacity ?? 0.72;
            string? customPath = settings?.CustomBackgroundImagePath;

            _wallpaperRefresh.Start();
            var visible = await wallpaperService.ApplyAsync(WallpaperBlurLayer, WallpaperTintOverlay, blur, tint, customPath,
                ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark);
            if (revision == _backdropRevision && vm != null) vm.IsWallpaperActive = visible;
        }
        catch
        {
            if (revision == _backdropRevision && DataContext is MainWindowViewModel vm)
            {
                vm.IsWallpaperActive = false;
            }
        }
    }

    private void TitleBar_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual source && (source is Button || source.GetVisualAncestors().OfType<Button>().Any())) return;
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var vm = DataContext as MainWindowViewModel;

        if (vm != null && !e.Handled)
        {
            var primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            if ((e.Key == Key.D0 || e.Key == Key.NumPad0) && e.KeyModifiers == primary)
            {
                vm.ResetUiScaling();
                e.Handled = true;
                return;
            }
            var action = ShellShortcut.Resolve(e.Key, e.KeyModifiers, OperatingSystem.IsMacOS(), e.Source is TextBox);
            if (action == ShellShortcutAction.TogglePane && CompactNavigationButton.IsVisible)
            {
                CompactNavigationButton.Flyout?.ShowAt(CompactNavigationButton);
                e.Handled = true;
                return;
            }
            var command = action switch
            {
                ShellShortcutAction.Back when vm.CanNavigateBack => vm.NavigateBackCommand,
                ShellShortcutAction.Forward when vm.CanNavigateForward => vm.NavigateForwardCommand,
                ShellShortcutAction.Dashboard => vm.NavigateDashboardCommand,
                ShellShortcutAction.Tunnel => vm.NavigateTunnelCommand,
                ShellShortcutAction.Remote => vm.NavigateRemoteControlCommand,
                ShellShortcutAction.Runtimes => vm.NavigateRuntimesCommand,
                ShellShortcutAction.Settings => vm.NavigateSettingsCommand,
                ShellShortcutAction.About => vm.NavigateAboutCommand,
                ShellShortcutAction.News => vm.NavigateNewsCommand,
                ShellShortcutAction.TogglePane => vm.TogglePaneCommand,
                ShellShortcutAction.Refresh => App.Services?.GetService<DashboardViewModel>()?.RefreshInstancesCommand,
                ShellShortcutAction.New => App.Services?.GetService<DashboardViewModel>()?.NewInstanceCommand,
                _ => (System.Windows.Input.ICommand?) null,
            };
            if (command?.CanExecute(null) == true)
            {
                command.Execute(null);
                e.Handled = true;
                return;
            }
        }
        base.OnKeyDown(e);
    }
}
