using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PocketMC.App.ViewModels;

namespace PocketMC.App.Views
{
    public partial class DashboardView : UserControl
    {
        public DashboardView()
        {
            InitializeComponent();
        }

        private void ToggleHidden_OnClick(object? sender, RoutedEventArgs e)
        {
            // Flyouts have their own popup tree: don't look up a dashboard ancestor there.
            if (sender is MenuItem { DataContext: InstanceCardViewModel card } &&
                DataContext is DashboardViewModel vm && vm.ToggleHiddenCommand.CanExecute(card))
                vm.ToggleHiddenCommand.Execute(card);
        }

        private void InstanceCard_OnKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Handled || !ReferenceEquals(e.Source, sender) || (e.Key != Key.Enter && e.Key != Key.Space))
            {
                return;
            }

            if (sender is Control control &&
                control.DataContext is InstanceCardViewModel card &&
                DataContext is DashboardViewModel vm)
            {
                if (card.IsRunning)
                {
                    vm.OpenConsoleCommand.Execute(card);
                }
                else
                {
                    vm.StartServerCommand.Execute(card);
                }
                e.Handled = true;
            }
        }
    }
}
