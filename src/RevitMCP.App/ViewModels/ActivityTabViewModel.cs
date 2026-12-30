using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using RevitMCP.App.Services;
using RevitMCP.Shared.Activity;
using RevitMCP.Shared.Session;

namespace RevitMCP.App.ViewModels
{
    public sealed record ProjectFilterItem(
        string Key,
        string Title,
        string? Version,
        string? UiState,
        bool IsActive);

    public sealed class ActivityTabViewModel : ViewModelBase
    {
        public const int MaxInMemoryActivities = 250;

        private readonly List<ActivityEvent> _activities = new();
        private readonly Dictionary<string, ActivityItemViewModel> _itemById = new(StringComparer.Ordinal);
        private string _filter = "all";
        private string? _selectedProjectKey;
        private bool _isEmpty = true;
        private bool _hasProjects;
        private bool _useComboSelector;
        private string _emptyText = string.Empty;
        private string _clearButtonText = string.Empty;
        private ProjectFilterItemViewModel? _selectedProjectItem;
        private bool _isProjectDropDownOpen;
        private bool _isSyncingProjectSelection;

        private Action<string?>? _onProjectSelected;
        private Action<string>? _onFilterChanged;
        private Action? _onClearRequested;

        public ActivityTabViewModel()
        {
            SetFilterCommand = new RelayCommand<string>(filter =>
            {
                if (string.IsNullOrWhiteSpace(filter)) return;
                Filter = filter;
                _onFilterChanged?.Invoke(filter);
            });

            ClearCommand = new RelayCommand(() => _onClearRequested?.Invoke());
        }

        public ObservableCollection<ActivityItemViewModel> FilteredItems { get; } = new();
        public ObservableCollection<ProjectFilterItemViewModel> ProjectItems { get; } = new();

        public void NotifyThemeChanged()
        {
            foreach (ActivityItemViewModel item in FilteredItems) item.NotifyThemeChanged();
            foreach (ProjectFilterItemViewModel project in ProjectItems) project.NotifyThemeChanged();
        }

        public ICommand SetFilterCommand { get; }
        public ICommand ClearCommand { get; }

        public bool IsProjectDropDownOpen
        {
            get => _isProjectDropDownOpen;
            set => SetProperty(ref _isProjectDropDownOpen, value);
        }

        public ProjectFilterItemViewModel? SelectedProjectItem
        {
            get => _selectedProjectItem;
            set
            {
                if (SetProperty(ref _selectedProjectItem, value) && !_isSyncingProjectSelection && UseComboSelector && value != null)
                {
                    _onProjectSelected?.Invoke(value.Key);
                }
            }
        }

        public void BindHost(Action<string?> onProjectSelected, Action<string> onFilterChanged, Action onClearRequested)
        {
            _onProjectSelected = onProjectSelected ?? throw new ArgumentNullException(nameof(onProjectSelected));
            _onFilterChanged = onFilterChanged ?? throw new ArgumentNullException(nameof(onFilterChanged));
            _onClearRequested = onClearRequested ?? throw new ArgumentNullException(nameof(onClearRequested));
        }

        public IReadOnlyList<ActivityEvent> Activities => _activities;
        public string Filter
        {
            get => _filter;
            set
            {
                if (SetProperty(ref _filter, value))
                {
                    OnPropertyChanged(nameof(FilterAllSelected));
                    OnPropertyChanged(nameof(FilterRunningSelected));
                    OnPropertyChanged(nameof(FilterErrorsSelected));
                }
            }
        }

        public bool FilterAllSelected => string.Equals(_filter, "all", StringComparison.OrdinalIgnoreCase);
        public bool FilterRunningSelected => string.Equals(_filter, "running", StringComparison.OrdinalIgnoreCase);
        public bool FilterErrorsSelected => string.Equals(_filter, "errors", StringComparison.OrdinalIgnoreCase);

