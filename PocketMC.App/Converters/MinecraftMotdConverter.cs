using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace PocketMC.App.Converters
{
    public class MinecraftMotdConverter : IValueConverter
    {
        private static readonly Dictionary<char, IBrush> ColorMap = new()
        {
            { '0', new SolidColorBrush(Color.FromRgb(0, 0, 0)) },
            { '1', new SolidColorBrush(Color.FromRgb(0, 0, 170)) },
            { '2', new SolidColorBrush(Color.FromRgb(0, 170, 0)) },
            { '3', new SolidColorBrush(Color.FromRgb(0, 170, 170)) },
            { '4', new SolidColorBrush(Color.FromRgb(170, 0, 0)) },
            { '5', new SolidColorBrush(Color.FromRgb(170, 0, 170)) },
            { '6', new SolidColorBrush(Color.FromRgb(255, 170, 0)) },
            { '7', new SolidColorBrush(Color.FromRgb(170, 170, 170)) },
            { '8', new SolidColorBrush(Color.FromRgb(85, 85, 85)) },
            { '9', new SolidColorBrush(Color.FromRgb(85, 85, 255)) },
            { 'a', new SolidColorBrush(Color.FromRgb(85, 255, 85)) },
            { 'b', new SolidColorBrush(Color.FromRgb(85, 255, 255)) },
            { 'c', new SolidColorBrush(Color.FromRgb(255, 85, 85)) },
            { 'd', new SolidColorBrush(Color.FromRgb(255, 85, 255)) },
            { 'e', new SolidColorBrush(Color.FromRgb(255, 255, 85)) },
            { 'f', new SolidColorBrush(Color.FromRgb(255, 255, 255)) }
        };

        private static readonly IBrush DefaultBrush = new SolidColorBrush(Color.FromRgb(170, 170, 170));

        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            var text = value as string;
            var textBlock = new TextBlock { TextWrapping = TextWrapping.Wrap };

            if (string.IsNullOrWhiteSpace(text))
            {
                textBlock.Text = "A Minecraft Server";
                textBlock.Foreground = DefaultBrush;
                return textBlock;
            }

            text = text.Trim();

            // Detect JSON MOTD format
            if (text.StartsWith("{") || text.StartsWith("["))
            {
                try
                {
                    using var doc = JsonDocument.Parse(text);
                    ParseJsonMotd(doc.RootElement, textBlock);
                    return textBlock;
                }
                catch (JsonException)
                {
                    // Fall back to legacy parsing
                }
            }

            // Normalise prefixes to §
            text = text.Replace("\\u00A7", "§");
            text = text.Replace("\\n", "\n");

            ParseLegacyMotd(text, textBlock);
            return textBlock;
        }

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }

        private static void ParseLegacyMotd(string text, TextBlock textBlock)
        {
            IBrush currentBrush = DefaultBrush;
            bool isBold = false;
            bool isItalic = false;
            bool isUnderline = false;
            bool isStrikethrough = false;

            int i = 0;
            while (i < text.Length)
            {
                if (IsCode(text, i))
                {
                    char code = char.ToLowerInvariant(text[i + 1]);
                    i += 2;

                    if (ColorMap.TryGetValue(code, out var brush))
                    {
                        currentBrush = brush;
                        isBold = false;
                        isItalic = false;
                        isUnderline = false;
                        isStrikethrough = false;
                    }
                    else
                    {
                        switch (code)
                        {
                            case 'l': isBold = true; break;
                            case 'o': isItalic = true; break;
                            case 'n': isUnderline = true; break;
                            case 'm': isStrikethrough = true; break;
                            case 'r':
                                currentBrush = DefaultBrush;
                                isBold = false;
                                isItalic = false;
                                isUnderline = false;
                                isStrikethrough = false;
                                break;
                        }
                    }
                }
                else
                {
                    // Consume at least one character. A trailing or unknown marker is ordinary
                    // text, including the in-progress "&" while someone edits the preview.
                    int start = i++;
                    while (i < text.Length && !IsCode(text, i)) i++;
                    string chunk = text[start..i];

                    if (!string.IsNullOrEmpty(chunk))
                    {
                        var run = new Run(chunk)
                        {
                            Foreground = currentBrush,
                            FontWeight = isBold ? FontWeight.Bold : FontWeight.Normal,
                            FontStyle = isItalic ? FontStyle.Italic : FontStyle.Normal
                        };

                        if (isUnderline && isStrikethrough)
                        {
                            run.TextDecorations = BothDecorations;
                        }
                        else if (isUnderline)
                        {
                            run.TextDecorations = TextDecorations.Underline;
                        }
                        else if (isStrikethrough)
                        {
                            run.TextDecorations = TextDecorations.Strikethrough;
                        }

                        textBlock.Inlines ??= new InlineCollection();
                        textBlock.Inlines.Add(run);
                    }
                }
            }
        }

        private static bool IsCode(string text, int index) =>
            index + 1 < text.Length && text[index] is '§' or '&' &&
            "0123456789abcdefklmnor".Contains(char.ToLowerInvariant(text[index + 1]));

        private static readonly TextDecorationCollection BothDecorations =
            new() { TextDecorations.Underline[0], TextDecorations.Strikethrough[0] };

        private static readonly Dictionary<string, char> NamedColors = new(StringComparer.OrdinalIgnoreCase)
        {
            ["black"]='0', ["dark_blue"]='1', ["dark_green"]='2', ["dark_aqua"]='3',
            ["dark_red"]='4', ["dark_purple"]='5', ["gold"]='6', ["gray"]='7',
            ["dark_gray"]='8', ["blue"]='9', ["green"]='a', ["aqua"]='b',
            ["red"]='c', ["light_purple"]='d', ["yellow"]='e', ["white"]='f'
        };

        private readonly record struct MotdStyle(IBrush Brush, bool Bold, bool Italic, bool Underline, bool Strike);
        private static void ParseJsonMotd(JsonElement node, TextBlock target) =>
            ParseJsonMotd(node, target, new MotdStyle(DefaultBrush, false, false, false, false));

        private static void ParseJsonMotd(JsonElement node, TextBlock target, MotdStyle style)
        {
            if (node.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in node.EnumerateArray()) ParseJsonMotd(child, target, style);
                return;
            }
            string? text;
            if (node.ValueKind == JsonValueKind.String) text = node.GetString();
            else if (node.ValueKind == JsonValueKind.Object)
            {
                if (node.TryGetProperty("color", out var color) && color.ValueKind == JsonValueKind.String &&
                    color.GetString() is { } name)
                {
                    if (NamedColors.TryGetValue(name, out var code)) style = style with { Brush = ColorMap[code] };
                    else if (name.StartsWith("#") && Color.TryParse(name, out var rgb))
                        style = style with { Brush = new SolidColorBrush(rgb) };
                }
                static bool Flag(JsonElement node, string name, bool inherited) =>
                    node.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? value.GetBoolean() : inherited;
                style = style with { Bold = Flag(node, "bold", style.Bold), Italic = Flag(node, "italic", style.Italic),
                    Underline = Flag(node, "underlined", style.Underline), Strike = Flag(node, "strikethrough", style.Strike) };
                text = node.TryGetProperty("text", out var span) && span.ValueKind == JsonValueKind.String ? span.GetString() : null;
            }
            else return;

            if (!string.IsNullOrEmpty(text))
            {
                var run = new Run(text) { Foreground = style.Brush,
                    FontWeight = style.Bold ? FontWeight.Bold : FontWeight.Normal, FontStyle = style.Italic ? FontStyle.Italic : FontStyle.Normal };
                if (style.Underline && style.Strike) run.TextDecorations = BothDecorations;
                else if (style.Underline) run.TextDecorations = TextDecorations.Underline;
                else if (style.Strike) run.TextDecorations = TextDecorations.Strikethrough;
                target.Inlines ??= new InlineCollection();
                target.Inlines.Add(run);
            }
            if (node.ValueKind == JsonValueKind.Object && node.TryGetProperty("extra", out var extra) && extra.ValueKind == JsonValueKind.Array)
                ParseJsonMotd(extra, target, style);
        }
    }
}
