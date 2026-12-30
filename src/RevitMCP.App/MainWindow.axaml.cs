using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using RevitMCP.App.Services;
using RevitMCP.App.Updates;
using RevitMCP.App.ViewModels;
using RevitMCP.Shared;
using RevitMCP.Shared.Activity;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.Session;
using RevitMCP.Shared.Setup;
using RevitMCP.Shared.Updates;

namespace RevitMCP.App
{
    public partial class MainWindow : Window
    {
        private readonly IAppHost _appHost;
        private readonly MainWindowViewModel _vm;
        private readonly ActivityFeedStore _activityStore = new();
        private readonly DispatcherTimer _sessionPollTimer;
        private readonly DispatcherTimer _snackbarTimer;
        private readonly DispatcherTimer _periodicUpdateTimer;

        private List<RevitSessionInfo> _sessions = new();

        public string CurrentLanguage => _vm.Settings.Language;

        public MainWindow() : this((IAppHost)Application.Current!)
        {
        }

        public MainWindow(IAppHost appHost)
            : this(appHost, new SessionMonitorService(TimeSpan.FromSeconds(5)), WindowsAutostartService.Instance)
        {
        }

        public MainWindow(IAppHost appHost, ISessionMonitorService sessionMonitor, IAutostartService autostartService)
        {
            _appHost = appHost ?? throw new ArgumentNullException(nameof(appHost));
            _vm = new MainWindowViewModel(_appHost, sessionMonitor, autostartService);
            _vm.BindHost(OnTabSwitched, OpenExternalUrl);
            _vm.Activity.BindHost(OnProjectSelected, _ => RenderActivityList(), OnClearActivityRequested);
            _vm.Clients.BindHost(() => _vm.Settings.Language, ShowSnackbar);
            _vm.Settings.BindHost(ShowSnackbar, OnLanguageChanged, _vm.Updates.OnAutoInstallSettingChanged, OnThemeChanged);
            _vm.Updates.BindHost(
                () => _vm.Settings.Language,
                ShowSnackbar,
                ver => _vm.UpdateAvailableUpdateBadge(ver, _vm.Settings.Language),
                _appHost.ExitApplication,
                OpenExternalUrl);
            DataContext = _vm;

            InitializeComponent();

            _vm.Settings.LoadPreferences();
            _appHost.ApplyTheme(_vm.Settings.Theme);
            _vm.SidebarVersionText = $"v{ResolveAppVersion()}";
            ApplyLocalization();
            LoadActivityHistory();
            RefreshSessions();
            _vm.Clients.Refresh();
            _vm.Updates.Refresh();
            _vm.Settings.Refresh();

            _sessionPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _sessionPollTimer.Tick += (_, _) => RefreshSessions();
            _sessionPollTimer.Start();

            _snackbarTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.5) };
            _snackbarTimer.Tick += (_, _) =>
            {
                _snackbarTimer.Stop();
                _vm.IsSnackbarVisible = false;
            };

            _periodicUpdateTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(12) };
            _periodicUpdateTimer.Tick += (_, _) => _ = _vm.Updates.RunScheduledUpdateCheckIfDueAsync();
            _periodicUpdateTimer.Start();

            if (Program.LaunchOptions.PostInstallNotify)
            {
                string ver = ResolveAppVersion();
                UpdateNotifier.ShowToast(
                    AppStrings.Format("Updates.ToastUpdatedTitle", _vm.Settings.Language, ver),
                    AppStrings.Get("Updates.ToastUpdatedBody", _vm.Settings.Language));
            }
            else if (!Program.LaunchOptions.AutoCheckUpdates && !Program.LaunchOptions.AutoInstallUpdate)
            {
                _ = Task.Delay(TimeSpan.FromSeconds(15))
                    .ContinueWith(_ => Dispatcher.UIThread.Post(() => _ = _vm.Updates.RunScheduledUpdateCheckIfDueAsync()));
            }

            Closing += OnWindowClosing;
            PropertyChanged += OnWindowPropertyChanged;
            ActualThemeVariantChanged += (_, _) => OnActualThemeVariantChanged();
        }

        private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property != WindowStateProperty) return;
            bool isMax = WindowState == WindowState.Maximized;
            Padding = isMax ? OffScreenMargin : new Thickness(0);
            MaximizeIconPath.Data = Geometry.Parse(isMax
                ? "M 2.5,0.5 L 9.5,0.5 L 9.5,7.5 M 0.5,2.5 L 7.5,2.5 L 7.5,9.5 L 0.5,9.5 Z"
                : "M 0.5,0.5 L 9.5,0.5 L 9.5,9.5 L 0.5,9.5 Z");
        }

        private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
        }

        private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e) => ToggleMaximize();
        private void OnMinimizeWindowClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        private void OnMaximizeWindowClick(object? sender, RoutedEventArgs e) => ToggleMaximize();
        private void OnCloseWindowClick(object? sender, RoutedEventArgs e) => Close();

        private void ToggleMaximize()
            => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

        private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
        {
            if (!_appHost.IsExplicitExit &&
                _vm.Settings.MinimizeToTray &&
                e.CloseReason == WindowCloseReason.WindowClosing)
            {
                e.Cancel = true;
                Hide();
            }
        }

        public void SwitchTab(string tab)
        {
            _vm.ActiveTab = tab;
            OnTabSwitched(_vm.ActiveTab);
        }

        private void OnTabSwitched(string _)
        {
            if (_vm.IsClientsTabActive) _vm.Clients.Refresh();
            else if (_vm.IsUpdatesTabActive) _vm.Updates.Refresh();
            else if (_vm.IsSettingsTabActive) _vm.Settings.Refresh();
            else RenderActivityList();
        }

        public Task CheckForUpdatesAsync(bool silentIfUpToDate) => _vm.Updates.CheckForUpdatesAsync(silentIfUpToDate);
        public Task InstallAvailableUpdateAsync() => _vm.Updates.InstallAvailableUpdateAsync();

        private void ApplyLocalization()
        {
            string lang = _vm.Settings.Language;
            LocalizationManager.Instance.SetLanguage(lang);
            _appHost.UpdateTrayLocalization(lang);
        }

        private void OnLanguageChanged()
        {
            ApplyLocalization();
            RefreshSessions();
            RenderActivityList();
            _vm.Clients.Refresh();
            _vm.Updates.Refresh();
        }

        private void OnThemeChanged(string themeMode)
        {
            _appHost.ApplyTheme(themeMode);
            OnActualThemeVariantChanged();
        }

        private void OnActualThemeVariantChanged()
        {
            _vm.NotifyThemeChanged();
            _vm.Clients.Refresh();
        }

        private static void OpenExternalUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true }); }
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(MainWindow), caughtEx); }
        }

        private void ShowSnackbar(string message)
        {
            _vm.ShowSnackbar(message);
            _snackbarTimer.Stop();
            _snackbarTimer.Start();
        }

        private static string ResolveAppVersion() => UpdateService.GetAssemblyVersion();
    }
}
