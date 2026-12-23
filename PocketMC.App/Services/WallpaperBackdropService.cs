using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using PocketMC.Core.Services;
using PocketMC.Platform.Appearance;
using Avalonia.Threading;
using SkiaSharp;

namespace PocketMC.App.Services;

public sealed class WallpaperBackdropService : IDisposable
{
    private const string DefaultWallpaperAssetUri = "avares://PocketMC.App/Assets/default_wallpaper.png";
    private readonly ISettingsService? _settingsService;

    private Bitmap? _cachedBlurredBitmap;
    private readonly DesktopWallpaper _desktop;
    private string? _cachedKey;
    private CancellationTokenSource? _pending;
    private int _revision;

    public WallpaperBackdropService(ISettingsService? settingsService = null, DesktopWallpaper? desktop = null)
    {
        _settingsService = settingsService;
        _desktop = desktop ?? new DesktopWallpaper();
    }

    public static SolidColorBrush CreateTintBrush(double opacity)
    {
        byte alpha = (byte)Math.Clamp((int)Math.Round(opacity * 255.0), 0, 255);
        return new SolidColorBrush(Color.FromArgb(alpha, 0x18, 0x18, 0x18));
    }

    public async Task<bool> ApplyAsync(Image? wallpaperImage, Border? tintOverlay, double blurRadius = 80.0,
        double tintOpacity = 0.72, string? customPath = null, bool preferDark = false)
    {
        if (wallpaperImage == null) return false;
        var previous = _pending;
        var pending = new CancellationTokenSource();
        _pending = pending;
        int revision = ++_revision;
        previous?.Cancel();
        var token = pending.Token;
        var previousKey = _cachedKey;
        string? selected = customPath ?? _settingsService?.Settings.CustomBackgroundImagePath;
        var radius = double.IsFinite(blurRadius) ? Math.Clamp(blurRadius, 0, 160) : 80;
        try
        {
            var work = await Task.Run(async () =>
            {
                string? path = DesktopWallpaper.LocalFile(selected);
                if (path == null && string.IsNullOrWhiteSpace(selected))
                {
                    try { path = await _desktop.DiscoverAsync(preferDark, token); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                string key = WallpaperKey(path, radius);
                if (previousKey == key) return (key, bytes: (byte[]?)null, reuse: true);
                token.ThrowIfCancellationRequested();
                var bytes = GenerateBlurredImageBytes(path, radius);
                if (bytes == null && path != null) bytes = GenerateBlurredImageBytes(null, radius);
                token.ThrowIfCancellationRequested();
                return (key, bytes, reuse: false);
            }, token);
            return await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (revision != _revision || token.IsCancellationRequested) return false;
                if (!work.reuse)
                {
                    using var stream = work.bytes is null ? null : new MemoryStream(work.bytes);
                    var fresh = stream == null ? null : new Bitmap(stream);
                    var old = _cachedBlurredBitmap;
                    _cachedBlurredBitmap = fresh;
                    _cachedKey = fresh == null ? null : work.key;
                    wallpaperImage.Source = fresh;
                    old?.Dispose();
                }
                wallpaperImage.Source = _cachedBlurredBitmap;
                wallpaperImage.Stretch = Stretch.UniformToFill;
                wallpaperImage.IsVisible = _cachedBlurredBitmap != null;
                if (tintOverlay != null)
                {
                    tintOverlay.Background = CreateTintBrush(tintOpacity);
                    tintOverlay.IsVisible = wallpaperImage.IsVisible;
                }
                return wallpaperImage.IsVisible;
            });
        }
        catch (OperationCanceledException) { return false; }
        finally
        {
            if (ReferenceEquals(_pending, pending)) _pending = null;
            pending.Dispose();
        }
    }

