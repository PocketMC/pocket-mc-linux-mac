using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Configuration;
using PocketMC.RemoteControl.Models;
using PocketMC.RemoteControl.Services;
using QRCoder;
using PocketMC.App.Localization;

namespace PocketMC.App.ViewModels;

public sealed partial class RemoteControlViewModel : ObservableObject, IDisposable
{
    private readonly IInstanceService? _instanceService;
    private IReadOnlyList<ServerInstance> _instanceChoices = Array.Empty<ServerInstance>();

    public sealed record RemoteAccessModeOption(RemoteAccessMode Mode, string Label);

    public static IReadOnlyList<RemoteAccessModeOption> RemoteAccessModeOptions { get; } =
    [
        new(RemoteAccessMode.LanOnly, "Local network only"),
        new(RemoteAccessMode.CloudflaredQuickTunnel, "Cloudflare Quick Tunnel"),
        new(RemoteAccessMode.PlayitHttpsTunnel, "PlayIt Premium HTTPS")
    ];

    public IReadOnlyList<RemoteAccessModeOption> AccessModes => RemoteAccessModeOptions;

    public RemoteAccessModeOption? SelectedAccessModeOption
    {
        get => AccessModes.FirstOrDefault(m => m.Mode == AccessMode);
        set
        {
            if (value != null && value.Mode != AccessMode)
            {
                AccessMode = value.Mode;
                OnPropertyChanged(nameof(SelectedAccessModeOption));
            }
        }
    }

