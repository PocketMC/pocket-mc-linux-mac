using Avalonia.Controls;

namespace PocketMC.App.Views
{
    public partial class MarketplacePage : UserControl
    {
        public MarketplacePage()
        {
            InitializeComponent();
            SizeChanged += (_, args) => UpdateLayoutMode(args.NewSize.Width);
            SectionPicker.SelectionChanged += (_, _) => UpdatePanes();
        }

        private bool? _compact;

        private void UpdateLayoutMode(double width)
        {
            bool compact = width < 860;
            if (_compact == compact) return;
            _compact = compact;
            Filters.IsExpanded = !compact;
            SectionPicker.IsVisible = compact;
            HeaderStatus.IsVisible = !compact;
            CompactStatus.IsVisible = compact;
            Grid.SetColumn(InstalledPane, compact ? 0 : 1);
            InstalledPane.Width = compact ? double.NaN : 320;
            InstalledPane.Margin = compact ? default : new Avalonia.Thickness(12, 0, 0, 0);
            UpdatePanes();
        }

        private void UpdatePanes()
        {
            CatalogPane.IsVisible = _compact != true || SectionPicker.SelectedIndex != 1;
            InstalledPane.IsVisible = _compact != true || SectionPicker.SelectedIndex == 1;
        }
    }
}
