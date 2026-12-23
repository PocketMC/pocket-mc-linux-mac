using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Timers;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using PocketMC.App.Navigation;
using PocketMC.App.Views;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Services;
using PocketMC.Platform.Metrics;
using PocketMC.RemoteControl.Services;
using PocketMC.RemoteControl.Tunnels;

namespace PocketMC.App.ViewModels
{
    public partial class DashboardViewModel : ObservableObject, IDisposable
    {
        private readonly IInstanceService _instanceService;
        private readonly IProcessRunner _processRunner;
        private readonly IPlayerService _playerService;
        private readonly ProcessMetricsTracker _metricsTracker;
        private readonly INativeMetricsProvider _metricsProvider;
        private readonly PlayitApiClient _playitClient;
        private readonly LocalNetworkAddressService _localNetworkAddressService;
        private readonly ISettingsService _settingsService;
        private readonly IDialogService? _dialogService;
        private readonly IAppNavigationService? _navigationService;
        private readonly IServiceProvider? _serviceProvider;
        private readonly IGeyserDetector _geyserDetector;
        private readonly ISimpleVoiceChatDetector _voiceChatDetector;
        private readonly System.Timers.Timer _timer;
        private readonly IServerLifecycleService? _lifecycleService;
        private volatile bool _disposed;

        private readonly PocketMC.App.Services.RecentGameRoutes _routes;
        private string? _lastAgent;
        private int _pollBusy;
        private int _pollCount = 0;

        public DashboardInstanceListViewModel ListVm { get; }
        public DashboardMetricsViewModel MetricsVm { get; }
        public DashboardActionsViewModel ActionsVm { get; }

        public ObservableCollection<InstanceCardViewModel> Instances => ListVm.Instances;
        public bool IsLoading => ListVm.IsLoading;
        public bool HasInstances => Instances.Count > 0;
        public string ServerState => SelectedInstance?.StatusText ?? "Stopped";

        public async Task LoadInstancesAsync()
        {
            await ListVm.LoadInstancesAsync();
            foreach (var card in ListVm.AllInstances)
            {
                RefreshCardCapabilityBadges(card);
            }
            if (SelectedInstance == null || !Instances.Contains(SelectedInstance))
            {
                SelectedInstance = Instances.FirstOrDefault();
            }
            OnPropertyChanged(nameof(HasInstances));
            OnPropertyChanged(nameof(ServerState));
        }

