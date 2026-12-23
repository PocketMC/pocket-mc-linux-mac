using Avalonia.Controls;

namespace PocketMC.App.Views;

public partial class RemoteControlPage : UserControl
{
    public RemoteControlPage()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            if (DataContext is PocketMC.App.ViewModels.RemoteControlViewModel vm)
                await vm.RefreshInstanceChoicesAsync();
        };
    }
}
