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
            SizeChanged += (_, e) =>
            {
                bool compact = e.NewSize.Width < 720;
                Grid.SetRow(HeaderActions, compact ? 1 : 0);
                Grid.SetColumn(HeaderActions, compact ? 0 : 3);
                Grid.SetColumnSpan(HeaderActions, compact ? 4 : 1);
                HeaderActions.Margin = compact ? new Avalonia.Thickness(0, 8, 0, 0) : default;
            };
        }

        private void InstanceMenu_OnOpening(object? sender, System.EventArgs e)
        {
            // A popup has its own visual root. Keep the clicked card as CommandParameter;
            // resolve its commands from the dashboard that owns the flyout, not its presenter.
            if (sender is not MenuFlyout flyout || DataContext is not DashboardViewModel vm) return;
            foreach (var item in flyout.Items.OfType<MenuItem>())
                item.Command = item.Tag switch
                {
                    nameof(vm.TogglePinCommand) => vm.TogglePinCommand,
                    nameof(vm.ToggleHiddenCommand) => vm.ToggleHiddenCommand,
                    nameof(vm.OpenConsoleCommand) => vm.OpenConsoleCommand,
                    nameof(vm.OpenPlayersCommand) => vm.OpenPlayersCommand,
                    nameof(vm.ExportInstanceCommand) => vm.ExportInstanceCommand,
                    nameof(vm.CopyCrashReportCommand) => vm.CopyCrashReportCommand,
                    nameof(vm.OpenFolderCommand) => vm.OpenFolderCommand,
                    nameof(vm.DeleteInstanceCommand) => vm.DeleteInstanceCommand,
                    _ => null,
                };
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