        private void RefreshCardCapabilityBadges(InstanceCardViewModel card)
        {
            try
            {
                bool hasGeyser = card.Instance.EngineType != EngineType.Bedrock &&
                                 card.Instance.EngineType != EngineType.PocketMine &&
                                 _geyserDetector.IsGeyserInstalled(card.Instance.Path);
                var voiceDetect = _voiceChatDetector.Detect(card.Instance.Path);
                card.SetBadges(hasGeyser, voiceDetect.IsDetected);
            }
            catch
            {
                // Ignore filesystem detection error
            }
        }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ServerState))]
        private InstanceCardViewModel? _selectedInstance;

        public IAsyncRelayCommand NewInstanceCommand { get; }
        public IAsyncRelayCommand RefreshInstancesCommand { get; }
        public IAsyncRelayCommand<InstanceCardViewModel> StartServerCommand { get; }
        public IAsyncRelayCommand<InstanceCardViewModel> StopServerCommand { get; }
        public IAsyncRelayCommand<InstanceCardViewModel> RestartServerCommand { get; }
        public IAsyncRelayCommand<InstanceCardViewModel> DeleteInstanceCommand { get; }
        public IRelayCommand<InstanceCardViewModel> OpenFolderCommand { get; }
        public IAsyncRelayCommand<InstanceCardViewModel> CopyCrashReportCommand { get; }
        public IRelayCommand<InstanceCardViewModel> ExportInstanceCommand { get; }
        public IRelayCommand<InstanceCardViewModel> ServerSettingsCommand { get; }
        public IRelayCommand<InstanceCardViewModel> OpenConsoleCommand { get; }
        public IRelayCommand<InstanceCardViewModel> OpenPlayersCommand { get; }
        [RelayCommand]
        private async Task ToggleHiddenAsync(InstanceCardViewModel? card)
        {
            if (card == null) return;
            try
            {
                await ListVm.ToggleHiddenAsync(card);
            }
            catch (Exception e)
            {
                _dialogService?.ShowMessage("Could not save dashboard visibility", e.Message, DialogType.Error);
            }
        }

        public IAsyncRelayCommand<InstanceCardViewModel> TogglePinCommand { get; }
        public IAsyncRelayCommand<InstanceCardViewModel> CopyIpCommand { get; }
        public IAsyncRelayCommand<InstanceCardViewModel> CopyLanIpCommand { get; }
        public IAsyncRelayCommand<InstanceCardViewModel> CopyNumericIpCommand { get; }
        public IAsyncRelayCommand<InstanceCardViewModel> CopyBedrockIpCommand { get; }
        public IAsyncRelayCommand<InstanceCardViewModel> CopyVoiceChatIpCommand { get; }

        public DashboardViewModel(
            IInstanceService instanceService,
            IProcessRunner processRunner,
            IPlayerService playerService,
            ProcessMetricsTracker metricsTracker,
            INativeMetricsProvider metricsProvider,
            PlayitApiClient playitClient,
            LocalNetworkAddressService localNetworkAddressService,
            ISettingsService settingsService,
            IDialogService? dialogService = null,
            IAppNavigationService? navigationService = null,
            IServiceProvider? serviceProvider = null,
            DashboardInstanceListViewModel? listVm = null,
            DashboardMetricsViewModel? metricsVm = null,
            DashboardActionsViewModel? actionsVm = null,
            IGeyserDetector? geyserDetector = null,
            ISimpleVoiceChatDetector? voiceChatDetector = null, PocketMC.App.Services.RecentGameRoutes? routes=null)
        {
            _routes=routes??new();
            _instanceService = instanceService;
            _processRunner = processRunner;
            _playerService = playerService;
            _metricsTracker = metricsTracker;
            _metricsProvider = metricsProvider;
            _playitClient = playitClient;
            _localNetworkAddressService = localNetworkAddressService;
            _settingsService = settingsService;
            _dialogService = dialogService;
            _navigationService = navigationService;
            _serviceProvider = serviceProvider;
            _geyserDetector = geyserDetector ?? new GeyserDetector(new AddonManifestService());
            _voiceChatDetector = voiceChatDetector ?? new SimpleVoiceChatDetector(new AddonManifestService());

            ListVm = listVm ?? new DashboardInstanceListViewModel(instanceService);
            ListVm.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(DashboardInstanceListViewModel.IsLoading))
                {
                    OnPropertyChanged(nameof(IsLoading));
                    OnPropertyChanged(nameof(HasInstances));
                }
            };

            ListVm.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(DashboardInstanceListViewModel.HasOnlyHiddenInstances))
                {
                    if (SelectedInstance == null || !Instances.Contains(SelectedInstance))
                        SelectedInstance = Instances.FirstOrDefault();
                    OnPropertyChanged(nameof(HasInstances));
                }
            };

            MetricsVm = metricsVm ?? new DashboardMetricsViewModel(metricsProvider);

            ActionsVm = actionsVm ?? new DashboardActionsViewModel(
                processRunner,
                instanceService,
                dialogService,
                onOpenSettings: NavigateToSettings,
                onOpenConsole: NavigateToConsole,
                onOpenPlayers: NavigateToPlayers,
                onOpenExport: NavigateToExport,
                navigationService: _navigationService,
                serviceProvider: _serviceProvider);

            ActionsVm.SetCallbacks(
                onOpenSettings: NavigateToSettings,
                onOpenConsole: NavigateToConsole,
                onOpenPlayers: NavigateToPlayers,
                onOpenExport: NavigateToExport);

            NewInstanceCommand = new AsyncRelayCommand(NavigateToNewInstance);
            RefreshInstancesCommand = new AsyncRelayCommand(LoadInstancesAsync);
            StartServerCommand = new AsyncRelayCommand<InstanceCardViewModel>(async card => { if (card != null) await ActionsVm.StartServerAsync(card); });
            StopServerCommand = new AsyncRelayCommand<InstanceCardViewModel>(async card => { if (card != null) await ActionsVm.StopServerAsync(card); });
            RestartServerCommand = new AsyncRelayCommand<InstanceCardViewModel>(async card => { if (card != null) await ActionsVm.RestartServerAsync(card); });
            DeleteInstanceCommand = new AsyncRelayCommand<InstanceCardViewModel>(async card =>
            {
                if (card != null)
                {
                    bool deleted = await ActionsVm.DeleteInstanceAsync(card);
                    if (deleted)
                    {
                        ListVm.RemoveCard(card);
                        OnPropertyChanged(nameof(HasInstances));
                    }
                }
            });
            OpenFolderCommand = new RelayCommand<InstanceCardViewModel>(card => { if (card != null) ActionsVm.OpenFolder(card); });
            CopyCrashReportCommand = new AsyncRelayCommand<InstanceCardViewModel>(async card => { if (card != null) await ActionsVm.CopyCrashReportAsync(card); });
            ExportInstanceCommand = new RelayCommand<InstanceCardViewModel>(card => { if (card != null) ActionsVm.OpenExport(card); });
            ServerSettingsCommand = new RelayCommand<InstanceCardViewModel>(card => { if (card != null) ActionsVm.OpenSettings(card); });
            OpenConsoleCommand = new RelayCommand<InstanceCardViewModel>(card => { if (card != null) ActionsVm.OpenConsole(card); });
            OpenPlayersCommand = new RelayCommand<InstanceCardViewModel>(card => { if (card != null) ActionsVm.OpenPlayers(card); });
            TogglePinCommand = new AsyncRelayCommand<InstanceCardViewModel>(async card =>
            {
                if (card != null)
                {
                    await ActionsVm.TogglePinAsync(card);
                    await ListVm.LoadInstancesAsync();
                }
            });

            CopyIpCommand = new AsyncRelayCommand<InstanceCardViewModel>(async card =>
            {
                if (card?.TunnelAddress != null) await CopyToClipboardAsync(card.TunnelAddress);
            });
            CopyLanIpCommand = new AsyncRelayCommand<InstanceCardViewModel>(async card =>
            {
                if (card?.LanAddressDisplayText != null) await CopyToClipboardAsync(card.LanAddressDisplayText);
            });
            CopyNumericIpCommand = new AsyncRelayCommand<InstanceCardViewModel>(async card =>
            {
                if (card?.NumericTunnelAddress != null) await CopyToClipboardAsync(card.NumericTunnelAddress);
            });
            CopyBedrockIpCommand = new AsyncRelayCommand<InstanceCardViewModel>(async card =>
            {
                if (card?.BedrockIpDisplayText != null) await CopyToClipboardAsync(card.BedrockIpDisplayText);
            });
            CopyVoiceChatIpCommand = new AsyncRelayCommand<InstanceCardViewModel>(async card =>
            {
                if (card?.VoiceChatTunnelAddress != null) await CopyToClipboardAsync(card.VoiceChatTunnelAddress);
            });

            Localization.LocalizationService.Instance.LanguageChanged += OnDisplayLanguageChanged;
            _processRunner.StateChanged += OnProcessStateChanged;
            _lifecycleService = _serviceProvider?.GetService<IServerLifecycleService>();
            if (_lifecycleService != null)
            {
                _lifecycleService.RestartCountdownTick += OnLifecycleRestartCountdownTick;
            }

            _timer = new System.Timers.Timer(2000);
            _timer.Elapsed += OnTimerElapsed;

            _ = InitializeAsync();
        }

        private void OnDisplayLanguageChanged(object? sender, Localization.LanguageChangedEventArgs change) => ListVm.RefreshDisplayLanguage();

        private async Task InitializeAsync()
        {
            await LoadInstancesAsync();
            if (!_disposed)
            {
                _timer.Start();
            }
        }

        private void OnLifecycleRestartCountdownTick(string slug, int secondsRemaining)
        {
            Dispatcher.UIThread.Post(() =>
            {
                var card = ListVm.AllInstances.FirstOrDefault(c => c.Slug == slug);
                card?.UpdateRestartCountdown(secondsRemaining);
            });
        }

        private void OnProcessStateChanged(string slug, string state)
        {
            Dispatcher.UIThread.Post(() =>
            {
                var card = ListVm.AllInstances.FirstOrDefault(c => c.Instance.Slug == slug);
                if (card != null)
                {
                    DateTime? sessionStart = _processRunner.GetSessionStartTime(slug);
                    card.UpdateState(state, sessionStart);
                    OnPropertyChanged(nameof(ServerState));
                }
            });
        }

        private void OnTimerElapsed(object? sender, ElapsedEventArgs e)
        {
            _ = PollDashboardStateAsync();
        }

        private async Task PollDashboardStateAsync()
        {
            if(System.Threading.Interlocked.Exchange(ref _pollBusy,1)!=0)return;
            try { await PollOnceAsync(); }
            catch(Exception ex){System.Diagnostics.Trace.TraceWarning("Dashboard poll unavailable: {0}",ex.GetType().Name);}
            finally {System.Threading.Volatile.Write(ref _pollBusy,0);}
        }

        private async Task PollOnceAsync()
        {
            if(_disposed)return;
            _pollCount++;
            var agent=_playitClient.HasPartnerConnection()?_playitClient.GetAgentId():null;
            if(agent!=_lastAgent || _pollCount%15==1)
            {
                _lastAgent=agent;
                if(string.IsNullOrEmpty(agent))_routes.Replace(null,[],[]);
                else
                {
                    var response=await _playitClient.GetTunnelsAsync();
                    _routes.Replace(agent,response.Success?response.Tunnels:[],_localNetworkAddressService.GetLocalIPv4Addresses().ToArray());
                }
            }

            foreach (var card in ListVm.AllInstances)
            {
                bool isRunning = _processRunner.TryGetRunningInfo(card.Instance.Slug, out int pgid, out string state);
                if (isRunning && pgid > 0)
                {
                    int playerCount = 0;
                    try
                    {
                        var players = await _playerService.GetOnlinePlayersAsync(card.Instance);
                        playerCount = players?.Count ?? 0;
                    }
                    catch { /* Process might be starting or stopping */ }

                    // Native process queries stay off the UI thread. Only bindable state moves back.
                    var metric=_metricsProvider.GetProcessMetrics(pgid);

                    // Sync tunnels
                    string? javaTunnel = null;
                    string? numericTunnel = null;
                    string? bedrockTunnel = null;
                    string? bedrockNumericTunnel = null;
                    string? lanAddress = null;

                    int port = card.Instance.ServerPort ?? 25565;
                    var localIp = _localNetworkAddressService.GetLocalIPv4Addresses().FirstOrDefault();
                    if (!string.IsNullOrEmpty(localIp))
                    {
                        lanAddress = $"{localIp}:{port}";
                    }

                    string? voiceAddress=null, voiceNumeric=null;
                    if (!string.IsNullOrWhiteSpace(agent))
                    {
                        var match = _routes.Find(agent,port,card.Instance.EngineType is EngineType.Bedrock or EngineType.PocketMine?"minecraft-bedrock":"minecraft-java");
                        if (match != null)
                        {
                            javaTunnel = match.PublicAddress;
                            numericTunnel = match.NumericAddress;
                        }

                        if (card.ShowCrossPlayBadge)
                        {
                            int geyserPort = card.Instance.GeyserBedrockPort ?? 19132;
                            var bedrockMatch = _routes.Find(agent,geyserPort,"minecraft-bedrock");
                            if (bedrockMatch != null)
                            {
                                bedrockTunnel = bedrockMatch.PublicAddress;
                                bedrockNumericTunnel = bedrockMatch.NumericAddress;
                            }
                        }

                        var voiceDetect = _voiceChatDetector.Detect(card.Instance.Path);
                        if (voiceDetect.IsDetected && voiceDetect.Port > 0)
                        {
                            var voiceMatch = _routes.Find(agent,voiceDetect.Port,"mc-simple-voice-chat");
                            voiceAddress=voiceMatch?.PublicAddress;voiceNumeric=voiceMatch?.NumericAddress;
                        }
                    }

                    Dispatcher.UIThread.Post(()=>
                    {
                        if(_disposed || !ListVm.AllInstances.Contains(card))return;
                        MetricsVm.ApplyMetrics(card,metric.CpuPercent,metric.MemoryBytes/(1024d*1024d),playerCount);
                        card.IsTunnelResolving=!string.IsNullOrEmpty(agent) && string.IsNullOrEmpty(javaTunnel);
                        card.UpdateTunnels(javaTunnel,numericTunnel,bedrockTunnel,bedrockNumericTunnel,lanAddress);
                        card.UpdateVoiceChatTunnel(voiceAddress,voiceNumeric);
                    });
                }
                else
                {
                    Dispatcher.UIThread.Post(()=>{if(!_disposed && ListVm.AllInstances.Contains(card))card.NotifyUptimeChanged();});
                }
            }
        }

        private Task NavigateToNewInstance()
        {
            if (_serviceProvider == null || _navigationService == null) return Task.CompletedTask;
            var vm = _serviceProvider.GetRequiredService<NewInstanceViewModel>();
            _navigationService.NavigateToDetailPage(
                vm,
                "New Instance",
                DetailRouteKind.NewInstance,
                DetailBackNavigation.Dashboard);
            return Task.CompletedTask;
        }

        private void NavigateToSettings(InstanceCardViewModel card)
        {
            if (_serviceProvider == null || _navigationService == null) return;
            var vm = _serviceProvider.GetRequiredService<ServerSettingsViewModel>();
            vm.Initialize(card.Instance);
            _navigationService.NavigateToDetailPage(
                vm,
                $"{card.Name} Settings",
                DetailRouteKind.ServerSettings,
                DetailBackNavigation.Dashboard,
                clearDetailStack: true);
        }

        private void NavigateToConsole(InstanceCardViewModel card)
        {
            if (_serviceProvider == null || _navigationService == null) return;
            var vm = _serviceProvider.GetRequiredService<ServerConsoleViewModel>();
            vm.Initialize(card.Instance);
            _navigationService.NavigateToDetailPage(
                vm,
                $"{card.Name} Console",
                DetailRouteKind.ServerConsole,
                DetailBackNavigation.Dashboard,
                clearDetailStack: true);
        }

        private void NavigateToPlayers(InstanceCardViewModel card)
        {
            if (_serviceProvider == null || _navigationService == null) return;
            var vm = _serviceProvider.GetRequiredService<PlayerManagementViewModel>();
            vm.Initialize(card.Instance);
            _navigationService.NavigateToDetailPage(
                vm,
                $"{card.Name} Players",
                DetailRouteKind.PlayerManagement,
                DetailBackNavigation.Dashboard,
                clearDetailStack: true);
        }

        private void NavigateToExport(InstanceCardViewModel card)
        {
            if (_serviceProvider == null || _navigationService == null) return;
            var vm = new PocketMC.App.ViewModels.Instances.InstanceExportViewModel(card.Instance, _instanceService, _dialogService);
            _navigationService.NavigateToDetailPage(
                vm,
                $"{card.Name} Export",
                Navigation.DetailRouteKind.InstanceExport,
                Navigation.DetailBackNavigation.Dashboard,
                clearDetailStack: true);
        }

        [RelayCommand]
        public void NavigateToImport()
        {
            if (_serviceProvider == null || _navigationService == null) return;
            var vm = new PocketMC.App.ViewModels.Instances.InstanceImportViewModel(_instanceService, _dialogService);
            _navigationService.NavigateToDetailPage(
                vm,
                "Import Instance",
                Navigation.DetailRouteKind.InstanceImport,
                Navigation.DetailBackNavigation.Dashboard);
        }

        private static async Task CopyToClipboardAsync(string text)
        {
            if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow?.Clipboard != null)
            {
                await desktop.MainWindow.Clipboard.SetTextAsync(text);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Stop();
            _timer.Dispose();
            Localization.LocalizationService.Instance.LanguageChanged -= OnDisplayLanguageChanged;
            _processRunner.StateChanged -= OnProcessStateChanged;
            if (_lifecycleService != null)
            {
                _lifecycleService.RestartCountdownTick -= OnLifecycleRestartCountdownTick;
            }
        }
    }
}
