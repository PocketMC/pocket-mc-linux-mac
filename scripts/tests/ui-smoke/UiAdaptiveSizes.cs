using PocketMC.Infrastructure.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using PocketMC.App.ViewModels;
using PocketMC.App.Views;
using PocketMC.App.Views.Marketplace;
using PocketMC.Core.Services;

// Exercise the live views, not a simulated CSS breakpoint. No providers or accounts are used.
internal static class UiAdaptiveSizes
{
    public static void Run(MainWindow shell, MainWindowViewModel model, ISettingsService settings,
        IServiceProvider services, string? output)
    {
        var originalSize = shell.ClientSize;
        var originalScale = settings.Settings.UiScaling;
        try
        {
            foreach (var (width, height, zoom) in new[] { (480,500,100),(600,600,200),(1280,720,150),(2560,1080,100) })
            {
                shell.Width = width; shell.Height = height;
                settings.Settings.UiScaling = zoom; model.RefreshUiScaling();
                Render();
                if (shell.ClientSize != new Size(width,height))
                    throw new InvalidOperationException($"Cannot resize shell to {width}x{height}: {shell.ClientSize}");

                var compactNav = shell.FindControl<Button>("CompactNavigationButton")!;
                if ((width * 100d / zoom < 720) != compactNav.IsEffectivelyVisible)
                    throw new InvalidOperationException($"Unexpected navigation at {width}x{height}/{zoom}%");
                if (compactNav.IsEffectivelyVisible && UiRoutes.Reach(shell,compactNav) == null)
                    throw new InvalidOperationException("Cannot reach compact navigation");

                var dialog = new DependencyConfirmWindow(new List<ResolvedDependency> {
                    new() { ProjectId="example", ProjectTitle="Fixture", VersionName="1", IsSelected=true }
                });
                var completion = dialog.ShowDialog<bool>(shell);
                Render();
                if (dialog.ClientSize.Width > shell.ClientSize.Width || dialog.ClientSize.Height > shell.ClientSize.Height)
                    throw new InvalidOperationException($"Dependency dialog exceeds {shell.ClientSize}: {dialog.ClientSize}");
                var cancel = dialog.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "Cancel");
                if (UiRoutes.Reach(dialog,cancel)==null) throw new InvalidOperationException("Dialog Cancel unreachable");
                dialog.Close(false);
                if (!completion.IsCompleted) throw new InvalidOperationException("Fixture dialog did not close");
                Console.WriteLine($"SHELL PASS {width}x{height}/{zoom}%: window honored, navigation and modal fit.");
            }

            var catalog = new MarketplacePage { DataContext=services.GetRequiredService<MarketplaceViewModel>() };
            var host = new Window { Width=460, Height=650, Content=catalog };
            host.Show();
            try
            {
                foreach (var width in new[]{460,1280,420})
                {
                    host.Width = width;
                    Render();
                    var picker=catalog.FindControl<ComboBox>("SectionPicker")!;
                    var compact=width<860;
                    if(picker.IsEffectivelyVisible!=compact) throw new InvalidOperationException("Marketplace section layout mismatch");
                    if(compact) picker.SelectedIndex=0;
                    Render();
                    var query=catalog.GetVisualDescendants().OfType<TextBox>().Single(box => box.IsEffectivelyVisible);
                    var search=catalog.GetVisualDescendants().OfType<Button>().Single(b => b.Command==((MarketplaceViewModel)catalog.DataContext).SearchCommand);
                    if(query.Bounds.Width<80 || UiRoutes.Reach(host,query)==null || UiRoutes.Reach(host,search)==null)
                        throw new InvalidOperationException("Marketplace query or submit is clipped");
                    if(output != null) { using var image=host.CaptureRenderedFrame(); image?.Save(Path.Combine(output,$"marketplace-{width}.png")); }
                    var installed=catalog.FindControl<Border>("InstalledPane")!;
                    if(compact)
                    {
                        if(UiRoutes.Reach(host,picker)==null) throw new InvalidOperationException("Catalog switch unreachable");
                        picker.SelectedIndex=1;
                        Render();
                    }
                    if(!installed.IsEffectivelyVisible || installed.Bounds.Width<220)
                        throw new InvalidOperationException("Installed library is missing or clipped");
                    Console.WriteLine($"CATALOG PASS {width}: reachable search input, submit and installed list.");
                }
            }
            finally { host.Close(); }

            foreach (UserControl page in new UserControl[] { new PluginBrowserPage(), new MapBrowserPage() })
            {
                var vm = services.GetRequiredService<MarketplaceViewModel>();
                page.DataContext = vm;
                var browseHost = new Window { Width=460, Height=660, Content=page };
                browseHost.Show();
                try
                {
                    foreach(var width in new[]{460,1280})
                    {
                        browseHost.Width=width; Render();
                        var box=page.FindControl<TextBox>("TxtSearch")!;
                        var filters=page.FindControl<Expander>("Filters")!;
                        var submit=page.GetVisualDescendants().OfType<Button>().Single(b=>b.Command==vm.SearchCommand);
                        if(filters.IsExpanded!=(width>=800) || box.Bounds.Width<90 ||
                            UiRoutes.Reach(browseHost,box)==null || UiRoutes.Reach(browseHost,submit)==null)
                            throw new InvalidOperationException($"{page.GetType().Name}: search or filters clipped at {width}");
                        if(output!=null) { using var image=browseHost.CaptureRenderedFrame(); image?.Save(Path.Combine(output,$"{page.GetType().Name}-{width}.png")); }
                        Console.WriteLine($"BROWSER PASS {page.GetType().Name} at {width}: query, submit, adaptive filters.");
                    }
                }
                finally { browseHost.Close(); }
            }
        }
        finally
        {
            shell.Width = originalSize.Width; shell.Height = originalSize.Height;
            settings.Settings.UiScaling = originalScale; model.RefreshUiScaling(); Render();
        }
    }

    private static void Render()
    {
        for(int i=0; i<3; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    }
}
