using System;
using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using PocketMC.Core.Models;
using PocketMC.Core.Services;

namespace PocketMC.App.Services;

public sealed class AccentColorService : IDisposable
{
    public const string AutomaticMode = "Automatic";
    public const string CustomMode = "Custom";
    public const string DefaultCustomAccentColor = "#008B00";

    private static readonly Color FallbackSystemAccent = Color.FromRgb(0x00, 0x8B, 0x00);
    private readonly ISettingsService? _settingsService;

    public event Action<Color>? AccentChanged;
    public static event Action<Color>? GlobalAccentChanged;

    public AccentColorService(ISettingsService? settingsService = null)
    {
        _settingsService = settingsService;
    }

    private IPlatformSettings? _platform;
    public void ObservePlatform(IPlatformSettings? platform)
    {
        if (ReferenceEquals(_platform, platform)) return;
        if (_platform != null) _platform.ColorValuesChanged -= PlatformColorsChanged;
        _platform = platform;
        if (_platform != null) _platform.ColorValuesChanged += PlatformColorsChanged;
    }

    private void PlatformColorsChanged(object? sender, PlatformColorValues _)
    {
        // Keep a manually picked accent when system preferences change. Read the
        // latest value on the UI dispatcher instead of applying a stale event.
        void Update()
        {
            if (ReferenceEquals(sender, _platform) && !IsCustomMode(_settingsService?.Settings.AccentColorMode))
                ApplySystemAccent();
        }
        if (Dispatcher.UIThread.CheckAccess()) Update(); else Dispatcher.UIThread.Post(Update);
    }

    public void Dispose() => ObservePlatform(null);

    public void ApplyCurrentAccent()
    {
        var settings = _settingsService?.Settings;
        if (settings != null && IsCustomMode(settings.AccentColorMode) &&
            TryParseHexColor(settings.CustomAccentColor, out Color customColor, out _))
        {
            ApplyCustomAccent(customColor);
            return;
        }

        ApplySystemAccent();
    }

    public void ApplyCustomAccent(Color color)
    {
        ApplyAccentToApplication(color);
        NotifyAccentChanged(color);
    }

    public void ApplySystemAccent()
    {
        Color systemColor = GetSystemAccentColor();
        ApplyAccentToApplication(systemColor);
        NotifyAccentChanged(systemColor);
    }

    public void ReassertAccent()
    {
        var settings = _settingsService?.Settings;
        if (settings != null && IsCustomMode(settings.AccentColorMode) &&
            TryParseHexColor(settings.CustomAccentColor, out Color customColor, out _))
        {
            ApplyAccentToApplication(customColor);
            return;
        }

        Color systemColor = GetSystemAccentColor();
        ApplyAccentToApplication(systemColor);
    }

    public Color GetCurrentAccentColor()
    {
        var settings = _settingsService?.Settings;
        if (settings != null && IsCustomMode(settings.AccentColorMode) &&
            TryParseHexColor(settings.CustomAccentColor, out Color customColor, out _))
        {
            return customColor;
        }

        return GetSystemAccentColor();
    }

    public static bool IsCustomMode(string? mode) =>
        string.Equals(mode, CustomMode, StringComparison.OrdinalIgnoreCase);

