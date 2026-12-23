using Avalonia;
using Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using PocketMC.Core.Services;

namespace PocketMC.App.Views;

public partial class MainWindow
{
    private bool _restoredGeometry;
    private Size _lastNormalSize;

    public static Size FitWindowSize(double? width, double? height, Size fallback, Size workingArea)
    {
        var widthLimit = double.IsFinite(workingArea.Width) && workingArea.Width > 0 ? workingArea.Width : 1160;
        var heightLimit = double.IsFinite(workingArea.Height) && workingArea.Height > 0 ? workingArea.Height : 760;
        var w = width.HasValue && double.IsFinite(width.Value) && width.Value > 0 ? width.Value : fallback.Width;
        var h = height.HasValue && double.IsFinite(height.Value) && height.Value > 0 ? height.Value : fallback.Height;
        if (!double.IsFinite(w) || w <= 0) w = 1160;
        if (!double.IsFinite(h) || h <= 0) h = 760;
        return new Size(Math.Clamp(w, Math.Min(1024, widthLimit), widthLimit),
                        Math.Clamp(h, Math.Min(680, heightLimit), heightLimit));
    }

    private void RestoreShellGeometry()
    {
        if (_restoredGeometry) return; // Do not override a restore from the tray.
        _restoredGeometry = true;
        var config = App.Services?.GetService<ISettingsService>()?.Settings;
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        var area = screen is null ? new Size(1160, 760) : screen.WorkingArea.Size.ToSize(screen.Scaling);
        MinWidth = Math.Min(1024, Math.Max(1, area.Width));
        MinHeight = Math.Min(680, Math.Max(1, area.Height));
        _lastNormalSize = FitWindowSize(config?.WindowWidth, config?.WindowHeight, new Size(Width, Height), area);
        Width = _lastNormalSize.Width;
        Height = _lastNormalSize.Height;
        if (config?.IsWindowMaximized == true && WindowState != WindowState.Minimized)
            WindowState = WindowState.Maximized;
    }

    private void SaveShellGeometry()
    {
        if (!_restoredGeometry || App.Services?.GetService<ISettingsService>() is not { } settings) return;
        var config = settings.Settings;
        var normal = WindowState == WindowState.Normal && ClientSize.Width > 0 && ClientSize.Height > 0
            ? ClientSize : _lastNormalSize;
        if (normal.Width > 0 && normal.Height > 0 && double.IsFinite(normal.Width) && double.IsFinite(normal.Height))
        {
            config.WindowWidth = normal.Width;
            config.WindowHeight = normal.Height;
        }
        if (WindowState != WindowState.Minimized) config.IsWindowMaximized = WindowState == WindowState.Maximized;
        try { settings.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A read-only/disconnected profile must not prevent exiting.
            System.Diagnostics.Trace.TraceWarning("Could not persist the PocketMC window size: {0}", ex.GetType().Name);
        }
    }
}
