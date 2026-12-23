using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Microsoft.Extensions.DependencyInjection;
using PocketMC.Core.Models;
using PocketMC.Core.Services;

namespace PocketMC.App.Views;

/// <summary>Use app zoom for PocketMC dialogs, without modifying native file pickers or system DPI.</summary>
internal static class DialogViewport
{
    private static IDisposable? _subscription;

    public static void Install() =>
        _subscription ??= Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => Apply(window));

    private static void Apply(Window window)
    {
        if (window is MainWindow or SplashWindow || window.GetType().Assembly != typeof(MainWindow).Assembly ||
            window.Content is not Control content || content is ScrollViewer { Tag: nameof(DialogViewport) }) return;

        var configured = App.Services?.GetService<ISettingsService>()?.Settings.UiScaling ?? 100;
        var factor = UiScalePreference.Normalize(configured) / 100d;
        var screen = window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary;
        var work = screen is null ? new Size(1160, 760) : screen.WorkingArea.Size.ToSize(screen.Scaling);
        // Allow for native title bar and panel; the remaining window must fit on the active monitor.
        double availableWidth = Math.Max(120, work.Width - 20), availableHeight = Math.Max(100, work.Height - 52);
        static double Extent(double explicitSize, double client, double desired, double fallback) =>
            double.IsFinite(explicitSize) && explicitSize > 0 ? explicitSize :
            client > 0 ? client : desired > 0 && double.IsFinite(desired) ? desired : fallback;
        var w = Extent(window.Width, window.ClientSize.Width, content.DesiredSize.Width, 480);
        var h = Extent(window.Height, window.ClientSize.Height, content.DesiredSize.Height, 320);
        if (factor == 1 && w <= availableWidth && h <= availableHeight) return;

        var target = new Size(Math.Min(w * factor, availableWidth), Math.Min(h * factor, availableHeight));
        window.MinWidth = Math.Min(window.MinWidth, target.Width);
        window.MinHeight = Math.Min(window.MinHeight, target.Height);
        window.SizeToContent = SizeToContent.Manual;
        window.Width = target.Width; window.Height = target.Height;
        window.Content = null;
        var body = new Grid { MinWidth = w, MinHeight = h, Width = w, Height = h };
        body.Children.Add(content);
        var zoom = new LayoutTransformControl { LayoutTransform = new ScaleTransform(factor, factor), Child = body };
        var viewport = new ScrollViewer
        {
            Tag = nameof(DialogViewport), Content = zoom,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        viewport.SizeChanged += (_, change) =>
        {
            if (change.NewSize.Width > 0 && change.NewSize.Height > 0)
            {
                body.Width = Math.Max(w, Math.Floor(change.NewSize.Width / factor));
                body.Height = Math.Max(h, Math.Floor(change.NewSize.Height / factor));
            }
        };
        window.Content = viewport;
    }
}
