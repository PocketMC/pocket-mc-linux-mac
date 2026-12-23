using System;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using PocketMC.App.Views;

namespace PocketMC.App
{
    public partial class App : Application
    {
        public static IServiceProvider Services { get; set; } = null!;

        public override void Initialize()
        {
            AvaloniaXamlLoader.Load(this);
            DialogViewport.Install();
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var settingsService = Services.GetRequiredService<PocketMC.Core.Services.ISettingsService>();

                Localization.LocalizationService.Instance.SetLanguage(settingsService.Settings.Language);

                // Apply saved theme and accent before showing first window
                var themeManager = Services.GetService<PocketMC.Infrastructure.Services.ThemeManager>();
                if (themeManager != null && Enum.TryParse<PocketMC.Infrastructure.Services.ThemeMode>(settingsService.Settings.Theme, ignoreCase: true, out var themeMode))
                {
                    themeManager.ApplyTheme(themeMode);
                }

                Services.GetService<PocketMC.App.Services.AccentColorService>()?.ApplyCurrentAccent();
                _ = System.Threading.Tasks.Task.Run(() => PocketMC.Infrastructure.Configuration.AppConfig.RefreshRemoteConfigAsync());

                var dispatcher = Avalonia.Threading.Dispatcher.UIThread;
                string? pendingRoute = PocketMC.App.Services.DesktopActivation.SelectRoute(desktop.Args);
                string? pendingDiscord = PocketMC.App.Services.DesktopActivation.ConsumeAssociation(desktop.Args);
                bool DisplayRoute()
                {
                    if (pendingRoute == null || desktop.MainWindow?.DataContext is not ViewModels.MainWindowViewModel vm) return false;
                    RestoreMainWindow();
                    switch (pendingRoute)
                    {
                        case "dashboard": vm.NavigateDashboard(); break;
                        case "remote":
                            vm.NavigateRemoteControl();
                            if (pendingDiscord is string privateLink && vm.CurrentViewModel is ViewModels.RemoteControlViewModel remote)
                            {
                                pendingDiscord = null;
                                dispatcher.Post(() => { _ = remote.ConfirmDiscordAssociationAsync(privateLink); });
                            }
                            break;
                        case "settings": vm.NavigateSettings(); break;
                        case "tunnel": vm.NavigateTunnel(); break;
                        case "runtimes": vm.NavigateRuntimes(); break;
                        case "news": vm.NavigateNews(); break;
                        case "about": vm.NavigateAbout(); break;
                    }
                    pendingRoute = null;
                    pendingDiscord = null;
                    return true;
                }
                void Activate(IEnumerable<string> args)
                {
                    pendingRoute = PocketMC.App.Services.DesktopActivation.SelectRoute(args);
                    pendingDiscord = args.FirstOrDefault(PocketMC.RemoteControl.Services.DiscordAssociationService.IsAssociationLink);
                    if (!DisplayRoute()) RestoreMainWindow();
                }
                if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activation)
                    activation.Activated += (_, e) =>
                    {
                        if (e is ProtocolActivatedEventArgs received)
                            dispatcher.Post(() => Activate([received.Uri.OriginalString]));
                    };
                SplashWindow.ShowSplash();

                if (!settingsService.Settings.HasCompletedInitialSetup)
                {
                    var setupWindow = Services.GetRequiredService<RootDirectorySetupWindow>();
                    var setupVm = (PocketMC.App.ViewModels.RootDirectorySetupViewModel)setupWindow.DataContext!;
                    desktop.MainWindow = setupWindow;

                    setupVm.SetupCompleted += () =>
                    {
                        var mainWindow = Services.GetRequiredService<MainWindow>();
                        desktop.MainWindow = mainWindow;
                        mainWindow.Show();
                        DisplayRoute();
                        setupWindow.Close();
                    };
                }
                else
                {
                    desktop.MainWindow = Services.GetRequiredService<MainWindow>();
                }

                Services.GetRequiredService<PocketMC.Core.Services.ISingleInstanceService>()
                    .StartListening(args => dispatcher.Post(() => Activate(args)));

                if (desktop.MainWindow != null)
                {
                    bool firstDisplay = true;
                    desktop.MainWindow.Loaded += async (s, e) =>
                    {
                        if (!firstDisplay) return; // Restoring a hidden window must not hide it again.
                        firstDisplay = false;
                        SplashWindow.CloseSplash();
                        bool activated = DisplayRoute();
                        if (!activated && desktop.MainWindow is MainWindow && settingsService.Settings.StartMinimizedToTray)
                        {
                            desktop.MainWindow.Hide();
                            return; // Don't show transient news dialogs over a hidden owner.
                        }
                        try
                        {
                            var whatsNewService = Services.GetRequiredService<PocketMC.Infrastructure.WhatsNew.WhatsNewService>();
                            if (whatsNewService.ShouldShow())
                            {
                                var whatsNewWin = new WhatsNewWindow(whatsNewService);
                                await whatsNewWin.ShowDialog(desktop.MainWindow);
                            }
                        }
                        catch { }

                        try
                        {
                            var newsService = Services.GetService<PocketMC.Infrastructure.News.NewsService>();
                            if (newsService != null)
                            {
                                await newsService.SyncAsync();
                                foreach (var item in newsService.GetPendingPopupNews())
                                {
                                    var popup = new NewsPopupWindow(item);
                                    await popup.ShowDialog(desktop.MainWindow);
                                    if (popup.WasAcknowledged)
                                    {
                                        newsService.MarkRead(item.Metadata.Id);
                                    }
                                }
                            }
                        }
                        catch { }
                    };
                }

                // RemoteDashboardStartup owns listener/tunnel restoration. Merely
                // having a paired Playit account does not request game-agent autostart.


            }

            base.OnFrameworkInitializationCompleted();
        }

        private void TrayIcon_Clicked(object? sender, EventArgs e)
        {
            RestoreMainWindow();
        }

        private void TrayOpen_Clicked(object? sender, EventArgs e)
        {
            RestoreMainWindow();
        }

        private void TrayQuit_Clicked(object? sender, EventArgs e)
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.Shutdown();
            }
        }

        private void RestoreMainWindow()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow != null)
            {
                if (!desktop.MainWindow.IsVisible)
                {
                    desktop.MainWindow.Show();
                }
                if (desktop.MainWindow.WindowState == Avalonia.Controls.WindowState.Minimized)
                {
                    desktop.MainWindow.WindowState = Avalonia.Controls.WindowState.Normal;
                }
                desktop.MainWindow.Activate();
            }
        }
    }
}
