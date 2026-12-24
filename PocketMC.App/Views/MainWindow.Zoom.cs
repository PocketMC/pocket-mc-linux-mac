using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using PocketMC.App.ViewModels;

namespace PocketMC.App.Views;

public partial class MainWindow
{
    private double _clientZoom = 1;

    private void ApplyClientZoom()
    {
        if (ZoomTransform is null || DataContext is not MainWindowViewModel vm) return;
        _clientZoom = vm.UiScalePercent / 100d;
        ZoomTransform.LayoutTransform = new ScaleTransform(_clientZoom, _clientZoom);
        ZoomViewport.Offset = default;
        UpdateClientViewport(ZoomViewport.Bounds.Size);
    }

    private void ZoomViewport_OnSizeChanged(object? sender, SizeChangedEventArgs args)
    {
        UpdateClientViewport(args.NewSize);
        if (_restoredGeometry && WindowState == WindowState.Normal &&
            ClientSize.Width > 0 && ClientSize.Height > 0)
            _lastNormalSize = ClientSize;
    }

    private void UpdateClientViewport(Size actual)
    {
        if (ZoomBody == null || actual.Width <= 0 || actual.Height <= 0) return;
        double logicalWidth = Math.Floor(actual.Width / _clientZoom);
        bool compact = logicalWidth < 720;
        NavigationRail.IsVisible = !compact;
        CompactNavigationButton.IsVisible = compact;
        // Reflow before scrolling. Below the minimum readable size, preserve access
        // to controls with the outer viewport instead of squeezing text to zero.
        ZoomBody.Width = Math.Max(420, logicalWidth);
        ZoomBody.Height = Math.Max(460, Math.Floor(actual.Height / _clientZoom));
    }

    private void CompactMenu_OnOpening(object? sender, EventArgs args)
    {
        // Popup content is hosted in a different visual root.
        if (sender is MenuFlyout menu)
            foreach (var item in menu.Items.OfType<MenuItem>()) item.DataContext = DataContext;
    }
}
