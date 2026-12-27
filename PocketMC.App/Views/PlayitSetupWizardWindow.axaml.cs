using Avalonia.Controls;
using PocketMC.App.ViewModels;

namespace PocketMC.App.Views;

public partial class PlayitSetupWizardWindow : Window
{
    public PlayitSetupWizardWindow()
    {
        InitializeComponent();
        Closing += (_, args) =>
        {
            if (DataContext is PlayitSetupWizardViewModel { IsConnecting: true } vm)
            {
                args.Cancel = true;
                vm.CancelSubmission();
            }
        };
        DataContextChanged += (sender, args) =>
        {
            if (DataContext is PlayitSetupWizardViewModel vm)
            {
                vm.RequestClose += () => Close();
            }
        };
    }
}