    private readonly ISettingsService _settingsService;
    private readonly RemoteControlCoordinator _coordinator;
    private readonly RemoteAuthenticationService _authService;
    private readonly LocalNetworkAddressService _networkAddressService;
    private readonly IDialogService? _dialogService;
    private readonly DiscordAssociationService? _discord;
    [ObservableProperty] private string _discordLinkInput = string.Empty;
    [ObservableProperty] private string _discordStatus = string.Empty;
    private CancellationTokenSource? _statusCts;
    private bool _isRestarting;
    private bool _restartPending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGeneralTab))]
    [NotifyPropertyChangedFor(nameof(IsUsersTab))]
    private int _selectedTab = 0;

    public bool IsGeneralTab
    {
        get => SelectedTab == 0;
        set { if (value) SelectedTab = 0; }
    }

    public bool IsUsersTab
    {
        get => SelectedTab == 1;
        set { if (value) SelectedTab = 1; }
    }

    [ObservableProperty]
    private bool _isEnabled;

    [ObservableProperty]
    private int _port;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCloudflareMode))]
    private RemoteAccessMode _accessMode;

    public bool IsCloudflareMode => AccessMode == RemoteAccessMode.CloudflaredQuickTunnel;

    // These are global caps. An operator also needs the corresponding per-account grant.
    [ObservableProperty] private bool _allowRemoteConsoleCommands;
    [ObservableProperty] private bool _allowRemotePlayerActions;
    [ObservableProperty] private bool _allowRemoteServerSettings;
    [ObservableProperty] private bool _allowRemoteServerAddons;
    [ObservableProperty] private bool _allowRemoteFileManager;
    [ObservableProperty] private bool _allowRemoteServerBackups;
    [ObservableProperty]
    private bool _restoreCloudflareDashboardOnLaunch;

    [ObservableProperty]
    private bool _requireAuthentication;

    [ObservableProperty]
    private string? _username;

    [ObservableProperty]
    private string _password = string.Empty;

    [ObservableProperty]
    private bool _isAdminCredentialsExpanded;

    public bool IsPasswordSet => !string.IsNullOrEmpty(_settingsService.Settings.RemoteControl.PasswordHash);
    public bool IsPasswordNotSet => string.IsNullOrEmpty(_settingsService.Settings.RemoteControl.PasswordHash);
    public bool IsUsernameNotSet => string.IsNullOrEmpty(_settingsService.Settings.RemoteControl.Username);
    public bool IsOwnerSetupVisible => RequireAuthentication && IsPasswordNotSet;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDiscordNotLinked))]
    private bool _isDiscordLinked;

    public bool IsDiscordNotLinked => !IsDiscordLinked;

    [ObservableProperty]
    private bool _enableDiscordNotifications;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusText))]
    private string _statusText = string.Empty;

    public bool HasStatusText => !string.IsNullOrWhiteSpace(StatusText);

    [ObservableProperty]
    private bool _isStatusError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLocalUrl))]
    private string? _localUrl;

    public bool HasLocalUrl => !string.IsNullOrEmpty(LocalUrl);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPublicUrl))]
    [NotifyPropertyChangedFor(nameof(IsPublicUrlCardVisible))]
    private string? _publicUrl;

    public bool HasPublicUrl => !string.IsNullOrEmpty(PublicUrl);

    [ObservableProperty]
    private string _publicUrlProviderName = "Cloudflare";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPublicUrlCardVisible))]
    private bool _isLoadingPublicUrl;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPublicUrlError))]
    [NotifyPropertyChangedFor(nameof(IsPublicUrlCardVisible))]
    private string? _publicUrlErrorText;

    public bool HasPublicUrlError => !string.IsNullOrEmpty(PublicUrlErrorText);

    public bool IsPublicUrlCardVisible => HasPublicUrl || IsLoadingPublicUrl || HasPublicUrlError;

    [ObservableProperty]
    private Bitmap? _localQrImage;

    [ObservableProperty]
    private Bitmap? _publicQrImage;

    [ObservableProperty]
    private bool _isLocalQrVisible;

    [ObservableProperty]
    private bool _isPublicQrVisible;

    public ObservableCollection<RemoteControlUserViewModel> Users { get; } = new();

    [ObservableProperty]
    private RemoteControlUserViewModel? _selectedUser;

    public RemoteControlViewModel(
        ISettingsService settingsService,
        RemoteControlCoordinator coordinator,
        RemoteAuthenticationService authService,
        LocalNetworkAddressService networkAddressService,
        IDialogService? dialogService = null, IInstanceService? instanceService = null, DiscordAssociationService? discord = null)
    {
        _settingsService = settingsService;
        _instanceService = instanceService;
        _discord = discord;
        _coordinator = coordinator;
        _authService = authService;
        _networkAddressService = networkAddressService;
        _dialogService = dialogService;

        var remote = _settingsService.Settings.RemoteControl;
        _isEnabled = remote.Enabled;
        _port = remote.Port <= 0 ? 25580 : remote.Port;
        _allowRemoteConsoleCommands = remote.AllowRemoteConsoleCommands;
        _allowRemotePlayerActions = remote.AllowRemotePlayerActions;
        _allowRemoteServerSettings = remote.AllowRemoteServerSettings;
        _allowRemoteServerAddons = remote.AllowRemoteServerAddons;
        _allowRemoteFileManager = remote.AllowRemoteFileManager;
        _allowRemoteServerBackups = remote.AllowRemoteServerBackups;
        _requireAuthentication = remote.RequireAuthentication;
        _username = remote.Username;
        _accessMode = remote.AccessMode;
        _restoreCloudflareDashboardOnLaunch = remote.RestoreCloudflareDashboardOnLaunch;

        _isDiscordLinked = discord?.IsLinked == true;
        if (!_isDiscordLinked && !string.IsNullOrEmpty(_settingsService.Settings.DiscordUserId))
            _discordStatus = L.T("Reconnect using /link to authorize this device.");
        _enableDiscordNotifications = _isDiscordLinked && _settingsService.Settings.EnableDiscordNotifications;

        if (remote.Users != null)
        {
            foreach (var user in remote.Users)
            {
                Users.Add(new RemoteControlUserViewModel(user));
            }
        }

        UpdateStatus();
    }

    partial void OnIsEnabledChanged(bool value)
    {
        if (value && RequireAuthentication && (IsPasswordNotSet || IsUsernameNotSet))
        {
            _ = HandleEnableWithCredentialsPromptAsync();
        }
        else
        {
            SaveAndRestart();
        }
    }

    private async Task HandleEnableWithCredentialsPromptAsync()
    {
        if (_dialogService == null)
        {
            SaveAndRestart();
            return;
        }

        bool askUsername = IsUsernameNotSet;
        bool askPassword = IsPasswordNotSet;

        while (true)
        {
            var result = await _dialogService.PromptCredentialsAsync(
                "Setup Admin Credentials",
                "Remote Control requires authentication to be secure. Set up the owner account to continue. Cancel leaves Remote Control off.",
                askUsername,
                askPassword);

            if (result.Username == null && result.Password == null)
            {
                IsEnabled = false;
                break;
            }

            if ((askUsername && string.IsNullOrWhiteSpace(result.Username)) ||
                (askPassword && string.IsNullOrWhiteSpace(result.Password)))
            {
                _dialogService.ShowMessage("Invalid Input", "Username and password cannot be empty. Please enter valid credentials.", DialogType.Warning);
                continue;
            }

            if (askUsername) Username = result.Username;
            if (askPassword) Password = result.Password!;
            SaveCredentials();
            SaveAndRestart();
            break;
        }
    }

    partial void OnRestoreCloudflareDashboardOnLaunchChanged(bool value)
    {
        _settingsService.Settings.RemoteControl.RestoreCloudflareDashboardOnLaunch = value;
        _settingsService.Save();
    }

    partial void OnPortChanged(int value)
    {
        SaveAndRestart();
    }

    partial void OnAccessModeChanged(RemoteAccessMode value)
    {
        OnPropertyChanged(nameof(SelectedAccessModeOption));
        SaveAndRestart();
    }

    partial void OnAllowRemoteConsoleCommandsChanged(bool value) { _settingsService.Settings.RemoteControl.AllowRemoteConsoleCommands = value; _settingsService.Save(); }
    partial void OnAllowRemotePlayerActionsChanged(bool value) { _settingsService.Settings.RemoteControl.AllowRemotePlayerActions = value; _settingsService.Save(); }
    partial void OnAllowRemoteServerSettingsChanged(bool value) { _settingsService.Settings.RemoteControl.AllowRemoteServerSettings = value; _settingsService.Save(); }
    partial void OnAllowRemoteServerAddonsChanged(bool value) { _settingsService.Settings.RemoteControl.AllowRemoteServerAddons = value; _settingsService.Save(); }
    partial void OnAllowRemoteFileManagerChanged(bool value) { _settingsService.Settings.RemoteControl.AllowRemoteFileManager = value; _settingsService.Save(); }
    partial void OnAllowRemoteServerBackupsChanged(bool value) { _settingsService.Settings.RemoteControl.AllowRemoteServerBackups = value; _settingsService.Save(); }

    partial void OnRequireAuthenticationChanged(bool value)
    {
        if (value)
        {
            _settingsService.Settings.RemoteControl.SecurityStamp = Guid.NewGuid().ToString();
        }
        SaveAndRestart();
        OnPropertyChanged(nameof(IsOwnerSetupVisible));
    }

    partial void OnEnableDiscordNotificationsChanged(bool value)
    {
        _settingsService.Settings.EnableDiscordNotifications = value;
        _settingsService.Save();
    }

    [RelayCommand]
    private void SaveCredentials()
    {
        if (string.IsNullOrWhiteSpace(Username) && string.IsNullOrWhiteSpace(Password))
        {
            Username = string.Empty;
            Password = string.Empty;
            _settingsService.Settings.RemoteControl.Username = null;
            _settingsService.Settings.RemoteControl.PasswordHash = null;
            _settingsService.Settings.RemoteControl.SecurityStamp = Guid.NewGuid().ToString();

            _settingsService.Save();
            OnPropertyChanged(nameof(IsPasswordSet));
            OnPropertyChanged(nameof(IsPasswordNotSet));
            OnPropertyChanged(nameof(IsOwnerSetupVisible));
            SetStatus("Admin credentials cleared successfully.", false);
            IsAdminCredentialsExpanded = false;
            return;
        }

        if (string.IsNullOrWhiteSpace(Username))
        {
            SetStatus("Username cannot be empty.", true);
            Username = _settingsService.Settings.RemoteControl.Username ?? "";
            return;
        }

        var trimmedAdminUsername = Username.Trim();

        if (Users.Any(u => string.Equals(u.Username?.Trim(), trimmedAdminUsername, StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus("Admin username cannot be the same as an existing sub-user username.", true);
            Username = _settingsService.Settings.RemoteControl.Username ?? "";
            return;
        }

        if (string.IsNullOrWhiteSpace(Password))
        {
            if (!string.IsNullOrEmpty(_settingsService.Settings.RemoteControl.PasswordHash))
            {
                Username = trimmedAdminUsername;
                _settingsService.Settings.RemoteControl.Username = trimmedAdminUsername;
                _settingsService.Settings.RemoteControl.SecurityStamp = Guid.NewGuid().ToString();
                _settingsService.Save();
                OnPropertyChanged(nameof(IsPasswordSet));
                OnPropertyChanged(nameof(IsPasswordNotSet));
                OnPropertyChanged(nameof(IsOwnerSetupVisible));
                SetStatus("Admin username updated successfully.", false);
                IsAdminCredentialsExpanded = false;
                return;
            }

            SetStatus("Password cannot be empty.", true);
            return;
        }

        Username = trimmedAdminUsername;
        _settingsService.Settings.RemoteControl.Username = trimmedAdminUsername;
        _settingsService.Settings.RemoteControl.PasswordHash = _authService.HashPassword(Password);
        Password = string.Empty;
        _settingsService.Settings.RemoteControl.SecurityStamp = Guid.NewGuid().ToString();

        _settingsService.Save();
        OnPropertyChanged(nameof(IsPasswordSet));
        OnPropertyChanged(nameof(IsPasswordNotSet));
        OnPropertyChanged(nameof(IsOwnerSetupVisible));
        SetStatus("Admin credentials saved successfully.", false);
        IsAdminCredentialsExpanded = false;
    }

    public async Task RefreshInstanceChoicesAsync()
    {
        if (_instanceService == null) return;
        try
        {
            _instanceChoices = (await _instanceService.ListInstancesAsync()).ToArray();
            foreach (var user in Users) user.SetInstances(_instanceChoices);
        }
        catch (Exception) { SetStatus("Couldn't load the servers. Existing access has not changed.", true); }
    }

    [RelayCommand]
    private void AddUser()
    {
        var user = new RemoteControlUser
        {
            Username = $"User_{Users.Count + 1}"
        };
        var userVm = new RemoteControlUserViewModel(user) { IsEditing = true };
        userVm.SetInstances(_instanceChoices);
        Users.Add(userVm);
        SelectedUser = userVm;
    }

    [RelayCommand]
    private async Task RemoveUser(RemoteControlUserViewModel? user)
    {
        if (user == null) return;

        if (_dialogService != null)
        {
            var result = await _dialogService.ShowDialogAsync(
                "Remove User",
                $"Are you sure you want to remove the user '{user.Username}'? This action cannot be undone.",
                DialogType.Warning,
                true,
                "Remove",
                "Cancel");

            if (result != DialogResult.Ok && result != DialogResult.Yes)
            {
                return;
            }
        }

        Users.Remove(user);
        SaveSettings();
        SetStatus($"User '{user.Username}' removed successfully.", false);
    }

    [RelayCommand]
    private void SaveUser(RemoteControlUserViewModel? user)
    {
        if (user == null) return;

        if (string.IsNullOrWhiteSpace(user.Username))
        {
            SetStatus("Username cannot be empty.", true);
            if (string.IsNullOrEmpty(user.PasswordHash))
            {
                Users.Remove(user);
            }
            else
            {
                user.Username = user.SavedUsername;
                user.Model.Username = user.SavedUsername;
            }
            return;
        }

        var trimmedUsername = user.Username.Trim();

        var adminUser = _settingsService.Settings.RemoteControl.Username;
        if (!string.IsNullOrEmpty(adminUser) && string.Equals(trimmedUsername, adminUser.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            SetStatus("Sub-user username cannot be the same as the admin username.", true);
            if (string.IsNullOrEmpty(user.PasswordHash))
            {
                Users.Remove(user);
            }
            else
            {
                user.Username = user.SavedUsername;
                user.Model.Username = user.SavedUsername;
            }
            return;
        }

        if (Users.Any(u => u != user && string.Equals(u.Username?.Trim(), trimmedUsername, StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus($"User '{trimmedUsername}' already exists.", true);
            if (string.IsNullOrEmpty(user.PasswordHash))
            {
                Users.Remove(user);
            }
            else
            {
                user.Username = user.SavedUsername;
                user.Model.Username = user.SavedUsername;
            }
            return;
        }

        if (string.IsNullOrWhiteSpace(user.Password))
        {
            if (!string.IsNullOrEmpty(user.PasswordHash))
            {
                user.Username = trimmedUsername;
                user.SavedUsername = trimmedUsername;
                user.ApplyToModel();
                user.IsEditing = false;
                if (!SaveSettings()) return;
                SetStatus($"User '{user.Username}' updated successfully.", false);
                return;
            }

            SetStatus("Password is required to save credentials.", true);
            return;
        }

        var hashed = _authService.HashPassword(user.Password);
        user.Username = trimmedUsername;
        user.SavedUsername = trimmedUsername;
        user.PasswordHash = hashed;
        user.Password = "";
        user.ApplyToModel();
        user.IsEditing = false;

        if (!SaveSettings()) return;
        SetStatus($"User '{user.Username}' credentials saved successfully.", false);
    }

    public bool SaveSettings()
    {
        var settings = _settingsService.Settings;
        if (Port <= 0 || Port > 65535)
        {
            SetStatus("Remote Control port must be between 1 and 65535.", true);
            return false;
        }

        settings.RemoteControl.Enabled = IsEnabled;
        settings.RemoteControl.Port = Port;
        settings.RemoteControl.AccessMode = AccessMode;
        settings.RemoteControl.TunnelProviderId = AccessMode switch
        {
            RemoteAccessMode.CloudflaredQuickTunnel => "cloudflared-quick",
            RemoteAccessMode.PlayitHttpsTunnel => "playit-https",
            _ => "none"
        };
        settings.RemoteControl.RequireAuthentication = RequireAuthentication;

        if (!string.IsNullOrWhiteSpace(Username))
        {
            settings.RemoteControl.Username = Username.Trim();
        }

        settings.RemoteControl.Users = Users.Select(u => u.Model).ToList();
        _settingsService.Save();

        OnPropertyChanged(nameof(IsPasswordSet));
        OnPropertyChanged(nameof(IsPasswordNotSet));
        OnPropertyChanged(nameof(IsOwnerSetupVisible));
        return true;
    }

    public async void SaveAndRestart()
    {
        if (!SaveSettings()) return;
        if (_isRestarting) { _restartPending = true; return; }

        _isRestarting = true;
        SetStatus(string.Empty, false);

        try
        {
            if (IsEnabled)
            {
                IsLoadingPublicUrl = AccessMode != RemoteAccessMode.LanOnly;
                PublicUrlErrorText = null;
                PublicUrl = null;
                PublicUrlProviderName = AccessMode switch
                {
                    RemoteAccessMode.CloudflaredQuickTunnel => "Cloudflare",
                    RemoteAccessMode.PlayitHttpsTunnel => "PlayIt",
                    _ => "Remote"
                };
                await _coordinator.RestartAllAsync();
            }
            else
            {
                await _coordinator.StopAllAsync();
            }
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, true);
        }
        finally
        {
            _isRestarting = false;
            if (_restartPending)
            {
                _restartPending = false;
                SaveAndRestart();
            }
            else UpdateStatus();
        }
    }

    private void UpdateStatus()
    {
        RemoteDashboardStatus status = _coordinator.GetStatus();
        LocalUrl = status.LocalUrls.FirstOrDefault();

        PublicUrlProviderName = AccessMode switch
        {
            RemoteAccessMode.CloudflaredQuickTunnel => "Cloudflare",
            RemoteAccessMode.PlayitHttpsTunnel => "PlayIt",
            _ => "Remote"
        };
        PublicUrl = status.PublicUrl;
        PublicUrlErrorText = status.TunnelError;
        IsLoadingPublicUrl = false;

        LocalQrImage = GenerateQrCode(LocalUrl);
        PublicQrImage = GenerateQrCode(PublicUrl);

        if (string.IsNullOrEmpty(LocalUrl))
        {
            IsLocalQrVisible = false;
        }
        if (string.IsNullOrEmpty(PublicUrl))
        {
            IsPublicQrVisible = false;
        }
    }

    private static Bitmap? GenerateQrCode(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            using var qrGenerator = new QRCodeGenerator();
            using var qrCodeData = qrGenerator.CreateQrCode(text, QRCodeGenerator.ECCLevel.Q);
            using var qrCode = new PngByteQRCode(qrCodeData);
            byte[] qrCodeBytes = qrCode.GetGraphic(10);

            using var ms = new MemoryStream(qrCodeBytes);
            return new Bitmap(ms);
        }
        catch
        {
            return null;
        }
    }

    private void SetStatus(string message, bool isError, int autoDismissSeconds = 5)
    {
        _statusCts?.Cancel();
        _statusCts?.Dispose();
        _statusCts = null;

        StatusText = message;
        IsStatusError = isError;

        if (!string.IsNullOrEmpty(message) && autoDismissSeconds > 0)
        {
            var cts = new CancellationTokenSource();
            _statusCts = cts;
            _ = ClearStatusAfterDelayAsync(cts.Token, autoDismissSeconds);
        }
    }

    private async Task ClearStatusAfterDelayAsync(CancellationToken token, int seconds)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds), token);
            if (!token.IsCancellationRequested)
            {
                StatusText = string.Empty;
                IsStatusError = false;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private void ToggleLocalQr()
    {
        IsLocalQrVisible = !IsLocalQrVisible;
    }

    [RelayCommand]
    private void TogglePublicQr()
    {
        IsPublicQrVisible = !IsPublicQrVisible;
    }

    [RelayCommand]
    private async Task CopyLocalUrlAsync()
    {
        if (!string.IsNullOrEmpty(LocalUrl))
        {
            await SetClipboardTextAsync(LocalUrl);
        }
    }

    [RelayCommand]
    private async Task CopyPublicUrlAsync()
    {
        if (!string.IsNullOrEmpty(PublicUrl))
        {
            await SetClipboardTextAsync(PublicUrl);
        }
    }

    private static async Task SetClipboardTextAsync(string text)
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow?.Clipboard != null)
        {
            await desktop.MainWindow.Clipboard.SetTextAsync(text);
        }
    }

    [RelayCommand]
    private Task LinkDiscordAsync()
    {
        var input = DiscordLinkInput.Trim();
        DiscordLinkInput = string.Empty;
        return ConfirmDiscordAssociationAsync(input);
    }

    public async Task ConfirmDiscordAssociationAsync(string input)
    {
        if (_discord == null || _dialogService == null) return;
        var result = await _discord.LinkAsync(input, async (userId, host) =>
            await _dialogService.ShowDialogAsync(L.T("Authorize Discord link?"),
                L.F("Ask {0} to assign the PocketMC role to Discord account {1}? Only continue if this is your account. Dashboard direct messages stay off until you choose to enable them.", host, userId),
                DialogType.Question, primaryButtonText: L.T("Link this account"), secondaryButtonText: L.T("Cancel")) == DialogResult.Yes);
        IsDiscordLinked = _discord.IsLinked;
        EnableDiscordNotifications = IsDiscordLinked && _settingsService.Settings.EnableDiscordNotifications;
        DiscordStatus = result switch
        {
            DiscordLinkResult.Linked => L.T("Account linked. You can now turn on dashboard direct messages."),
            DiscordLinkResult.Declined => L.T("Link cancelled. Your account settings did not change."),
            DiscordLinkResult.Invalid => L.T("Not a valid PocketMC bot link. Get a fresh link with /link."),
            DiscordLinkResult.Busy => L.T("Another Discord account action is in progress."),
            DiscordLinkResult.LocalSaveFailed => L.T("The bot accepted the role, but this device could not save the new link."),
            _ => L.T("Could not complete the link. Check your connection and get a fresh /link if needed.")
        };
    }

    [RelayCommand]
    private async Task UnlinkDiscordAsync()
    {
        if (_discord == null || _dialogService == null) return;
        if (await _dialogService.ShowDialogAsync(L.T("Forget Discord link?"),
            L.T("Stop dashboard messages and remove this device’s saved connection? Your role on Discord will not change."),
            DialogType.Question, primaryButtonText: L.T("Forget link"), secondaryButtonText: L.T("Cancel")) != DialogResult.Yes) return;
        try
        {
            await _discord.UnlinkAsync();
            IsDiscordLinked = false;
            EnableDiscordNotifications = false;
            DiscordStatus = L.T("Discord link removed from this device.");
        }
        catch { DiscordStatus = L.T("Could not save the change. Your link has not been removed."); }
    }

    [RelayCommand]
    private void JoinDiscord()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = AppUrls.DiscordInvite,
                UseShellExecute = true
            });
        }
        catch
        {
        }
    }

    [RelayCommand]
    private void NavigateBack()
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
    }

    public void Dispose()
    {
        _statusCts?.Cancel();
        _statusCts?.Dispose();
        _statusCts = null;
    }
}
