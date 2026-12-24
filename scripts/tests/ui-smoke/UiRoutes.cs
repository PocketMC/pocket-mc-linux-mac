using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMC.App.Localization;
using PocketMC.App.ViewModels;
using PocketMC.App.Views;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;

internal static class UiRoutes
{
    private sealed record Observation(string Route, string Theme, int Zoom, string Anchor, bool Hit,
        int RealizedControls, string[] UnreachedControls);

    public static void Run(MainWindow window, DashboardViewModel dash, MainWindowViewModel shell, ISettingsService settings,
        ThemeManager theme, string? dir, IServiceProvider services)
    {
        var only=Environment.GetEnvironmentVariable("POCKETMC_UI_CASE");
        if(only!=null && !new[]{"Light-100","Light-150","Light-200","Dark-100","Dark-150","Dark-200"}.Contains(only))
            throw new ArgumentException("Unknown POCKETMC_UI_CASE (example: Light-150).");
        if (dir != null) { dir = Path.Combine(dir, "matrix"); Directory.CreateDirectory(dir); }
        var results = new List<Observation>();
        var card = dash.ListVm.Instances.First(c => c.Name == "SMP with friends");
        var fixtureWorld = Path.Combine(card.Instance.Path, "Garden");
        Directory.CreateDirectory(fixtureWorld);
        File.WriteAllBytes(Path.Combine(fixtureWorld, "level.dat"), new byte[] {1});
        settings.Settings.Language = "en"; settings.Save();
        LocalizationService.Instance.SetLanguage("en");
        foreach (var appearance in new[] { ThemeMode.Light, ThemeMode.Dark })
        foreach (var scale in new[] { 100, 150, 200 })
        {
            if (only != null && only != $"{appearance}-{scale}") continue;
            theme.ApplyTheme(appearance);
            settings.Settings.UiScaling = scale; shell.RefreshUiScaling();
            CheckRoute<DashboardView>("dashboard", () => shell.NavigateDashboardCommand.Execute(null),
                view => view.GetVisualDescendants().OfType<Button>().First(x => x.IsEffectivelyVisible && x.Command == dash.NewInstanceCommand));
            CheckRoute<NewInstancePage>("create-server", () => dash.NewInstanceCommand.Execute(null),
                view => view.GetVisualDescendants().OfType<TextBox>().First(t => t.Watermark == "my-survival-server"));
            CheckRoute<ServerConsolePage>("console", () => dash.OpenConsoleCommand.Execute(card),
                view => view.GetVisualDescendants().OfType<ToggleButton>().First(x => x.IsEffectivelyVisible && x.IsEffectivelyEnabled));
            CheckRoute<ServerSettingsPage>("server-settings", () => dash.ServerSettingsCommand.Execute(card),
                view => view.FindControl<ComboBox>("DetailPicker") is { IsEffectivelyVisible: true } picker ? picker :
                    view.GetVisualDescendants().OfType<Button>().Single(b => b.CommandParameter as string == "3"));
            if (shell.CurrentViewModel is ServerSettingsViewModel worldPage)
            {
                var tab = window.GetVisualDescendants().OfType<Button>().Single(b=>b.Command==worldPage.SelectTabCommand && b.CommandParameter as string == "3");
                if(window.GetVisualDescendants().OfType<ComboBox>().FirstOrDefault(c => c.Name == "DetailPicker") is { IsEffectivelyVisible: true } picker)
                {
                    if(Reach(window,picker) == null) throw new InvalidOperationException("Cannot reach compact section picker");
                    picker.SelectedIndex = 3;
                    Render();
                    if (worldPage.SelectedTabIndex != 3 || !worldPage.World.AvailableWorlds.Contains("Garden"))
                        throw new InvalidOperationException("Compact World & Files selection failed.");
                }
                else if (Reach(window,tab) is {} p)
                {
                    window.MouseDown(p, MouseButton.Left); window.MouseUp(p, MouseButton.Left); Render();
                    if (worldPage.SelectedTabIndex != 3 || !worldPage.World.AvailableWorlds.Contains("Garden"))
                        throw new InvalidOperationException("Actual World & Files selection or disposable world inventory failed.");
                }
            }
            CheckRoute<AppSettingsPage>("app-settings", () => shell.NavigateSettingsCommand.Execute(null),
                view => view.GetVisualDescendants().OfType<Button>().Single(b=>b.Content is not string && b.Command == ((AppSettingsViewModel)view.DataContext!).SaveSettingsCommand));
            CheckRoute<RemoteControlPage>("remote", () => shell.NavigateRemoteControlCommand.Execute(null),
                view => view.GetVisualDescendants().OfType<ToggleButton>().First(b=>b.Content as string=="Users & Permissions"));

            void CheckRoute<T>(string route, Action navigate, Func<T, Control> anchor) where T : UserControl
            {
                Console.WriteLine($"OPEN {appearance} {scale}% {route}");
                navigate();
                Console.WriteLine($"NAVIGATED {appearance} {scale}% {route}");
                T? page = null;
                var deadline=DateTime.UtcNow.AddSeconds(6);
                do {
                    Render();
                    page=window.GetVisualDescendants().OfType<T>().FirstOrDefault(p=>p.IsEffectivelyVisible);
                    if(page!=null && page.Bounds.Width>0) break;
                    Thread.Sleep(8);
                } while(DateTime.UtcNow<deadline);
                if(page==null) throw new InvalidOperationException($"No live view for {route}.");
                var scrollers=page.GetVisualDescendants().OfType<ScrollViewer>().ToList();
                var outer=window.FindControl<ScrollViewer>("ZoomViewport");
                if(outer!=null)outer.Offset=default;
                foreach(var scroller in scrollers) scroller.Offset=default;
                Render();
                if(dir!=null)
                {
                    using var frame=window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame");
                    frame.Save(Path.Combine(dir,$"{route}-{appearance.ToString().ToLowerInvariant()}-{scale}.png"));
                }
                Console.WriteLine($"FRAME {appearance} {scale}% {route}");
                UiControlGeometry.Check(window,page,route,appearance.ToString(),scale,dir);
                var representative=anchor(page);
                var point=Reach(window,representative);
                var all=page.GetVisualDescendants().OfType<Control>().Where(c=>c.IsEffectivelyVisible && c.IsEffectivelyEnabled &&
                    c.Focusable && c.Bounds.Width>4 && c.Bounds.Height>4 && c is Button or ComboBox or TextBox or Slider).ToList();
                var missed=all.Where(c=>Reach(window,c)==null).Select(Name).Distinct().ToArray();
                results.Add(new(route,appearance.ToString(),scale,Name(representative),point!=null,all.Count,missed));
                Console.WriteLine($"UI {appearance} {scale}% {route}: anchor={(point!=null?"yes":"NO")}; {all.Count} realized, unreached: {string.Join(", ",missed)}");
            }
        }
        if(dir!=null) File.WriteAllText(Path.Combine(dir,only==null?"reachability.json":$"reachability-{only}.json"),JsonSerializer.Serialize(results,new JsonSerializerOptions{WriteIndented=true}));
        if(results.Any(r=>!r.Hit || r.UnreachedControls.Length>0))
            throw new InvalidOperationException("One or more route anchors or realized interactive controls could not be hit after scrolling. See matrix report.");
        Console.WriteLine($"PASS {results.Count} route/theme/zoom cases: primary controls and all enumerated realized controls reachable by pointer after scrolling.");
    }
    private static string Name(Control control) => AutomationProperties.GetName(control) ?? control.Name ??
        (control as ContentControl)?.Content as string ?? (control as TextBox)?.Watermark ??
        control.GetVisualDescendants().OfType<TextBlock>().Select(t=>t.Text).FirstOrDefault(t=>!string.IsNullOrWhiteSpace(t)) ?? control.GetType().Name;
    internal static Point? Reach(Window window,Control control)
    {
        control.BringIntoView(); Render();
        if (Hit() is {} immediate) return immediate;
        // Nested presenters may initially reveal only the inner panel. Also exercise scrolling
        // the actual ancestor viewport, rather than counting an offscreen layout rectangle.
        foreach(var scroller in control.GetVisualAncestors().OfType<ScrollViewer>())
        {
            var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), scroller);
            if (center is not {} c || scroller.Viewport.Width <= 0 || scroller.Viewport.Height <= 0) continue;
            var x = scroller.Offset.X; var y = scroller.Offset.Y;
            if(c.X<2 || c.X>scroller.Viewport.Width-2) x+=c.X-scroller.Viewport.Width/2;
            if(c.Y<2 || c.Y>scroller.Viewport.Height-2) y+=c.Y-scroller.Viewport.Height/2;
            scroller.Offset = new Vector(Math.Clamp(x,0,Math.Max(0,scroller.Extent.Width-scroller.Viewport.Width)),
                                         Math.Clamp(y,0,Math.Max(0,scroller.Extent.Height-scroller.Viewport.Height)));
            Render();
            if(Hit() is {} afterScroll) return afterScroll;
        }
        Console.WriteLine($"MISSED {Name(control)} local={control.Bounds} global={control.TranslatePoint(new Point(control.Bounds.Width/2,control.Bounds.Height/2),window)}; scrolls={string.Join(" | ", control.GetVisualAncestors().OfType<ScrollViewer>().Select(s => $"{s.Name} vp={s.Viewport} ext={s.Extent} offset={s.Offset}"))}");
        return null;
        Point? Hit()
        {
            foreach(var y in new[]{.5,.2,.8}) foreach(var x in new[]{.5,.2,.8})
            {
                var point=control.TranslatePoint(new Point(control.Bounds.Width*x,control.Bounds.Height*y),window);
                if(point is {} p && p.X>=0 && p.Y>=0 && p.X<window.ClientSize.Width && p.Y<window.ClientSize.Height &&
                    window.InputHitTest(p) is Visual hit && (hit==control || hit.GetVisualAncestors().Contains(control))) return point;
            }
            return null;
        }
    }
    private static void Render()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }
}
