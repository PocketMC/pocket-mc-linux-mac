using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using PocketMC.Core.Models;
using PocketMC.Core.Services;

namespace PocketMC.App.ViewModels
{
    public partial class DashboardInstanceListViewModel : ObservableObject
    {
        private readonly IInstanceService _instanceService;

        [ObservableProperty]
        private bool _isLoading = true;

        [ObservableProperty]
        private bool _showAllInstances;

        // Replace the snapshot, never mutate an enumerator used by a running poll.
        public IReadOnlyList<InstanceCardViewModel> AllInstances { get; private set; } = Array.Empty<InstanceCardViewModel>();
        public int HiddenCount => AllInstances.Count(c => c.IsHidden);
        public string ShowAllLabel => HiddenCount == 0 ? Localization.L.T("Show All") : Localization.L.F("Show All ({0} hidden)", HiddenCount);
        public bool ShowVisibilityFilter => HiddenCount > 0 || ShowAllInstances;
        public bool HasOnlyHiddenInstances => !IsLoading && AllInstances.Count > 0 && Instances.Count == 0;
        public bool HasNoInstances => !IsLoading && AllInstances.Count == 0;

        partial void OnShowAllInstancesChanged(bool value) => ApplyFilter();
        partial void OnIsLoadingChanged(bool value) => NotifyFilterProperties();

        public ObservableCollection<InstanceCardViewModel> Instances { get; } = new();

        public DashboardInstanceListViewModel(IInstanceService instanceService)
        {
            _instanceService = instanceService;
        }

        public void RemoveCard(InstanceCardViewModel card)
        {
            AllInstances = AllInstances.Where(c => c.Id != card.Id).ToArray();
            ApplyFilter();
        }

        public async Task ToggleHiddenAsync(InstanceCardViewModel card)
        {
            if (!AllInstances.Contains(card)) return;
            bool wasHidden = card.IsHidden;
            card.SetHidden(!wasHidden);
            try
            {
                await _instanceService.SaveInstanceAsync(card.Instance);
            }
            catch
            {
                card.SetHidden(wasHidden);
                throw;
            }
            ApplyFilter();
        }

        private void ApplyFilter()
        {
            var visible = AllInstances.Where(c => ShowAllInstances || !c.IsHidden).ToList();
            if (!Instances.SequenceEqual(visible))
            {
                Instances.Clear();
                foreach (var card in visible) Instances.Add(card);
            }
            NotifyFilterProperties();
        }

        public void RefreshDisplayLanguage()
        {
            OnPropertyChanged(nameof(ShowAllLabel));
            foreach (var card in AllInstances) card.RefreshDisplayLabels();
        }

        private void NotifyFilterProperties()
        {
            OnPropertyChanged(nameof(HiddenCount));
            OnPropertyChanged(nameof(HasNoInstances));
            OnPropertyChanged(nameof(HasOnlyHiddenInstances));
            OnPropertyChanged(nameof(ShowVisibilityFilter));
            OnPropertyChanged(nameof(ShowAllLabel));
        }

        public async Task LoadInstancesAsync()
        {
            try
            {
                if (AllInstances.Count == 0)
                {
                    IsLoading = true;
                }

                var list = await _instanceService.ListInstancesAsync();

                var sorted = list
                    .OrderByDescending(m => m.PinnedAt.HasValue)
                    .ThenBy(m => m.PinnedAt)
                    .ThenByDescending(m => m.CreatedAt)
                    .ToList();

                // Synchronize collection
                var currentMap = AllInstances.ToDictionary(c => c.Id);
                var newCards = new List<InstanceCardViewModel>();

                foreach (var item in sorted)
                {
                    if (currentMap.TryGetValue(item.Id, out var existingCard))
                    {
                        existingCard.RefreshMetadata(item);
                        newCards.Add(existingCard);
                    }
                    else
                    {
                        newCards.Add(new InstanceCardViewModel(item));
                    }
                }

                AllInstances = newCards.ToArray();
                ApplyFilter();
            }
            finally
            {
                IsLoading = false;
            }
        }
    }
}
