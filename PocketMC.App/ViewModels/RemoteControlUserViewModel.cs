using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using PocketMC.Core.Models;

namespace PocketMC.App.ViewModels;

public partial class RemoteInstanceChoice : ObservableObject
{
    public Guid Id { get; }
    public string Name { get; }
    [ObservableProperty] private bool _isAllowed;
    public RemoteInstanceChoice(ServerInstance instance, bool selected)
    { Id = instance.Id; Name = instance.Name; _isAllowed = selected; }
}

public partial class RemoteControlUserViewModel : ObservableObject
{
    private readonly Action? _onModified;
    public RemoteControlUser Model { get; }

    public string SavedUsername { get; set; } = string.Empty;

    public string PasswordHash
    {
        get => Model.PasswordHash ?? string.Empty;
        set => Model.PasswordHash = value;
    }

    [ObservableProperty]
    private string _username = string.Empty;

    [ObservableProperty]
    private string _password = string.Empty;

    [ObservableProperty]
    private bool _allowRemoteConsoleCommands;

    [ObservableProperty]
    private bool _allowRemotePlayerActions;

    [ObservableProperty]
    private bool _allowRemoteServerSettings;

    [ObservableProperty]
    private bool _allowRemoteServerAddons;

    [ObservableProperty]
    private bool _allowRemoteFileManager;

    [ObservableProperty]
    private bool _allowRemoteServerBackups;

    [ObservableProperty]
    private bool _allowAllInstances = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotEditing))]
    private bool _isEditing;

    public bool IsNotEditing => !IsEditing;

    public RemoteControlUserViewModel(RemoteControlUser model, Action? onModified = null)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        _onModified = onModified;
        _username = model.Username ?? string.Empty;
        SavedUsername = _username;
        _allowRemoteConsoleCommands = model.AllowRemoteConsoleCommands;
        _allowRemotePlayerActions = model.AllowRemotePlayerActions;
        _allowRemoteServerSettings = model.AllowRemoteServerSettings;
        _allowRemoteServerAddons = model.AllowRemoteServerAddons;
        _allowRemoteFileManager = model.AllowRemoteFileManager;
        _allowRemoteServerBackups = model.AllowRemoteServerBackups;
        _allowAllInstances = model.AllowAllInstances;
    }

    public ObservableCollection<RemoteInstanceChoice> InstanceChoices { get; } = new();
    public void SetInstances(IEnumerable<ServerInstance> instances)
    {
        InstanceChoices.Clear();
        foreach (var instance in instances)
            InstanceChoices.Add(new RemoteInstanceChoice(instance, Model.AllowedInstanceIds?.Contains(instance.Id) == true));
    }

    public void ApplyToModel()
    {
        Model.Username = Username;
        Model.AllowRemoteConsoleCommands = AllowRemoteConsoleCommands;
        Model.AllowRemotePlayerActions = AllowRemotePlayerActions;
        Model.AllowRemoteServerSettings = AllowRemoteServerSettings;
        Model.AllowRemoteServerAddons = AllowRemoteServerAddons;
        Model.AllowRemoteFileManager = AllowRemoteFileManager;
        Model.AllowRemoteServerBackups = AllowRemoteServerBackups;
        Model.AllowAllInstances = AllowAllInstances;
        var displayed = InstanceChoices.Select(c => c.Id).ToHashSet();
        var retained = (Model.AllowedInstanceIds ?? new List<Guid>()).Where(id => !displayed.Contains(id));
        Model.AllowedInstanceIds = retained.Concat(InstanceChoices.Where(c => c.IsAllowed).Select(c => c.Id)).Distinct().ToList();
        _onModified?.Invoke();
    }
}
