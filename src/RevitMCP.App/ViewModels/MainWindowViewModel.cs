using System;
using System.Windows.Input;
using RevitMCP.App.Services;

namespace RevitMCP.App.ViewModels
{
    public sealed class MainWindowViewModel : ViewModelBase
    {
        private readonly IAppHost _appHost;
        private Action<string>? _onTabSwitched;
        private Action<string>? _openExternalUrl;
        private string _activeTab = "activity";
        private string _snackbarMessage = string.Empty;
        private bool _isSnackbarVisible;
        private string _sidebarVersionText = string.Empty;
        private string _revitStatusText = string.Empty;
        private string _revitStatusBrushKey = "MdOnSurfaceMuted";
        private string _revitStatusTooltip = string.Empty;
        private bool _hasAvailableUpdate;
        private string _availableUpdateBadge = string.Empty;

        public MainWindowViewModel(
            IAppHost appHost,
            ISessionMonitorService sessionMonitor,
            IAutostartService autostartService)
        {
            _appHost = appHost ?? throw new ArgumentNullException(nameof(appHost));
            Activity = new ActivityTabViewModel();
            Clients = new ClientsTabViewModel();
            Updates = new UpdatesTabViewModel(sessionMonitor);
            Settings = new SettingsTabViewModel(autostartService);

            SwitchTabCommand = new RelayCommand<string>(tab =>
            {
                ActiveTab = NormalizeTab(tab);
                _onTabSwitched?.Invoke(ActiveTab);
            });
            DismissSnackbarCommand = new RelayCommand(() => IsSnackbarVisible = false);
            OpenTelegramCommand = new RelayCommand(() => _openExternalUrl?.Invoke("https://t.me/draftcodelab"));
        }

        public IAppHost AppHost => _appHost;
        public ActivityTabViewModel Activity { get; }
        public ClientsTabViewModel Clients { get; }
        public UpdatesTabViewModel Updates { get; }
        public SettingsTabViewModel Settings { get; }

        public ICommand SwitchTabCommand { get; }
        public ICommand DismissSnackbarCommand { get; }
        public ICommand OpenTelegramCommand { get; }

        public void BindHost(Action<string> onTabSwitched, Action<string> openExternalUrl)
        {
            _onTabSwitched = onTabSwitched ?? throw new ArgumentNullException(nameof(onTabSwitched));
            _openExternalUrl = openExternalUrl ?? throw new ArgumentNullException(nameof(openExternalUrl));
        }

        public string ActiveTab
        {
            get => _activeTab;
            set
            {
                string normalized = NormalizeTab(value);
                if (SetProperty(ref _activeTab, normalized))
                {
                    OnPropertyChanged(nameof(IsActivityTabActive));
                    OnPropertyChanged(nameof(IsClientsTabActive));
                    OnPropertyChanged(nameof(IsUpdatesTabActive));
                    OnPropertyChanged(nameof(IsSettingsTabActive));
                }
            }
        }

        public bool IsActivityTabActive => _activeTab == "activity";
        public bool IsClientsTabActive => _activeTab == "clients";
        public bool IsUpdatesTabActive => _activeTab == "updates";
        public bool IsSettingsTabActive => _activeTab == "settings";

        public string SnackbarMessage { get => _snackbarMessage; set => SetProperty(ref _snackbarMessage, value); }
        public bool IsSnackbarVisible { get => _isSnackbarVisible; set => SetProperty(ref _isSnackbarVisible, value); }

        public string SidebarVersionText { get => _sidebarVersionText; set => SetProperty(ref _sidebarVersionText, value); }
        public string RevitStatusText { get => _revitStatusText; set => SetProperty(ref _revitStatusText, value); }
        public string RevitStatusBrushKey { get => _revitStatusBrushKey; set => SetProperty(ref _revitStatusBrushKey, value); }
        public string RevitStatusTooltip { get => _revitStatusTooltip; set => SetProperty(ref _revitStatusTooltip, value); }
        public bool HasAvailableUpdate { get => _hasAvailableUpdate; set => SetProperty(ref _hasAvailableUpdate, value); }
        public string AvailableUpdateBadge { get => _availableUpdateBadge; set => SetProperty(ref _availableUpdateBadge, value); }

        public void ShowSnackbar(string message)
        {
            SnackbarMessage = message;
            IsSnackbarVisible = true;
        }

        public void NotifyThemeChanged()
        {
            OnPropertyChanged(nameof(RevitStatusBrushKey));
            Activity.NotifyThemeChanged();
        }

        public void UpdateSessionStatus(int sessionCount, string lang, string tooltip)
        {
            if (sessionCount <= 0)
            {
                RevitStatusBrushKey = "MdOnSurfaceMuted";
                RevitStatusText = AppStrings.Get("Status.NoRevit", lang);
                RevitStatusTooltip = AppStrings.Get("Activity.NoRevitHint", lang);
                _appHost.UpdateTrayTooltip("Revit MCP — " + RevitStatusText);
            }
            else
            {
                RevitStatusBrushKey = "MdSuccess";
                RevitStatusText = SessionMonitorService.FormatSessionStatusText(sessionCount, lang);
                RevitStatusTooltip = tooltip;
                _appHost.UpdateTrayTooltip($"Revit MCP — {RevitStatusText}");
            }
        }

        public void UpdateAvailableUpdateBadge(string? version, string lang)
        {
            if (!string.IsNullOrWhiteSpace(version))
            {
                HasAvailableUpdate = true;
                AvailableUpdateBadge = AppStrings.Format("Updates.SidebarBadge", lang, version!);
                _appHost.UpdateTrayAvailableVersion(version, lang);
            }
            else
            {
                HasAvailableUpdate = false;
                AvailableUpdateBadge = string.Empty;
                _appHost.UpdateTrayAvailableVersion(null, lang);
            }
        }

        private static string NormalizeTab(string? tab) => (tab ?? "activity").ToLowerInvariant() switch
        {
            "clients" => "clients",
            "updates" => "updates",
            "settings" => "settings",
            _ => "activity"
        };
    }
}
