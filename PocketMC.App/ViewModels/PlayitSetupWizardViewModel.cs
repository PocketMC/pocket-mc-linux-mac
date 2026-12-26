using System;
using System.Threading;
using System.Threading.Tasks;
using PocketMC.App.Localization;
using PocketMC.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PocketMC.Core.Services;
using PocketMC.RemoteControl.Tunnels;
using Microsoft.Extensions.DependencyInjection;

namespace PocketMC.App.ViewModels;

public partial class PlayitSetupWizardViewModel : ObservableObject
{
    private readonly PlayitPartnerProvisioningClient _provisioningClient;
    private readonly ISettingsService _settingsService;
    private CancellationTokenSource? _submissionCancellation;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStep0))]
    [NotifyPropertyChangedFor(nameof(IsStep1))]
    [NotifyPropertyChangedFor(nameof(IsStep2))]
    [NotifyPropertyChangedFor(nameof(IsStep3))]
    private int _currentStep;

    public bool IsStep0 => CurrentStep == 0;
    public bool IsStep1 => CurrentStep == 1;
    public bool IsStep2 => CurrentStep == 2;
    public bool IsStep3 => CurrentStep == 3;

    [ObservableProperty]
    private string _setupCode = "";

    [ObservableProperty]
    private string _errorMessage = "";

    [ObservableProperty]
    private string _agentId = "";

    [ObservableProperty]
    private bool _isConnecting;

    public event Action? RequestClose;

    public PlayitSetupWizardViewModel() : this(new PlayitPartnerProvisioningClient(), App.Services.GetRequiredService<ISettingsService>()) { }

    public PlayitSetupWizardViewModel(PlayitPartnerProvisioningClient provisioningClient, ISettingsService settingsService)
    {
        _provisioningClient = provisioningClient;
        _settingsService = settingsService;
        _currentStep = 1;
    }

    [RelayCommand]
    private void OpenSetupPage()
    {
        try
        {
            var uri = _provisioningClient.GetSetupPageUri();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true
            });
            CurrentStep = 2; // Auto advance to pasting step
        }
        catch (Exception)
        {
            ErrorMessage = L.T("Could not open the Playit website. Open playit.gg in your browser.");
            CurrentStep = 0;
        }
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (IsConnecting) return;
        if (string.IsNullOrWhiteSpace(SetupCode))
        {
            ErrorMessage = L.T("Enter a Playit setup code first.");
            CurrentStep = 0;
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _submissionCancellation = cancellation;
        IsConnecting = true;
        ErrorMessage = "";
        var code = SetupCode;
        SetupCode = "";
        try
        {
            var result = await _provisioningClient.CreateAgentAsync(code, cancellation.Token);
            if (result.Success && result.Response != null)
            {
                // Do not mutate a previous linked connection. Preserve it on failed persistence.
                var previous = _settingsService.Settings.PlayitPartnerConnection;
                _settingsService.Settings.PlayitPartnerConnection = new PlayitPartnerConnection
                {
                    SecretKey = result.Response.AgentSecretKey,
                    ClaimCode = null,
                    IsConfirmed = true,
                    AgentId = result.Response.AgentId
                };
                try { _settingsService.Save(); }
                catch
                {
                    _settingsService.Settings.PlayitPartnerConnection = previous;
                    ErrorMessage = L.T("The Playit agent was created but could not be saved. Check your Playit dashboard before generating another code.");
                    CurrentStep = 0;
                    return;
                }
                AgentId = result.Response.AgentId;
                CurrentStep = 3;
            }
            else
            {
                ErrorMessage = L.T(PlayitPartnerProvisioningClient.MessageFor(result.Failure));
                if (!string.IsNullOrEmpty(result.RequestId))
                    ErrorMessage += "\n" + L.F("Request ID: {0}", result.RequestId);
                CurrentStep = 0;
            }
        }
        catch (Exception)
        {
            // Never expose a raw exception that could embed credentials or a setup code.
            ErrorMessage = L.T(PlayitPartnerProvisioningClient.MessageFor(ProvisioningFailure.OutcomeUnknown));
            CurrentStep = 0;
        }
        finally
        {
            _submissionCancellation = null;
            IsConnecting = false;
        }
    }

    public void CancelSubmission() => _submissionCancellation?.Cancel();

    [RelayCommand]
    private void Cancel()
    {
        if (IsConnecting) { CancelSubmission(); return; }
        SetupCode = "";
        RequestClose?.Invoke();
    }

    [RelayCommand]
    private void Finish() => RequestClose?.Invoke();

    [RelayCommand]
    private void Retry()
    {
        if (IsConnecting) return;
        SetupCode = "";
        CurrentStep = 1; // Never automatically resubmit a possibly consumed code.
    }

    [RelayCommand]
    private void OpenDashboard() => OpenSafeUrl(new Uri("https://playit.gg/account"));

    [RelayCommand]
    private void OpenStandalone() => OpenSafeUrl(_provisioningClient.GetStandaloneDownloadUri());

    private void OpenSafeUrl(Uri uri)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            { FileName = uri.AbsoluteUri, UseShellExecute = true });
        }
        catch (Exception)
        {
            ErrorMessage = L.T("Could not open the Playit website. Open playit.gg in your browser.");
            CurrentStep = 0;
        }
    }
}
