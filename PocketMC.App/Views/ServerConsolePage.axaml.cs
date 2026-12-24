using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PocketMC.App.Controls;
using PocketMC.App.Services;
using PocketMC.App.ViewModels;

namespace PocketMC.App.Views
{
    public partial class ServerConsolePage : UserControl
    {
        private ServerConsoleViewModel? _boundViewModel;

        public ServerConsolePage()
        {
            InitializeComponent();

            DataContextChanged += (_, _) =>
            {
                if (_boundViewModel != null)
                {
                    _boundViewModel.LogLines.CollectionChanged -= OnLogLinesChanged;
                    _boundViewModel.PropertyChanged -= OnViewModelPropertyChanged;
                }

                _boundViewModel = DataContext as ServerConsoleViewModel;
                if (_boundViewModel != null)
                {
                    _boundViewModel.LogLines.CollectionChanged += OnLogLinesChanged;
                    _boundViewModel.PropertyChanged += OnViewModelPropertyChanged;
                    UpdateAiMarkdown(_boundViewModel.AiMarkdown);
                    if (_boundViewModel.AutoScroll)
                    {
                        ScrollToEnd();
                    }
                }
            };
        }

        public ServerConsolePage(ServerConsoleViewModel viewModel) : this()
        {
            DataContext = viewModel;
        }

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ServerConsoleViewModel.AiMarkdown) && _boundViewModel != null)
            {
                Dispatcher.UIThread.Post(() => UpdateAiMarkdown(_boundViewModel.AiMarkdown));
            }
        }

        private void UpdateAiMarkdown(string? markdown)
        {
            var host = this.FindControl<ContentControl>("AiMarkdownHost");
            if (host == null)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(markdown))
            {
                host.Content = new TextBlock
                {
                    Text = "Select a session log or right-click a log line to generate an AI summary or troubleshooting report.",
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    FontSize = 12,
                    Opacity = 0.7
                };
                return;
            }

            host.Content = MarkdownRenderer.Render(markdown);
        }

        private void OnLogLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (_boundViewModel != null && _boundViewModel.AutoScroll)
            {
                ScrollToEnd();
            }
        }

        private void ScrollToEnd()
        {
            var list = this.FindControl<ListBox>("LogList");
            if (list != null)
            {
                Dispatcher.UIThread.Post(() => { if (list.ItemCount > 0) list.ScrollIntoView(list.ItemCount - 1); }, DispatcherPriority.Background);
            }
        }

        private void OnCommandBoxKeyDown(object? sender, KeyEventArgs e)
        {
            if (_boundViewModel == null) return;

            if (sender is not TextBox box) return;
            if (e.Key == Key.Tab)
            {
                if (!_boundViewModel.ShowSuggestions) _boundViewModel.RefreshSuggestions(includeAll:true);
                else if (_boundViewModel.AcceptSuggestion() is int caret) box.CaretIndex = caret;
                e.Handled = _boundViewModel.IsServerOnline;
            }
            else if (e.Key == Key.Escape && _boundViewModel.ShowSuggestions) { _boundViewModel.DismissSuggestions(); e.Handled = true; }
            else if (e.Key == Key.Enter) { _boundViewModel.SendCommandCommand.Execute(null); e.Handled = true; }
            else if (e.Key is Key.Up or Key.Down)
            {
                var up = e.Key == Key.Up;
                if (!_boundViewModel.MoveSuggestion(up ? -1 : 1))
                {
                    _boundViewModel.CycleHistory(up);
                    _boundViewModel.DismissSuggestions();
                    box.CaretIndex = box.Text?.Length ?? 0;
                }
                e.Handled = true;
            }
        }
        private void OnSuggestionClick(object? sender, RoutedEventArgs e)
        {
            if (sender is not Button { DataContext: PocketMC.Infrastructure.Services.CommandSuggestionItem item } || _boundViewModel == null) return;
            if (_boundViewModel.AcceptSuggestion(item) is int caret && this.FindControl<TextBox>("CommandTextBox") is { } box)
            { box.Focus(); box.CaretIndex = caret; }
        }

        private void OnAnalyzeLogLineClick(object? sender, RoutedEventArgs e)
        {
            if (_boundViewModel == null) return;
            if (sender is MenuItem { DataContext: LogLine line })
            {
                _boundViewModel.AnalyzeSnippetCommand.Execute(line.Text);
            }
        }

        private async void OnCopyLogLineClick(object? sender, RoutedEventArgs e)
        {
            if (sender is MenuItem { DataContext: LogLine line })
            {
                await AppClipboard.SetTextAsync(line.Text);
            }
        }
    }
}
