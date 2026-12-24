using Avalonia.Controls;
using Avalonia.Input;
using PocketMC.App.ViewModels;

namespace PocketMC.App.Views.Marketplace;

public partial class PluginBrowserPage : UserControl
{
    public PluginBrowserPage()
    {
        InitializeComponent();
        KeyDown += OnPageKeyDown;
        bool? previousCompact = null;
        SizeChanged += (_, args) =>
        {
            var compact = args.NewSize.Width < 800;
            InstalledPane.MaxHeight = compact ? Math.Clamp(args.NewSize.Height * .25, 100, 180) : double.PositiveInfinity;
            if (previousCompact == compact) return;
            previousCompact = compact;
            Filters.IsExpanded = !compact;
            Grid.SetColumn(InstalledPane, compact ? 0 : 1);
            Grid.SetRow(InstalledPane, compact ? 1 : 0);
            InstalledPane.Width = compact ? double.NaN : 300;
            InstalledPane.Margin = compact ? new Avalonia.Thickness(0, 6, 0, 0) : new Avalonia.Thickness(14, 0, 0, 0);
        };
    }

    private async void OnPageKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            this.FindControl<TextBox>("TxtSearch")?.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.F5 || (e.Key == Key.R && e.KeyModifiers.HasFlag(KeyModifiers.Control)))
        {
            if (DataContext is MarketplaceViewModel vm)
            {
                await vm.SearchCommand.ExecuteAsync(null);
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            var searchBox = this.FindControl<TextBox>("TxtSearch");
            if (searchBox != null && !string.IsNullOrEmpty(searchBox.Text) && DataContext is MarketplaceViewModel vm)
            {
                vm.SearchQuery = string.Empty;
                e.Handled = true;
            }
        }
    }
}
