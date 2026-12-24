using System;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PocketMC.App.Controls;
using PocketMC.App.ViewModels;

namespace PocketMC.App.Views
{
    public partial class ServerSettingsPage : UserControl
    {
        private ServerSettingsViewModel? _boundVm;

        public ServerSettingsPage()
        {
            InitializeComponent();
            SizeChanged += (_, args) =>
            {
                bool compact = args.NewSize.Width < 720;
                if (compact == DetailPicker.IsVisible) return;
                DetailRail.IsVisible = !compact;
                DetailPicker.IsVisible = compact;
                DetailLayout.ColumnDefinitions[0].Width = new GridLength(compact ? 0 : 230);
                DetailLayout.ColumnDefinitions[1].Width = new GridLength(compact ? 0 : 22);
            };
            DataContextChanged += (_, _) => HookViewModel(DataContext as ServerSettingsViewModel);
        }

        public ServerSettingsPage(ServerSettingsViewModel viewModel) : this()
        {
            DataContext = viewModel;
        }

        private void HookViewModel(ServerSettingsViewModel? vm)
        {
            if (_boundVm != null)
            {
                _boundVm.Summaries.PropertyChanged -= OnSummariesPropertyChanged;
            }

            _boundVm = vm;
            if (_boundVm != null)
            {
                _boundVm.Summaries.PropertyChanged += OnSummariesPropertyChanged;
                UpdateSummaryMarkdown(_boundVm.Summaries.SummaryContent);
            }
        }

        private void OnSummariesPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ViewModels.Settings.SettingsSummariesVM.SummaryContent) && _boundVm != null)
            {
                Dispatcher.UIThread.Post(() => UpdateSummaryMarkdown(_boundVm.Summaries.SummaryContent));
            }
        }

        private void UpdateSummaryMarkdown(string? markdown)
        {
            var host = this.FindControl<ContentControl>("SummaryMarkdownHost");
            if (host == null) return;

            host.Content = string.IsNullOrWhiteSpace(markdown)
                ? new TextBlock { Text = string.Empty }
                : MarkdownRenderer.Render(markdown);
        }

        private void BtnInsertMotdColor_Click(object? sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: string code } && TxtMotdRaw != null)
            {
                string current = TxtMotdRaw.Text ?? string.Empty;
                int caret = Math.Clamp(TxtMotdRaw.CaretIndex, 0, current.Length);
                TxtMotdRaw.Text = current.Insert(caret, code);
                TxtMotdRaw.CaretIndex = caret + code.Length;
                TxtMotdRaw.Focus();
            }
        }
    }
}
