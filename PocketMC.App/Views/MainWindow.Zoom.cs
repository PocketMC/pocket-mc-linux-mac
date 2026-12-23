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
        // Keep the same minimum logical canvas as the unzoomed desktop, so nested
        // configuration columns do not collapse into each other at large zoom. An outer
        // scroll bar exposes the remaining area; page-level scrolling still works.
        ZoomBody.Width = Math.Max(1024, Math.Floor(actual.Width / _clientZoom));
        ZoomBody.Height = Math.Max(680, Math.Floor(actual.Height / _clientZoom));
    }
}
