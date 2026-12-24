using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PocketMC.App.Localization;
using PocketMC.App.ViewModels;
using PocketMC.App.Views;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Services;
using App = PocketMC.App.App;

var screenshotDir = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
var matrix = args.Contains("--matrix");
if (matrix) System.Net.Http.HttpClient.DefaultProxy = new System.Net.WebProxy("http://127.0.0.1:1", false); // No external test traffic.
if (screenshotDir != null) Directory.CreateDirectory(screenshotDir);
var temporary = Directory.CreateTempSubdirectory("pocketmc-ui-smoke-");
try
{
    // Full production registrations, with a disposable profile and hosted network services NOT started.
    var settings = new SettingsService(temporary.FullName);
    settings.SetDataRoot(Path.Combine(temporary.FullName, "data"));
    settings.Settings.EnableTelemetry = false;
    settings.Settings.EnableAutoUpdates = false;
    settings.Settings.EnableDiscordRpc = false;
    settings.Settings.WindowBackdrop = "None";
    settings.Save();
    using var host = PocketMC.App.Program.CreateHostBuilder(Array.Empty<string>())
        .ConfigureServices(services => services.AddSingleton<ISettingsService>(settings)).Build();
    var store = host.Services.GetRequiredService<IInstanceService>();
    store.CreateInstanceAsync("SMP with friends", EngineType.Paper, "1.21.4").GetAwaiter().GetResult();
    var hidden = store.CreateInstanceAsync("Creative archive", EngineType.VanillaJava, "1.21.4").GetAwaiter().GetResult();
    hidden.IsHidden = true;
    store.SaveInstanceAsync(hidden).GetAwaiter().GetResult();
    App.Services = host.Services;
    AppBuilder.Configure<App>().UseSkia().WithInterFont()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
        .SetupWithoutStarting();
    LocalizationService.Instance.SetLanguage("en");
    var window = host.Services.GetRequiredService<MainWindow>();
    window.Width = 1160;
    window.Height = 760;
    window.Show();
    var themes = host.Services.GetRequiredService<ThemeManager>();
    themes.ApplyTheme(ThemeMode.Light);
    var dashboard = host.Services.GetRequiredService<DashboardViewModel>();
    PumpUntil(() => window.GetVisualDescendants().OfType<DashboardView>().Any() &&
                    dashboard.ListVm.Instances.Count == 1);
    Check(VisibleText("SMP with friends") && !VisibleText("Creative archive"), "booted dashboard reflects saved visible instance");
    SaveFrame("dashboard-en.png");
    var status = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.IsEffectivelyVisible && t.Text == "Stopped");
    PumpUntil(() => status.Foreground is Avalonia.Media.ISolidColorBrush brush && brush.Color.R < 100);
    themes.ApplyTheme(ThemeMode.Dark);
    PumpUntil(() => status.Foreground is Avalonia.Media.ISolidColorBrush brush && brush.Color.R > 180);
    SaveFrame("dashboard-dark.png");
    themes.ApplyTheme(ThemeMode.Light);
    PumpUntil(() => status.Foreground is Avalonia.Media.ISolidColorBrush brush && brush.Color.R < 100);
    Check(true, "status labels adapt to light and dark surfaces without changing server state");
    var showAll = window.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Content as string == "Show All (1 hidden)");
    Click(showAll);
    PumpUntil(() => showAll.IsChecked == true && dashboard.ListVm.Instances.Count == 2);
    Check(VisibleText("Creative archive"), "clicking Show All reveals the saved hidden instance");
    SaveFrame("dashboard-show-all.png");
    Click(showAll);
    PumpUntil(() => dashboard.ListVm.Instances.Count == 1);
    var options = window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && b.Flyout is MenuFlyout);
    Click(options);
    var flyout = (MenuFlyout)options.Flyout!;
    PumpUntil(() => flyout.IsOpen && flyout.Items.OfType<MenuItem>().Any(i => i.Header as string == "Hide Instance"));
    var visibleCard = dashboard.ListVm.Instances.Single();
    var menuItems = flyout.Items.OfType<MenuItem>().ToList();
    Check(menuItems.All(i => ReferenceEquals(i.DataContext, visibleCard)), "popup items belong to the selected card");
    Check(menuItems.Count == 8 && menuItems.All(i => i.Command != null && ReferenceEquals(i.CommandParameter, visibleCard)), "all eight popup actions have dashboard commands and the clicked card");
    Click(menuItems.Single(i => i.Header as string == "Pin to Top"));
    PumpUntil(() => visibleCard.IsPinned && !flyout.IsOpen);
    Check(store.ListInstancesAsync().GetAwaiter().GetResult().Single(x => x.Name == visibleCard.Name).PinnedAt.HasValue, "clicking Pin persists the selected card");
    options = window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && b.Flyout is MenuFlyout);
    Click(options);
    flyout = (MenuFlyout)options.Flyout!;
    PumpUntil(() => flyout.IsOpen);
    menuItems = flyout.Items.OfType<MenuItem>().ToList();
    Click(menuItems.Single(i => i.Header as string == "Hide Instance"));
    PumpUntil(() => dashboard.ListVm.Instances.Count == 0 && !flyout.IsOpen);
    Check(VisibleText("All servers are hidden"), "opening instance options and clicking Hide shows recoverable empty state");
    Click(showAll);
    PumpUntil(() => dashboard.ListVm.Instances.Count == 2);
    // Switch the selected language through the real Settings VM save path.
    var shell = (MainWindowViewModel)window.DataContext!;
    shell.NavigateSettingsCommand.Execute(null);
    PumpUntil(() => window.GetVisualDescendants().OfType<AppSettingsPage>().Any());
    var settingsVm = (AppSettingsViewModel)shell.CurrentViewModel!;
    foreach (var percentage in new[] { 75, 125, 150, 200 })
    {
        settingsVm.SelectedUiScaling = percentage;
        var toggle = window.GetVisualDescendants().OfType<Button>().Single(b => b.Command == shell.TogglePaneCommand);
        var compactNav = window.FindControl<Button>("CompactNavigationButton")!;
        if (compactNav.IsEffectivelyVisible)
        {
            PumpUntil(() => compactNav.Bounds.Width > 0 && compactNav.Bounds.Height > 0);
            var hit = UiRoutes.Reach(window, compactNav) ?? throw new InvalidOperationException("Compact navigation button is offscreen");
            window.MouseMove(hit); window.MouseDown(hit, MouseButton.Left); window.MouseUp(hit, MouseButton.Left);
            var navigation = (MenuFlyout)compactNav.Flyout!;
            PumpUntil(() => navigation.IsOpen && navigation.Items.OfType<MenuItem>().All(item => item.Command != null));
            Check(navigation.Items.Count == 7, $"compact menu exposes all seven destinations at {percentage}%");
            navigation.Hide();
            continue;
        }
        var before = shell.IsPaneOpen;
        PumpUntil(() => toggle.Bounds.Width > 0 && Math.Abs(
            (toggle.TranslatePoint(new Point(10, 0), window)!.Value.X - toggle.TranslatePoint(default, window)!.Value.X)
            - percentage / 10d) < .05);
        Click(toggle);
        PumpUntil(() => shell.IsPaneOpen != before);
        Check(new SettingsService(temporary.FullName).Settings.UiScaling == percentage, $"at {percentage}% layout, hit testing and saved preference agree");
    }
    window.KeyPress(Key.D0, RawInputModifiers.Control, PhysicalKey.Digit0, "0");
    window.KeyRelease(Key.D0, RawInputModifiers.Control, PhysicalKey.Digit0, "0");
    PumpUntil(() => settingsVm.SelectedUiScaling == 100 && shell.UiScalePercent == 100);
    Check(new SettingsService(temporary.FullName).Settings.UiScaling == 100, "Reset returns to 100% without changing OS DPI");
    settingsVm.SelectedLanguage = settingsVm.Languages.Single(l => l.Tag == "zh-CN");
    // No Save button should be required to switch the app language.
    PumpUntil(() => VisibleText(LocalizationService.T("App Settings")));
    Check(new SettingsService(temporary.FullName).Settings.Language == "zh-CN", "language persisted on disk without a separate Save");
    Check(!VisibleText("Storage & Data Directory"), "settings header translated");
    SaveFrame("settings-zh-CN.png");
    shell.NavigateDashboardCommand.Execute(null);
    PumpUntil(() => window.GetVisualDescendants().OfType<DashboardView>().Any() && VisibleText(LocalizationService.T("Instances")));
    Check(VisibleText(LocalizationService.T("Stopped")), "status display translated without changing the server state");
    SaveFrame("dashboard-zh-CN.png");
    // Do not read any real user's desktop picture during this renderer test.
    var wallpaper = Path.Combine(temporary.FullName, "fixture-wallpaper.png");
    void WriteWallpaper(SkiaSharp.SKColor color)
    {
        using var bitmap = new SkiaSharp.SKBitmap(80, 60);
        bitmap.Erase(color);
        using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        using var output = File.Create(wallpaper);
        png.SaveTo(output);
    }
    var layer = window.FindControl<Image>("WallpaperBlurLayer")!;
    WriteWallpaper(SkiaSharp.SKColors.Firebrick);
    settings.Settings.CustomBackgroundImagePath = wallpaper;
    settings.Settings.WindowBackdrop = "BlurredWallpaper";
    shell.RequestBackdropRefresh();
    PumpUntil(() => shell.IsWallpaperActive && layer.IsVisible && layer.Source != null);
    var firstImage = layer.Source;
    WriteWallpaper(SkiaSharp.SKColors.Navy);
    File.SetLastWriteTimeUtc(wallpaper, DateTime.UtcNow.AddMinutes(-3));
    shell.RequestBackdropRefresh();
    PumpUntil(() => layer.Source != null && !ReferenceEquals(firstImage, layer.Source));
    SaveFrame("wallpaper-local-fixture.png");
    // Even a refresh raced by disabling the backdrop must leave no old image attached.
    shell.RequestBackdropRefresh();
    settings.Settings.WindowBackdrop = "None";
    shell.RequestBackdropRefresh();
    PumpUntil(() => !shell.IsWallpaperActive && !layer.IsVisible && layer.Source == null);
    Check(true, "real window reloads a replaced local wallpaper and detaches it when disabled");
    if (args.Contains("--dialogs")) UiDialogs.Run(window, settings, themes, screenshotDir);
    if (args.Contains("--responsive")) { LocalizationService.Instance.SetLanguage("en"); UiAdaptiveSizes.Run(window, shell, settings, host.Services, screenshotDir); }
    if (matrix) UiRoutes.Run(window, dashboard, shell, settings, themes, screenshotDir, host.Services);
    var viewport = window.ClientSize;
    window.Close();
    var closed = new SettingsService(temporary.FullName).Settings;
    Check(closed.WindowWidth == viewport.Width && closed.WindowHeight == viewport.Height,
        "normal window geometry persisted independently of content zoom");
    Console.WriteLine("PASS Linux/headless shell, pointer input, dashboard filtering and Settings language switch.");

    bool VisibleText(string text) => window.GetVisualDescendants().OfType<TextBlock>()
        .Any(t => t.IsEffectivelyVisible && t.Text == text);
    void Click(Control control)
    {
        var top = TopLevel.GetTopLevel(control) ?? throw new InvalidOperationException("Unattached control");
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), top);
        if (point == null) throw new InvalidOperationException("Unattached checkbox");
        top.MouseMove(point.Value);
        top.MouseDown(point.Value, MouseButton.Left);
        top.MouseUp(point.Value, MouseButton.Left);
    }
    void SaveFrame(string name)
    {
        using var image = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Renderer returned no frame.");
        Check(image.PixelSize.Width >= 1000 && image.PixelSize.Height >= 600, $"rendered {name} at {image.PixelSize}");
        if (screenshotDir != null) image.Save(Path.Combine(screenshotDir, name));
    }
}
finally { temporary.Delete(recursive: true); }

static void PumpUntil(Func<bool> ready)
{
    var expires = DateTime.UtcNow.AddSeconds(15);
    do
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        if (ready()) return;
        Thread.Sleep(10);
    } while (DateTime.UtcNow < expires);
    throw new TimeoutException("Expected UI state not reached.");
}

static void Check(bool condition, string evidence)
{
    if (!condition) throw new InvalidOperationException(evidence);
    Console.WriteLine("OK " + evidence);
}