        public string? SelectedProjectKey
        {
            get => _selectedProjectKey;
            set => SetProperty(ref _selectedProjectKey, value);
        }

        public bool IsEmpty
        {
            get => _isEmpty;
            private set
            {
                if (SetProperty(ref _isEmpty, value)) OnPropertyChanged(nameof(HasItems));
            }
        }

        public bool HasItems => !_isEmpty;
        public bool HasProjects { get => _hasProjects; private set => SetProperty(ref _hasProjects, value); }
        public bool UseComboSelector
        {
            get => _useComboSelector;
            private set
            {
                if (SetProperty(ref _useComboSelector, value)) OnPropertyChanged(nameof(UseChipSelector));
            }
        }
        public bool UseChipSelector => _hasProjects && !_useComboSelector;

        public string EmptyText { get => _emptyText; set => SetProperty(ref _emptyText, value); }
        public string ClearButtonText { get => _clearButtonText; set => SetProperty(ref _clearButtonText, value); }

        public string LastProjectSelectorSignature { get; set; } = string.Empty;
        public string LastActiveProjectsSignature { get; set; } = string.Empty;

        public void LoadHistory(IReadOnlyList<RevitSessionInfo> liveSessions, IEnumerable<ActivityEvent> recentEvents)
        {
            _activities.Clear();
            var alivePids = new HashSet<int>(liveSessions.Select(s => s.ProcessId));
            if (alivePids.Count == 0) return;

            var loaded = recentEvents
                .Where(e => e.ProcessId.HasValue && alivePids.Contains(e.ProcessId.Value))
                .Reverse();

            _activities.AddRange(loaded);
        }

        /// <summary>
        /// Inserts or updates a live activity event.
        /// Returns <c>true</c> if an already-running event received an in-place progress update.
        /// </summary>
        public bool PushLive(ActivityEvent ev)
        {
            int existingIdx = _activities.FindIndex(a => string.Equals(a.Id, ev.Id, StringComparison.Ordinal));
            bool wasRunning = existingIdx >= 0 &&
                string.Equals(_activities[existingIdx].Status, ActivityStatuses.Running, StringComparison.OrdinalIgnoreCase);

            if (existingIdx >= 0)
            {
                _activities[existingIdx] = ev;
            }
            else
            {
                _activities.Insert(0, ev);
                if (_activities.Count > MaxInMemoryActivities)
                {
                    _activities.RemoveAt(_activities.Count - 1);
                }
            }

            return wasRunning &&
                   string.Equals(ev.Status, ActivityStatuses.Running, StringComparison.OrdinalIgnoreCase);
        }

        public bool TryUpdateLiveItemInPlace(
            ActivityEvent ev,
            string lang,
            IReadOnlyList<RevitSessionInfo> sessions,
            Func<int, List<long>, Task>? onSelectInRevit = null,
            Action<Exception>? onError = null)
        {
            if (_itemById.TryGetValue(ev.Id, out ActivityItemViewModel? item))
            {
                item.UpdateFrom(ev, lang, sessions, onSelectInRevit, onError);
                return true;
            }
            return false;
        }

        public void SyncFilteredItems(
            string lang,
            IReadOnlyList<RevitSessionInfo> sessions,
            Func<int, List<long>, Task>? onSelectInRevit = null,
            Action<Exception>? onError = null)
        {
            List<ActivityEvent> filtered = GetFilteredActivities();
            EmptyText = AppStrings.Get("Activity.Empty", lang);
            ClearButtonText = AppStrings.Get(_selectedProjectKey != null ? "Activity.ClearProject" : "Activity.ClearAll", lang);

            var activeIds = new HashSet<string>(filtered.Select(e => e.Id), StringComparer.Ordinal);
            foreach (string stale in _itemById.Keys.Where(id => !activeIds.Contains(id)).ToList())
            {
                _itemById.Remove(stale);
            }

            FilteredItems.Clear();
            foreach (ActivityEvent ev in filtered)
            {
                if (!_itemById.TryGetValue(ev.Id, out ActivityItemViewModel? vm))
                {
                    vm = new ActivityItemViewModel(ev.Id);
                    _itemById[ev.Id] = vm;
                }
                vm.UpdateFrom(ev, lang, sessions, onSelectInRevit, onError);
                FilteredItems.Add(vm);
            }

            IsEmpty = FilteredItems.Count == 0;
        }

