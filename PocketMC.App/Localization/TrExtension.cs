using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;

namespace PocketMC.App.Localization;

/// <summary>Markup binding for displayed text, e.g. Text="{loc:Tr 'New Server'}".
/// The source stays English and the explicit model keeps bindings independent of the view's DataContext.</summary>
public sealed class TrExtension
{
    private readonly string _source;
    public TrExtension(string source) => _source = source;
    public Binding ProvideValue(IServiceProvider _) => new(nameof(LocalizationService.Version))
    {
        Source = LocalizationService.Instance,
        Mode = BindingMode.OneWay,
        Converter = TranslateConverter.Instance,
        ConverterParameter = _source,
        FallbackValue = _source
    };

    private sealed class TranslateConverter : IValueConverter
    {
        public static readonly TranslateConverter Instance = new();
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
            => LocalizationService.Instance.Get(parameter as string ?? string.Empty);
        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}
