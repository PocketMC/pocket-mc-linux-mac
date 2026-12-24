using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PocketMC.App.ViewModels.Players;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Services;

namespace PocketMC.App.ViewModels
{
    public partial class PlayerManagementViewModel : ObservableObject, IDisposable, Navigation.IActiveDesktopRoute
    {
        private readonly IInstanceService _instanceService;
        private readonly PlayerGamemodeStore _gamemodes = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid,string),TaskCompletionSource<string>> _pendingGamemodes = new();
        private readonly IPlayerService _playerService;
        private readonly IProcessRunner _processRunner;
        private readonly BanSidecarService _banSidecarService;
        private readonly IConsoleLogService? _consoleLogService;
        private readonly SemaphoreSlim _fileLock = new(1, 1);
        private readonly SemaphoreSlim _loadLock = new(1, 1);
        private readonly object _collectionLock = new();

        private FileSystemWatcher? _watcher;
        private DispatcherTimer? _timer;
        private DateTime? _lastUpdatedUtc;
        private volatile bool _disposed;

        [ObservableProperty]
        private ServerInstance? _selectedInstance;

        [ObservableProperty] private string _newWhitelistPlayer = string.Empty;
        [ObservableProperty] private string _newBanPlayer = string.Empty;
        [ObservableProperty] private string _newOpPlayer = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsOnlineTabSelected))]
        [NotifyPropertyChangedFor(nameof(IsBanTabSelected))]
        [NotifyPropertyChangedFor(nameof(IsWhitelistTabSelected))]
        private int _selectedTabIndex;

        [ObservableProperty]
        private bool _isRefreshingState;

        [ObservableProperty]
        private string _lastUpdatedText = "Waiting for player list";

        [ObservableProperty]
        private bool _isWhitelistEnabled;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ServerStatusText))]
        [NotifyPropertyChangedFor(nameof(ServerStatusBrush))]
        [NotifyPropertyChangedFor(nameof(EmptyOnlineText))]
        private bool _isServerOnline;

        [ObservableProperty] private string _actionError = string.Empty;
        public bool IsOnlineTabSelected => SelectedTabIndex == 0;
        public bool IsBanTabSelected => SelectedTabIndex == 1;
        public bool IsWhitelistTabSelected => SelectedTabIndex == 2;

        public bool HasOnlinePlayers => OnlinePlayers.Count > 0;
        public bool HasBannedPlayers => BanListEntries.Count > 0;
        public bool HasWhitelistedPlayers => WhitelistEntries.Count > 0;

        public string EmptyOnlineText => IsServerOnline
            ? "No players currently online."
            : "Start the server to inspect and manage connected players.";

        public string EmptyBanText => "No banned players found.";
        public string EmptyWhitelistText => "No whitelisted players found.";

        public string ServerStatusText => IsServerOnline ? "Online" : "Offline";
        public IBrush ServerStatusBrush => new SolidColorBrush(Color.Parse(IsServerOnline ? "#10b981" : "#9ca3af"));

        public ObservableCollection<string> OnlinePlayers { get; } = new();
        public ObservableCollection<string> Whitelist { get; } = new();
        public ObservableCollection<string> Ops { get; } = new();
        public ObservableCollection<string> BannedPlayers { get; } = new();

        public ObservableCollection<PlayerViewModel> OnlinePlayerCards { get; } = new();
        public ObservableCollection<BannedPlayerViewModel> BanListEntries { get; } = new();
        public ObservableCollection<WhitelistPlayerViewModel> WhitelistEntries { get; } = new();

        public IAsyncRelayCommand<string> KickPlayerCommand { get; }
        public IAsyncRelayCommand<string> BanPlayerCommand { get; }
        public IAsyncRelayCommand<string> UnbanPlayerCommand { get; }
        public IAsyncRelayCommand AddWhitelistPlayerCommand { get; }
        public IAsyncRelayCommand<string> RemoveWhitelistPlayerCommand { get; }
        public IAsyncRelayCommand AddOpPlayerCommand { get; }
        public IAsyncRelayCommand<string> RemoveOpPlayerCommand { get; }
        public IAsyncRelayCommand ToggleWhitelistCommand { get; }
        public IAsyncRelayCommand ReloadWhitelistCommand { get; }
        public IAsyncRelayCommand RefreshPlayersCommand { get; }
        public IRelayCommand<string> SelectTabCommand { get; }
        public IRelayCommand GoBackCommand { get; }

        public PlayerManagementViewModel(
            IInstanceService instanceService,
            IPlayerService playerService,
            IProcessRunner processRunner,
            BanSidecarService? banSidecarService = null,
            IConsoleLogService? consoleLogService = null)
        {
            _instanceService = instanceService;
            _playerService = playerService;
            _processRunner = processRunner;
            _banSidecarService = banSidecarService ?? new BanSidecarService();
            _consoleLogService = consoleLogService ?? (App.Services?.GetService(typeof(IConsoleLogService)) as IConsoleLogService);

            KickPlayerCommand = new AsyncRelayCommand<string>(KickPlayerAsync);
            BanPlayerCommand = new AsyncRelayCommand<string>(BanPlayerAsync);
            UnbanPlayerCommand = new AsyncRelayCommand<string>(UnbanPlayerAsync);
            AddWhitelistPlayerCommand = new AsyncRelayCommand(AddWhitelistPlayerAsync);
            RemoveWhitelistPlayerCommand = new AsyncRelayCommand<string>(RemoveWhitelistPlayerAsync);
            AddOpPlayerCommand = new AsyncRelayCommand(AddOpPlayerAsync);
            RemoveOpPlayerCommand = new AsyncRelayCommand<string>(RemoveOpPlayerAsync);
            ToggleWhitelistCommand = new AsyncRelayCommand(ToggleWhitelistAsync);
            ReloadWhitelistCommand = new AsyncRelayCommand(ReloadWhitelistAsync);
            RefreshPlayersCommand = new AsyncRelayCommand(RefreshAllAsync);
            SelectTabCommand = new RelayCommand<string>(idx =>
            {
                if (int.TryParse(idx, out int parsed))
                {
                    SelectedTabIndex = Math.Clamp(parsed, 0, 2);
                }
            });
            GoBackCommand = new RelayCommand(GoBack);

            SetRouteActive(true);
        }

        private bool _routeActive;
        public void SetRouteActive(bool active)
        {
            if (_disposed || _routeActive == active) return;
            _routeActive = active;
            if (!active)
            {
                _timer?.Stop();
                _timer = null;
                DetachWatcher();
                if (_consoleLogService != null) _consoleLogService.LogReceived -= OnConsoleLogReceived;
                _processRunner.StateChanged -= OnProcessStateChanged;
                foreach (var pending in _pendingGamemodes.Values) pending.TrySetCanceled();
                return;
            }
            if (_consoleLogService != null)
            {
                _consoleLogService.LogReceived += OnConsoleLogReceived;
            }

            _processRunner.StateChanged += OnProcessStateChanged;
            if (SelectedInstance != null) Initialize(SelectedInstance);
        }

        public void Initialize(ServerInstance instance)
        {
            if (SelectedInstance?.Id != instance.Id)
            {
                foreach(var pending in _pendingGamemodes.Values) pending.TrySetCanceled();
                _pendingGamemodes.Clear();
                OnlinePlayerCards.Clear();
            }
            SelectedInstance = instance;
            if (!_routeActive) return;
            UpdateOnlineStatus();
            LoadWhitelistEnabledState();
            SetupWatcher();
            _ = LoadListsAsync();

            try
            {
                _timer?.Stop();
                _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.0) };
                _timer.Tick += (_, _) =>
                {
                    UpdateLastUpdatedText();
                    _ = LoadListsAsync();
                };
                _timer.Start();
            }
            catch
            {
                // Headless unit test environment without UI dispatcher loop.
            }
        }

        public async Task LoadListsAsync()
        {
            if (!_routeActive || _disposed || SelectedInstance == null) return;

            await _loadLock.WaitAsync();
            try
            {
                if (!_routeActive || _disposed || SelectedInstance == null) return;

                var instance=SelectedInstance;
                var online = await _playerService.GetOnlinePlayersAsync(instance);
                var wl = await _playerService.GetWhitelistAsync(instance);
                var opsList = await _playerService.GetOpsAsync(instance);
                var bannedEntries = await Task.Run(()=>LoadBannedEntries(instance));
                var savedModes = await Task.Run(()=>_gamemodes.ReadAsync(instance,online));

                if (_disposed) return;

                PostToUi(() =>
                {
                    if (!_routeActive || _disposed || SelectedInstance?.Id != instance.Id) return;
                    lock (_collectionLock)
                    {
                        UpdateOnlineStatus();
                        LoadWhitelistEnabledState();
                        ApplyCollections(online, wl, opsList, bannedEntries);
                        foreach(var card in OnlinePlayerCards)
                            if(string.IsNullOrEmpty(card.ConfirmedGameMode) && !card.IsGamemodeLoading &&
                                savedModes.TryGetValue(card.Name,out var savedMode)) card.SetGameModeFromServer(savedMode);
                    }
                });
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            { PostToUi(()=>ActionError=$"Could not read player data: {ex.Message}"); }
            finally
            {
                _loadLock.Release();
            }
        }

        private async Task RefreshAllAsync()
        {
            IsRefreshingState = true;
            try
            {
                await SendConsoleCommand("list");
                await LoadListsAsync();
            }
            finally
            {
                IsRefreshingState = false;
            }
        }

        private void ApplyCollections(
            IReadOnlyList<string> online,
            IReadOnlyList<string> wl,
            IReadOnlyList<string> opsList,
            IReadOnlyList<BannedPlayerEntry> bannedEntries)
        {
            var opSet = new HashSet<string>(opsList, StringComparer.OrdinalIgnoreCase);
            var banNames = bannedEntries.Select(b => b.Name).Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var banSet = new HashSet<string>(banNames, StringComparer.OrdinalIgnoreCase);

            OnlinePlayers.Clear();
            foreach (var p in online) OnlinePlayers.Add(p);

            Whitelist.Clear();
            foreach (var p in wl) Whitelist.Add(p);

            Ops.Clear();
            foreach (var p in opsList) Ops.Add(p);

            BannedPlayers.Clear();
            foreach (var p in banNames) BannedPlayers.Add(p);

            var existingCards = new Dictionary<string, PlayerViewModel>(StringComparer.OrdinalIgnoreCase);
            foreach (var existing in OnlinePlayerCards)
            {
                if (existing != null && !string.IsNullOrEmpty(existing.Name))
                {
                    existingCards[existing.Name] = existing;
                }
            }
            OnlinePlayerCards.Clear();
            foreach (var name in online)
            {
                if (existingCards.TryGetValue(name, out var card))
                {
                    card.IsOp = opSet.Contains(name);
                    card.IsBanned = banSet.Contains(name);
                    card.IsServerOnline = IsServerOnline;
                }
                else
                {
                    card = new PlayerViewModel(
                        name,
                        TogglePlayerOpAsync,
                        ChangePlayerGamemodeAsync,
                        SubmitPlayerReasonAsync)
                    {
                        IsOp = opSet.Contains(name),
                        IsBanned = banSet.Contains(name),
                        IsServerOnline = IsServerOnline
                    };
                }

                OnlinePlayerCards.Add(card);
            }

            BanListEntries.Clear();
            foreach (var entry in bannedEntries)
            {
                BanListEntries.Add(new BannedPlayerViewModel(
                    entry.Name,
                    entry.Reason,
                    entry.Created,
                    entry.Expires,
                    entry.IsSidecar,
                    IsServerOnline,
                    b => UnbanPlayerAsync(b.Name)));
            }

            WhitelistEntries.Clear();
            foreach (var name in wl)
            {
                WhitelistEntries.Add(new WhitelistPlayerViewModel(name, n => RemoveWhitelistPlayerAsync(n)));
            }

            _lastUpdatedUtc = DateTime.UtcNow;
            UpdateLastUpdatedText();

            OnPropertyChanged(nameof(HasOnlinePlayers));
            OnPropertyChanged(nameof(HasBannedPlayers));
            OnPropertyChanged(nameof(HasWhitelistedPlayers));
        }

        private List<BannedPlayerEntry> LoadBannedEntries(ServerInstance instance)
        {
            var entries = new List<BannedPlayerEntry>();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _fileLock.Wait();
            try
            {
                var jsonPath = Path.Combine(instance.Path, "banned-players.json");
                if (File.Exists(jsonPath))
                {
                    try
                    {
                        var content = ReadAllTextShared(jsonPath);
                        using var doc = JsonDocument.Parse(content);
                        if (doc.RootElement.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var el in doc.RootElement.EnumerateArray())
                            {
                                string name = el.TryGetProperty("name", out var nameProp) ? (nameProp.GetString() ?? string.Empty) : string.Empty;
                                if (string.IsNullOrWhiteSpace(name) || !seen.Add(name)) continue;

                                string reason = el.TryGetProperty("reason", out var reasonProp) ? (reasonProp.GetString() ?? string.Empty) : string.Empty;
                                string source = el.TryGetProperty("source", out var sourceProp) ? (sourceProp.GetString() ?? string.Empty) : string.Empty;
                                string expires = el.TryGetProperty("expires", out var expiresProp) ? (expiresProp.GetString() ?? "forever") : "forever";
                                string created = el.TryGetProperty("created", out var createdProp) ? (createdProp.GetString() ?? string.Empty) : string.Empty;

                                entries.Add(new BannedPlayerEntry
                                {
                                    Name = name,
                                    Reason = reason,
                                    Created = !string.IsNullOrWhiteSpace(source) ? source : created,
                                    Expires = expires,
                                    IsSidecar = false
                                });
                            }
                        }
                    }
                    catch { }
                }

                foreach (string txtName in new[] { "banned-players.txt", "banned.txt" })
                {
                    var txtPath = Path.Combine(instance.Path, txtName);
                    if (!File.Exists(txtPath)) continue;

                    try
                    {
                        foreach (var line in ReadAllLinesShared(txtPath))
                        {
                            var trimmed = line.Trim();
                            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("#", StringComparison.Ordinal))
                                continue;

                            var parts = trimmed.Split('|');
                            var name = parts[0].Trim();
                            if (string.IsNullOrWhiteSpace(name) || !seen.Add(name)) continue;

                            entries.Add(new BannedPlayerEntry
                            {
                                Name = name,
                                Created = parts.Length > 1 ? parts[1].Trim() : string.Empty,
                                Expires = parts.Length > 3 ? parts[3].Trim() : "forever",
                                Reason = parts.Length > 4 ? parts[4].Trim() : string.Empty,
                                IsSidecar = false
                            });
                        }
                    }
                    catch { }
                }

                if (instance.EngineType == EngineType.Bedrock)
                {
                    try
                    {
                        var sidecarBans = _banSidecarService.GetBannedPlayersAsync(instance.Path).GetAwaiter().GetResult();
                        foreach (var b in sidecarBans)
                        {
                            if (!string.IsNullOrWhiteSpace(b.Name) && seen.Add(b.Name))
                            {
                                entries.Add(b);
                            }
                        }
                    }
                    catch { }
                }

                return entries;
            }
            finally
            {
                _fileLock.Release();
            }
        }

        private void UpdateOnlineStatus()
        {
            if (SelectedInstance == null)
            {
                IsServerOnline = false;
                return;
            }

            bool hasInfo = _processRunner.TryGetRunningInfo(SelectedInstance.Slug, out _, out string state);
            IsServerOnline = hasInfo &&
                             (string.Equals(state, "Running", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(state, "Online", StringComparison.OrdinalIgnoreCase));
        }

        private void UpdateLastUpdatedText()
        {
            if (_lastUpdatedUtc == null)
            {
                LastUpdatedText = "Waiting for player list";
                return;
            }

            int seconds = Math.Max(0, (int)(DateTime.UtcNow - _lastUpdatedUtc.Value).TotalSeconds);
            LastUpdatedText = seconds < 3 ? "Updated just now" : $"Updated {seconds}s ago";
        }

        private void LoadWhitelistEnabledState()
        {
            if (SelectedInstance == null || string.IsNullOrWhiteSpace(SelectedInstance.Path))
            {
                IsWhitelistEnabled = false;
                return;
            }

            string propsPath = Path.Combine(SelectedInstance.Path, "server.properties");
            if (!File.Exists(propsPath))
            {
                IsWhitelistEnabled = false;
                return;
            }

            try
            {
                string key = SelectedInstance.EngineType == EngineType.Bedrock ? "allow-list" : "white-list";
                foreach (string rawLine in ReadAllLinesShared(propsPath))
                {
                    string line = rawLine.Trim();
                    if (line.StartsWith("#", StringComparison.Ordinal) || !line.Contains('=')) continue;
                    int eq = line.IndexOf('=');
                    string k = line.Substring(0, eq).Trim();
                    if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(k, "white-list", StringComparison.OrdinalIgnoreCase))
                    {
                        IsWhitelistEnabled = string.Equals(line.Substring(eq + 1).Trim(), "true", StringComparison.OrdinalIgnoreCase);
                        return;
                    }
                }
            }
            catch
            {
            }
        }

        private async Task ToggleWhitelistAsync()
        {
            if (SelectedInstance == null || string.IsNullOrWhiteSpace(SelectedInstance.Path)) return;

            bool nextState = !IsWhitelistEnabled;
            string propsPath = Path.Combine(SelectedInstance.Path, "server.properties");
            string key = SelectedInstance.EngineType == EngineType.Bedrock ? "allow-list" : "white-list";

            await _fileLock.WaitAsync();
            try
            {
                var lines = File.Exists(propsPath) ? File.ReadAllLines(propsPath).ToList() : new List<string>();
                bool updated = false;
                for (int i = 0; i < lines.Count; i++)
                {
                    string trimmed = lines[i].Trim();
                    if (trimmed.StartsWith("#", StringComparison.Ordinal) || !trimmed.Contains('=')) continue;
                    int eq = trimmed.IndexOf('=');
                    if (string.Equals(trimmed.Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase))
                    {
                        lines[i] = $"{key}={(nextState ? "true" : "false")}";
                        updated = true;
                        break;
                    }
                }

                if (!updated)
                {
                    lines.Add($"{key}={(nextState ? "true" : "false")}");
                }

                await File.WriteAllLinesAsync(propsPath, lines);
                IsWhitelistEnabled = nextState;
            }
            finally
            {
                _fileLock.Release();
            }

            if (IsServerOnline && SelectedInstance.EngineType != EngineType.Bedrock)
            {
                await SendConsoleCommand(nextState ? "whitelist on" : "whitelist off");
            }
        }

        private async Task ReloadWhitelistAsync()
        {
            if (!IsServerOnline || SelectedInstance == null) return;

            string cmd = SelectedInstance.EngineType == EngineType.Bedrock ? "allowlist reload" : "whitelist reload";
            await SendConsoleCommand(cmd);
            await LoadListsAsync();
        }

        private async Task TogglePlayerOpAsync(PlayerViewModel player)
        {
            if (SelectedInstance == null || string.IsNullOrWhiteSpace(player.Name)) return;

            if (player.IsOp) await RemoveOpPlayerAsync(player.Name);
            else await WithPlayerAsync(player.Name,async (i,n,formatted)=> { await _playerService.AddOpAsync(i,n); await SendConsoleCommand($"op {formatted}"); });
        }

        private async Task ChangePlayerGamemodeAsync(PlayerViewModel player, string mode)
        {
            var instance=SelectedInstance;
            if(instance==null || !Running(instance) || !player.GameModes.Contains(mode) ||
                !CommandFormatter.TryFormatPlayerName(player.Name,instance.EngineType.ToString(),out var formatted))
            {
                player.SetGameModeFromServer(player.ConfirmedGameMode); return;
            }
            var key=(instance.Id,player.Name.ToUpperInvariant());
            var confirmation=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            if(!_pendingGamemodes.TryAdd(key,confirmation)) return;
            try
            {
                ActionError=string.Empty;
                await _processRunner.SendCommandAsync(instance,$"gamemode {mode} {formatted}");
                var actual=await confirmation.Task.WaitAsync(TimeSpan.FromSeconds(3));
                if(SelectedInstance?.Id==instance.Id) player.SetGameModeFromServer(actual);
            }
            catch(Exception ex) when(ex is TimeoutException or OperationCanceledException or IOException or InvalidOperationException)
            {
                if(!_disposed && SelectedInstance?.Id==instance.Id)
                {
                    player.SetGameModeFromServer(player.ConfirmedGameMode);
                    ActionError="The server did not confirm that gamemode change.";
                }
            }
            finally { _pendingGamemodes.TryRemove(key,out _); }
        }

        private async Task<bool> SubmitPlayerReasonAsync(PlayerViewModel player, string action, string reason)
        {
            if (SelectedInstance == null || string.IsNullOrWhiteSpace(player.Name))
            {
                return false;
            }

            string serverType = SelectedInstance.EngineType.ToString();
            string formatted = CommandFormatter.FormatPlayerName(player.Name, serverType);
            IReadOnlyList<string> commands = PlayerActionCommandBuilder.BuildSubmitCommands(action, formatted, serverType, reason);

            foreach (string cmd in commands)
            {
                await SendConsoleCommand(cmd);
            }

            if (string.Equals(action, "Ban", StringComparison.OrdinalIgnoreCase))
            {
                if (SelectedInstance.EngineType == EngineType.Bedrock)
                {
                    await _banSidecarService.AddBanAsync(
                        SelectedInstance.Path,
                        player.Name,
                        string.IsNullOrWhiteSpace(reason) ? "Banned by administrator" : reason);
                }
                else if (!IsServerOnline)
                {
                    await OfflinePlayerBanStore.ChangeAsync(SelectedInstance,player.Name,reason,true,_playerService as IPlayerIdentityResolver);
                }
            }

            await LoadListsAsync();
            return true;
        }

        private void SetupWatcher()
        {
            DetachWatcher();

            if (!_routeActive || _disposed || SelectedInstance == null || !Directory.Exists(SelectedInstance.Path)) return;

            _watcher = new FileSystemWatcher(SelectedInstance.Path)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                Filter = "*.*",
                EnableRaisingEvents = true
            };

            _watcher.Changed += OnFileChanged;
            _watcher.Created += OnFileChanged;
            _watcher.Deleted += OnFileChanged;
        }

        private void DetachWatcher()
        {
            if (_watcher != null)
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Changed -= OnFileChanged;
                _watcher.Created -= OnFileChanged;
                _watcher.Deleted -= OnFileChanged;
                _watcher.Dispose();
                _watcher = null;
            }
        }

        private static string ReadAllTextShared(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        private static string[] ReadAllLinesShared(string path)
        {
            var lines = new List<string>();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                lines.Add(line);
            }
            return lines.ToArray();
        }

        private void OnFileChanged(object sender, FileSystemEventArgs e)
        {
            if (_disposed) return;
            var name = Path.GetFileName(e.FullPath).ToLowerInvariant();
            if (name.Contains("whitelist") || name.Contains("allowlist") || name.Contains("ops") || name.Contains("banned") || name.Contains("permissions"))
            {
                _ = LoadListsAsync();
            }
        }

        private void OnConsoleLogReceived(string slug, string line)
        {
            if (SelectedInstance == null || !string.Equals(slug, SelectedInstance.Slug, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var instance=SelectedInstance;
            if (PlayerGamemodeLogParser.TryParse(line, out var ev) && ev != null &&
                CommandFormatter.IsValidPlayerName(ev.PlayerName,instance.EngineType.ToString()))
            {
                if(_pendingGamemodes.TryGetValue((instance.Id,ev.PlayerName.ToUpperInvariant()),out var confirmation))
                    confirmation.TrySetResult(ev.Gamemode);
                PostToUi(() =>
                {
                    if(_disposed || SelectedInstance?.Id!=instance.Id) return;
                    var card = OnlinePlayerCards.FirstOrDefault(p => string.Equals(p.Name, ev.PlayerName, StringComparison.OrdinalIgnoreCase));
                    card?.SetGameModeFromServer(ev.Gamemode);
                });
            }
        }

        private void OnProcessStateChanged(string slug, string state)
        {
            if (SelectedInstance != null && string.Equals(slug, SelectedInstance.Slug, StringComparison.OrdinalIgnoreCase))
            {
                PostToUi(() =>
                {
                    UpdateOnlineStatus();
                    foreach (var card in OnlinePlayerCards)
                    {
                        card.IsServerOnline = IsServerOnline;
                    }
                    foreach (var ban in BanListEntries)
                    {
                        ban.IsServerOnline = IsServerOnline;
                    }
                });
            }
        }

        private async Task SendConsoleCommand(string cmd)
        {
            if (SelectedInstance == null) return;
            bool isRunning = _processRunner.TryGetRunningInfo(SelectedInstance.Slug, out _, out string state);
            if (isRunning && (state == "Running" || state == "Online"))
            {
                await _processRunner.SendCommandAsync(SelectedInstance, cmd);
            }
        }

        private async Task WithPlayerAsync(string? name, Func<ServerInstance,string,string,Task> operation)
        {
            var instance=SelectedInstance;
            if (instance==null || string.IsNullOrWhiteSpace(name)) return;
            ActionError=string.Empty;
            if (!CommandFormatter.TryFormatPlayerName(name,instance.EngineType.ToString(),out var formatted))
            { ActionError="Choose a valid player name."; return; }
            try { await operation(instance,name.Trim(),formatted); await LoadListsAsync(); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException or JsonException)
            { ActionError=ex.Message; }
        }
        private bool Running(ServerInstance instance) =>
            _processRunner.TryGetRunningInfo(instance.Slug,out _,out var state) && state is "Running" or "Online";
        private Task KickPlayerAsync(string? username) => WithPlayerAsync(username,(_,_,player)=>SendConsoleCommand($"kick {player}"));
        private Task BanPlayerAsync(string? username) => WithPlayerAsync(username ?? NewBanPlayer,async (i,name,player)=>
        {
            const string reason="Banned by administrator";
            if (i.EngineType==EngineType.Bedrock) await _banSidecarService.AddBanAsync(i.Path,name,reason);
            else if (!Running(i)) await OfflinePlayerBanStore.ChangeAsync(i,name,reason,true,_playerService as IPlayerIdentityResolver);
            if (Running(i)) foreach(var cmd in PlayerActionCommandBuilder.BuildSubmitCommands("Ban",player,i.EngineType.ToString(),reason)) await SendConsoleCommand(cmd);
            NewBanPlayer=string.Empty;
        });
        private Task UnbanPlayerAsync(string? username) => WithPlayerAsync(username,async (i,name,player)=>
        {
            if(i.EngineType==EngineType.Bedrock) await _banSidecarService.RemoveBanAsync(i.Path,name);
            else if(!Running(i)) await OfflinePlayerBanStore.ChangeAsync(i,name,null,false,_playerService as IPlayerIdentityResolver);
            if(Running(i)) foreach(var cmd in PlayerActionCommandBuilder.BuildPardonCommands(player,i.EngineType.ToString())) await SendConsoleCommand(cmd);
        });
        private Task AddWhitelistPlayerAsync() => WithPlayerAsync(NewWhitelistPlayer,async (i,name,player)=>
        {
            await _playerService.AddWhitelistAsync(i,name);
            string cmd=i.EngineType==EngineType.Bedrock?"allowlist":"whitelist";
            await SendConsoleCommand($"{cmd} add {player}"); await SendConsoleCommand($"{cmd} reload"); NewWhitelistPlayer=string.Empty;
        });
        private Task RemoveWhitelistPlayerAsync(string? username) => WithPlayerAsync(username,async (i,name,player)=>
        {
            await _playerService.RemoveWhitelistAsync(i,name);
            string cmd=i.EngineType==EngineType.Bedrock?"allowlist":"whitelist";
            await SendConsoleCommand($"{cmd} remove {player}"); await SendConsoleCommand($"{cmd} reload");
        });
        private Task AddOpPlayerAsync() => WithPlayerAsync(NewOpPlayer,async (i,name,player)=>
        { await _playerService.AddOpAsync(i,name); await SendConsoleCommand($"op {player}"); NewOpPlayer=string.Empty; });
        private Task RemoveOpPlayerAsync(string? username) => WithPlayerAsync(username,async (i,name,player)=>
        { await _playerService.RemoveOpAsync(i,name); await SendConsoleCommand($"deop {player}"); });

        private static void PostToUi(Action action)
        {
            try
            {
                if (Dispatcher.UIThread.CheckAccess())
                {
                    action();
                }
                else
                {
                    Dispatcher.UIThread.Post(action);
                }
            }
            catch
            {
                action();
            }
        }

        private void GoBack()
        {
            var navService = App.Services?.GetService(typeof(PocketMC.App.Navigation.IAppNavigationService)) as PocketMC.App.Navigation.IAppNavigationService;
            if (navService?.CanNavigateBack == true)
            {
                navService.NavigateBack();
            }
            else if (navService != null)
            {
                navService.NavigateToDashboard();
            }
            else
            {
                var mainVM = App.Services?.GetService(typeof(MainWindowViewModel)) as MainWindowViewModel;
                var dashVM = App.Services?.GetService(typeof(DashboardViewModel)) as DashboardViewModel;
                if (mainVM != null && dashVM != null)
                {
                    mainVM.CurrentViewModel = dashVM;
                }
            }
        }

        public void Dispose()
        {
            SetRouteActive(false);
            _disposed = true;
            // Do not wait synchronously for a refresh that may resume on this UI thread.
            GC.SuppressFinalize(this);
        }
    }
}