        public void SyncProjectItems(IReadOnlyList<RevitSessionInfo> sessions, string lang, Action<string?> onSelect)
        {
            List<ProjectFilterItem> ordered = BuildProjectItems(sessions);
            ClearButtonText = AppStrings.Get(_selectedProjectKey != null ? "Activity.ClearProject" : "Activity.ClearAll", lang);

            if (ordered.Count == 0)
            {
                HasProjects = false;
                UseComboSelector = false;
                OnPropertyChanged(nameof(UseChipSelector));
                _isSyncingProjectSelection = true;
                try
                {
                    ProjectItems.Clear();
                    SelectedProjectItem = null;
                }
                finally
                {
                    _isSyncingProjectSelection = false;
                }
                return;
            }

            string signature = BuildProjectSelectorSignature(lang, ordered);
            HasProjects = true;
            bool isCombo = ordered.Count > 3;
            UseComboSelector = isCombo;
            OnPropertyChanged(nameof(UseChipSelector));

            if (string.Equals(signature, LastProjectSelectorSignature, StringComparison.Ordinal))
            {
                SyncSelectedProjectItem();
                return;
            }

            LastProjectSelectorSignature = signature;
            _isSyncingProjectSelection = true;
            try
            {
                ProjectItems.Clear();

                string allLabel = isCombo
                    ? $"{AppStrings.Get("Activity.AllProjects", lang)} ({ordered.Count})"
                    : AppStrings.Get("Activity.AllProjects", lang);
                ProjectItems.Add(new ProjectFilterItemViewModel(null, allLabel, "MdOnSurfaceMuted", showDot: false, _selectedProjectKey == null, onSelect));

                foreach (ProjectFilterItem p in ordered)
                {
                    string dotKey = !p.IsActive
                        ? "MdOnSurfaceMuted"
                        : p.UiState switch
                        {
                            RevitUiStates.Ready => "MdSuccess",
                            RevitUiStates.InSketchMode or RevitUiStates.Processing => "MdWarning",
                            _ => "MdError"
                        };

                    string label = string.IsNullOrWhiteSpace(p.Version) ? p.Title : $"{p.Title} · R{p.Version}";
                    bool selected = string.Equals(_selectedProjectKey, p.Key, StringComparison.OrdinalIgnoreCase);
                    ProjectItems.Add(new ProjectFilterItemViewModel(p.Key, label, dotKey, showDot: true, selected, onSelect));
                }

                SelectedProjectItem = ProjectItems.FirstOrDefault(p => p.IsSelected) ?? ProjectItems.FirstOrDefault();
            }
            finally
            {
                _isSyncingProjectSelection = false;
            }
        }

        private void SyncSelectedProjectItem()
        {
            if (!UseComboSelector) return;
            _isSyncingProjectSelection = true;
            try
            {
                SelectedProjectItem = ProjectItems.FirstOrDefault(p => p.IsSelected) ?? ProjectItems.FirstOrDefault();
            }
            finally
            {
                _isSyncingProjectSelection = false;
            }
        }

        public int PruneDeadProcesses(HashSet<int> alivePids)
            => _activities.RemoveAll(a => !a.ProcessId.HasValue || !alivePids.Contains(a.ProcessId.Value));

        public int RemoveByProject(string projectKey)
        {
            if (string.IsNullOrWhiteSpace(projectKey)) return 0;

            int removed = _activities.RemoveAll(a => ActivityFeedController.EventMatchesProject(a, projectKey));
            if (string.Equals(SelectedProjectKey, projectKey, StringComparison.OrdinalIgnoreCase))
            {
                SelectedProjectKey = null;
            }
            return removed;
        }