    public static bool TryParseHexColor(string? value, out Color color, out string normalizedHex)
    {
        color = default;
        normalizedHex = string.Empty;

        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string cleaned = value.Trim();
        if (cleaned.StartsWith("#", StringComparison.Ordinal))
        {
            cleaned = cleaned.Substring(1);
        }

        if (cleaned.Length == 6)
        {
            if (uint.TryParse(cleaned, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
            {
                byte r = (byte)((rgb >> 16) & 0xFF);
                byte g = (byte)((rgb >> 8) & 0xFF);
                byte b = (byte)(rgb & 0xFF);
                color = Color.FromArgb(0xFF, r, g, b);
                normalizedHex = $"#{r:X2}{g:X2}{b:X2}";
                return true;
            }
        }
        else if (cleaned.Length == 8)
        {
            if (uint.TryParse(cleaned, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint argb))
            {
                byte a = (byte)((argb >> 24) & 0xFF);
                byte r = (byte)((argb >> 16) & 0xFF);
                byte g = (byte)((argb >> 8) & 0xFF);
                byte b = (byte)(argb & 0xFF);
                color = Color.FromArgb(a, r, g, b);
                normalizedHex = $"#{r:X2}{g:X2}{b:X2}";
                return true;
            }
        }

        return false;
    }

    public static Color Lighten(Color color, float factor)
    {
        factor = Math.Clamp(factor, 0f, 1f);
        byte r = (byte)Math.Clamp(color.R + (255 - color.R) * factor, 0, 255);
        byte g = (byte)Math.Clamp(color.G + (255 - color.G) * factor, 0, 255);
        byte b = (byte)Math.Clamp(color.B + (255 - color.B) * factor, 0, 255);
        return Color.FromArgb(color.A, r, g, b);
    }

    public static Color Darken(Color color, float factor)
    {
        factor = Math.Clamp(factor, 0f, 1f);
        byte r = (byte)Math.Clamp(color.R * (1f - factor), 0, 255);
        byte g = (byte)Math.Clamp(color.G * (1f - factor), 0, 255);
        byte b = (byte)Math.Clamp(color.B * (1f - factor), 0, 255);
        return Color.FromArgb(color.A, r, g, b);
    }

    private Color GetSystemAccentColor()
    {
        // SystemAccentColor is also written to Resources for the UI. Reading
        // that resource here would return our previous accent, not the OS value.
        return (_platform ?? Application.Current?.PlatformSettings)?.GetColorValues().AccentColor1
               ?? FallbackSystemAccent;
    }

    private void ApplyAccentToApplication(Color color)
    {
        if (Application.Current == null)
        {
            return;
        }

        ApplyAccentToResources(Application.Current.Resources, color);
    }

    public static void ApplyAccentToResources(Avalonia.Controls.IResourceDictionary resources, Color color)
    {
        if (resources == null)
        {
            return;
        }

        ApplyAccentEntries(resources, color, isDarkTheme: true);

        foreach (var entry in resources.ThemeDictionaries)
        {
            if (entry.Value is Avalonia.Controls.IResourceDictionary themeDict)
            {
                bool isDark = entry.Key == Avalonia.Styling.ThemeVariant.Dark ||
                              string.Equals(entry.Key?.ToString(), "Dark", StringComparison.OrdinalIgnoreCase);
                ApplyAccentEntries(themeDict, color, isDark);
            }
        }
    }

    private static void ApplyAccentEntries(Avalonia.Controls.IResourceDictionary target, Color color, bool isDarkTheme)
    {
        var light1 = Lighten(color, 0.15f);
        var light2 = Lighten(color, 0.30f);
        var light3 = Lighten(color, 0.45f);
        var dark1 = Darken(color, 0.15f);
        var dark2 = Darken(color, 0.30f);
        var dark3 = Darken(color, 0.45f);
        var contrastText = GetContrastingForegroundColor(color);
        var hoverColor = isDarkTheme ? light1 : dark1;
        var pressedColor = isDarkTheme ? dark1 : dark2;
        var textColor = isDarkTheme ? Lighten(color, 0.25f) : Darken(color, 0.20f);

        target["SystemAccentColor"] = color;
        target["SystemAccentColorLight1"] = light1;
        target["SystemAccentColorLight2"] = light2;
        target["SystemAccentColorLight3"] = light3;
        target["SystemAccentColorDark1"] = dark1;
        target["SystemAccentColorDark2"] = dark2;
        target["SystemAccentColorDark3"] = dark3;

        target["AccentBrush"] = new SolidColorBrush(color);
        target["AccentColorBrush"] = new SolidColorBrush(color);
        target["AccentPrimaryBrush"] = new SolidColorBrush(color);
        target["AccentFillColorDefaultBrush"] = new SolidColorBrush(color);
        target["AccentFillColorSecondaryBrush"] = new SolidColorBrush(hoverColor);
        target["AccentFillColorTertiaryBrush"] = new SolidColorBrush(pressedColor);
        target["AccentTextFillColorPrimaryBrush"] = new SolidColorBrush(textColor);
        target["TextOnAccentFillColorPrimaryBrush"] = new SolidColorBrush(contrastText);
        target["TextOnAccentFillColorSecondaryBrush"] = new SolidColorBrush(Color.FromArgb(0xB3, contrastText.R, contrastText.G, contrastText.B));
    }

    public static Color GetContrastingForegroundColor(Color background)
    {
        double luminance = (0.2126 * background.R + 0.7152 * background.G + 0.0722 * background.B) / 255.0;
        return luminance > 0.52 ? Colors.Black : Colors.White;
    }

    private void NotifyAccentChanged(Color color)
    {
        AccentChanged?.Invoke(color);
        GlobalAccentChanged?.Invoke(color);
    }
}