    public static string WallpaperKey(string? path, double radius)
    {
        if (path != null)
        {
            try
            {
                var file = new FileInfo(path);
                if (file.Exists) return $"{path}|{file.LastWriteTimeUtc.Ticks}|{file.Length}|{radius:R}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return $"bundled|{radius:R}";
    }

    public void Detach(Image? wallpaperImage, Border? tintOverlay)
    {
        ++_revision;
        _pending?.Cancel();
        if (wallpaperImage != null)
        {
            wallpaperImage.IsVisible = false;
            wallpaperImage.Source = null;
        }

        if (tintOverlay != null)
        {
            tintOverlay.IsVisible = false;
        }
    }

    public static Bitmap? GenerateBlurredBitmap(string? path, double blurRadius, int maxDimension = 1920)
    {
        byte[]? bytes = GenerateBlurredImageBytes(path, blurRadius, maxDimension);
        if (bytes == null || bytes.Length == 0)
        {
            return null;
        }

        using var ms = new MemoryStream(bytes);
        return new Bitmap(ms);
    }

    public static byte[]? GenerateBlurredImageBytes(string? path, double blurRadius, int maxDimension = 1920)
    {
        using var stream = OpenWallpaperStream(path);
        if (stream == null)
        {
            return null;
        }

        using var codec = SKCodec.Create(stream);
        if (codec == null || codec.Info.Width < 1 || codec.Info.Height < 1 ||
            (long)codec.Info.Width * codec.Info.Height > 48_000_000) return null;
        maxDimension = Math.Clamp(maxDimension, 1, 2048);
        float desired = Math.Min(1f, maxDimension / (float)Math.Max(codec.Info.Width, codec.Info.Height));
        var sampled = codec.GetScaledDimensions(desired);
        using var originalSkia = SKBitmap.Decode(codec, new SKImageInfo(sampled.Width, sampled.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (originalSkia == null)
        {
            return null;
        }

        int targetWidth = originalSkia.Width;
        int targetHeight = originalSkia.Height;

        if (targetWidth > maxDimension || targetHeight > maxDimension)
        {
            float scale = Math.Min((float)maxDimension / targetWidth, (float)maxDimension / targetHeight);
            targetWidth = Math.Max(1, (int)(targetWidth * scale));
            targetHeight = Math.Max(1, (int)(targetHeight * scale));
        }

        using var scaledBitmap = originalSkia.Resize(new SKImageInfo(targetWidth, targetHeight), SKFilterQuality.Medium);
        if (scaledBitmap == null)
        {
            return null;
        }

        using var blurredBitmap = new SKBitmap(targetWidth, targetHeight, scaledBitmap.ColorType, scaledBitmap.AlphaType);
        using (var canvas = new SKCanvas(blurredBitmap))
        {
            canvas.Clear(SKColors.Transparent);
            float sigma = (float)Math.Clamp(blurRadius / 2.0, 0, 80);
            using var filter = sigma > 0 ? SKImageFilter.CreateBlur(sigma, sigma) : null;
            using var paint = new SKPaint
            {
                ImageFilter = filter,
                IsAntialias = true
            };
            canvas.DrawBitmap(scaledBitmap, 0, 0, paint);
        }

        using var image = SKImage.FromBitmap(blurredBitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 90);
        return data.ToArray();
    }

    private static Stream? OpenWallpaperStream(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            try
            {
                var file = new FileInfo(path);
                if (file.Length > 0 && file.Length <= 64L * 1024 * 1024) return file.OpenRead();
            }
            catch
            {
                // Fall back to default
            }
        }

        try
        {
            var uri = new Uri(DefaultWallpaperAssetUri);
            if (AssetLoader.Exists(uri))
            {
                return AssetLoader.Open(uri);
            }
        }
        catch
        {
            // Ignore asset loading error
        }

        return null;
    }

    public void Dispose()
    {
        ++_revision;
        _pending?.Cancel();
        _cachedBlurredBitmap?.Dispose();
        _cachedBlurredBitmap = null;
    }
}
