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
        _subscription ??= Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) =>
        {
            // Avalonia raises the routed WindowOpenedEvent BEFORE ShowDialog sets Owner.
            // The instance Opened event runs after owner, scaling and client size are established.
            window.Opened += OnOpened;
        });

    private static void OnOpened(object? sender, EventArgs args)
    {
        if (sender is not Window window) return;
        window.Opened -= OnOpened;
        Apply(window);
    }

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
        // A modal centered on a small owner must not expand across a much larger monitor.
        if (window.Owner is Window owner && owner.ClientSize.Width > 0 && owner.ClientSize.Height > 0)
        {
            availableWidth = Math.Min(availableWidth, Math.Max(120, owner.ClientSize.Width - 16));
            availableHeight = Math.Min(availableHeight, Math.Max(100, owner.ClientSize.Height - 44));
        }
        static double Extent(double explicitSize, double client, double desired, double fallback) =>
            double.IsFinite(explicitSize) && explicitSize > 0 ? explicitSize :
            client > 0 ? client : desired > 0 && double.IsFinite(desired) ? desired : fallback;
        var w = Extent(window.Width, window.ClientSize.Width, content.DesiredSize.Width, 480);
        var h = Extent(window.Height, window.ClientSize.Height, content.DesiredSize.Height, 320);
        if (factor == 1 && w <= availableWidth && h <= availableHeight) return;

        var target = new Size(Math.Min(w * factor, availableWidth), Math.Min(h * factor, availableHeight));
        window.MinWidth = Math.Min(window.MinWidth, target.Width);
        window.MinHeight = Math.Min(window.MinHeight, target.Height);
        window.MaxWidth = Math.Max(window.MinWidth, Math.Min(availableWidth, window.MaxWidth * factor));
        window.MaxHeight = Math.Max(window.MinHeight, Math.Min(availableHeight, window.MaxHeight * factor));
        window.SizeToContent = SizeToContent.Manual;
        window.Width = target.Width; window.Height = target.Height;
        window.Content = null;
        // First reflow into the usable monitor height (e.g. backup list keeps its own scrolling).
        // Only use an outer scrollbar below a readable minimum rather than scaling a clipped bitmap.
        var minBodyW = Math.Min(w,360); var minBodyH = Math.Min(h,260);
        var body = new Grid { MinWidth = minBodyW, MinHeight = minBodyH, Width = Math.Max(minBodyW,target.Width/factor), Height = Math.Max(minBodyH,target.Height/factor) };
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
                body.Width = Math.Max(minBodyW, Math.Floor(change.NewSize.Width / factor));
                body.Height = Math.Max(minBodyH, Math.Floor(change.NewSize.Height / factor));
            }
        };
        window.Content = viewport;
    }
}