        public string? ClearCurrent()
        {
            if (!string.IsNullOrEmpty(SelectedProjectKey))
            {
                string keyToRemove = SelectedProjectKey!;
                _activities.RemoveAll(a => ActivityFeedController.EventMatchesProject(a, keyToRemove));
                SelectedProjectKey = null;
                return keyToRemove;
            }

            _activities.Clear();
            return null;
        }

        public List<ActivityEvent> GetFilteredActivities()
        {
            IEnumerable<ActivityEvent> filtered = _activities;
            if (!string.IsNullOrEmpty(SelectedProjectKey))
            {
                string selectedKey = SelectedProjectKey!;
                filtered = filtered.Where(a => ActivityFeedController.EventMatchesProject(a, selectedKey));
            }

            if (Filter != "all")
            {
                filtered = filtered.Where(a => ActivityFeedController.MatchesStatusFilter(a, Filter));
            }

            return filtered.ToList();
        }

        public List<ProjectFilterItem> BuildProjectItems(IReadOnlyList<RevitSessionInfo> sessions)
        {
            var activeByKey = new Dictionary<string, RevitSessionInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (RevitSessionInfo s in sessions)
            {
                string? key = ActivityFeedController.ResolveProjectKey(s.ActiveDocumentKey, s.ActiveDocumentTitle);
                if (!string.IsNullOrEmpty(key) && !activeByKey.ContainsKey(key!))
                {
                    activeByKey[key!] = s;
                }
            }

            var projects = new Dictionary<string, ProjectFilterItem>(StringComparer.OrdinalIgnoreCase);
            foreach (ActivityEvent ev in _activities)
            {
                foreach (var docRef in ActivityFeedController.GetEventDocuments(ev))
                {
                    string? key = ActivityFeedController.ResolveProjectKey(docRef.DocumentKey, docRef.DocumentTitle);
                    if (string.IsNullOrEmpty(key) || projects.ContainsKey(key!)) continue;

                    string title = string.IsNullOrWhiteSpace(docRef.DocumentTitle) ? key! : docRef.DocumentTitle!;
                    if (activeByKey.TryGetValue(key!, out RevitSessionInfo? activeSession))
                    {
                        projects[key!] = new ProjectFilterItem(key!, title, activeSession.RevitVersion ?? ev.RevitVersion, activeSession.UiState, true);
                    }
                    else
                    {
                        projects[key!] = new ProjectFilterItem(key!, title, ev.RevitVersion, null, false);
                    }
                }
            }

            if (projects.Count == 0)
            {
                SelectedProjectKey = null;
                LastProjectSelectorSignature = string.Empty;
                return new List<ProjectFilterItem>();
            }

            if (SelectedProjectKey != null && !projects.ContainsKey(SelectedProjectKey))
            {
                SelectedProjectKey = null;
            }

            return projects.Values
                .OrderByDescending(p => p.IsActive)
                .ThenBy(p => p.Title, NaturalStringComparer.Instance)
                .ToList();
        }

        public string BuildProjectSelectorSignature(string lang, IReadOnlyList<ProjectFilterItem> orderedProjects)
        {
            return $"{lang}|{SelectedProjectKey ?? ""}|" + string.Join(";", orderedProjects.Select(p =>
                $"{p.Key}|{p.Title}|{p.Version}|{p.UiState}|{p.IsActive}"));
        }

        public static string BuildActiveProjectsSignature(IReadOnlyList<RevitSessionInfo> sessions)
        {
            return string.Join("|", sessions
                .Select(s => $"{s.ProcessId}:{ActivityFeedController.ResolveProjectKey(s.ActiveDocumentKey, s.ActiveDocumentTitle)}")
                .OrderBy(x => x, StringComparer.Ordinal));
        }
    }
}
