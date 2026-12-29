using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using RevitMCP.App.Services;
using RevitMCP.App.Updates;
using RevitMCP.Shared;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.Updates;

namespace RevitMCP.App.ViewModels
{
    public sealed record ChangelogHeaderRow(string Title);
    public sealed record ChangelogReleaseRow(string Version, string Date, string Notes);
    public sealed record ChangelogToggleRow(int TotalCount, bool IsExpanded);

    public sealed class UpdatesTabViewModel : ViewModelBase
    {
        private readonly ISessionMonitorService _sessionMonitor;
        private bool _isUpdateBusy;
        private bool _showFullChangelog;
        private string? _readyAutoInstallPath;
        private string? _readyAutoInstallVersion;
        private bool _autoInstallTriggered;

        private string _versionText = string.Empty;
        private string _statusText = string.Empty;
        private string _installButtonText = string.Empty;
        private bool _hasAvailableUpdateActions;
        private bool _isProgressVisible;
        private string _progressText = string.Empty;
        private double _progressValue;
        private bool _isProgressIndeterminate;

        private Func<string> _getLanguage = () => AppStrings.DefaultLanguage;
        private Action<string>? _showSnackbar;
        private Action<string?>? _updateSidebarBadge;
        private Action? _exitApplication;
        private Action<string>? _openExternalUrl;

        public UpdatesTabViewModel(ISessionMonitorService sessionMonitor)
        {
            _sessionMonitor = sessionMonitor ?? throw new ArgumentNullException(nameof(sessionMonitor));

            InstallUpdateCommand = new AsyncRelayCommand(
                InstallAvailableUpdateAsync,
                canExecute: () => !IsUpdateBusy,
                onError: ex => _showSnackbar?.Invoke(AppStrings.Format("Updates.CheckFailed", _getLanguage(), ex.Message)));

            CheckUpdatesCommand = new AsyncRelayCommand(
                () => CheckForUpdatesAsync(silentIfUpToDate: false),
                canExecute: () => !IsUpdateBusy,
                onError: ex => _showSnackbar?.Invoke(AppStrings.Format("Updates.CheckFailed", _getLanguage(), ex.Message)));

            SkipUpdateCommand = new RelayCommand(SkipAvailableUpdate);
            OpenReleasesCommand = new RelayCommand(() => _openExternalUrl?.Invoke("https://github.com/DraftCodeLab/revit-mcp/releases"));
        }

        public ObservableCollection<object> ChangelogRows { get; } = new();

        public AsyncRelayCommand InstallUpdateCommand { get; }
        public AsyncRelayCommand CheckUpdatesCommand { get; }
        public ICommand SkipUpdateCommand { get; }
        public ICommand OpenReleasesCommand { get; }

        public bool IsUpdateBusy
        {
            get => _isUpdateBusy;
            set
            {
                if (SetProperty(ref _isUpdateBusy, value))
                {
                    InstallUpdateCommand.RaiseCanExecuteChanged();
                    CheckUpdatesCommand.RaiseCanExecuteChanged();
                }
            }
        }

        public bool ShowFullChangelog { get => _showFullChangelog; set => SetProperty(ref _showFullChangelog, value); }
        public string? ReadyAutoInstallPath { get => _readyAutoInstallPath; private set => SetProperty(ref _readyAutoInstallPath, value); }
        public string? ReadyAutoInstallVersion { get => _readyAutoInstallVersion; private set => SetProperty(ref _readyAutoInstallVersion, value); }
        public bool AutoInstallTriggered { get => _autoInstallTriggered; private set => SetProperty(ref _autoInstallTriggered, value); }

        public string VersionText { get => _versionText; private set => SetProperty(ref _versionText, value); }
        public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
        public string InstallButtonText { get => _installButtonText; private set => SetProperty(ref _installButtonText, value); }
        public bool HasAvailableUpdateActions { get => _hasAvailableUpdateActions; private set => SetProperty(ref _hasAvailableUpdateActions, value); }
        public bool IsProgressVisible { get => _isProgressVisible; private set => SetProperty(ref _isProgressVisible, value); }
        public string ProgressText { get => _progressText; private set => SetProperty(ref _progressText, value); }
        public double ProgressValue { get => _progressValue; private set => SetProperty(ref _progressValue, value); }
        public bool IsProgressIndeterminate { get => _isProgressIndeterminate; private set => SetProperty(ref _isProgressIndeterminate, value); }

        public void BindHost(
            Func<string> getLanguage,
            Action<string> showSnackbar,
            Action<string?> updateSidebarBadge,
            Action exitApplication,
            Action<string> openExternalUrl)
        {
            _getLanguage = getLanguage ?? throw new ArgumentNullException(nameof(getLanguage));
            _showSnackbar = showSnackbar ?? throw new ArgumentNullException(nameof(showSnackbar));
            _updateSidebarBadge = updateSidebarBadge ?? throw new ArgumentNullException(nameof(updateSidebarBadge));
            _exitApplication = exitApplication ?? throw new ArgumentNullException(nameof(exitApplication));
            _openExternalUrl = openExternalUrl ?? throw new ArgumentNullException(nameof(openExternalUrl));
        }

        public void Refresh()
        {
            string lang = _getLanguage();
            string currentVer = UpdateService.GetAssemblyVersion();
            VersionText = AppStrings.Format("Updates.CurrentVersion", lang, currentVer);

            UpdateState state = UpdateStateStore.LoadState(UpdateStateStore.GetStateFilePath(McpStorageContext.RootDirectory));
            AvailableUpdateInfo? validAvail = GetValidAvailableUpdate(state, currentVer);
            if (validAvail != null)
            {
                bool waitingForRevit = IsWaitingForRevit(validAvail.Version);
                StatusText = waitingForRevit
                    ? AppStrings.Format("Updates.ReadyWaitingRevit", lang, validAvail.Version)
                    : AppStrings.Format("Updates.Available", lang, validAvail.Version);
                InstallButtonText = AppStrings.Format("Updates.InstallBtn", lang, validAvail.Version);
                HasAvailableUpdateActions = true;
                _updateSidebarBadge?.Invoke(validAvail.Version);
            }
            else
            {
                StatusText = AppStrings.Get("Updates.UpToDate", lang);
                HasAvailableUpdateActions = false;
                _updateSidebarBadge?.Invoke(null);
            }

            RefreshChangelogRows(state, lang, () =>
            {
                ToggleFullChangelog();
                Refresh();
            });
        }

        public async Task CheckForUpdatesAsync(bool silentIfUpToDate)
        {
            if (IsUpdateBusy) return;
            IsUpdateBusy = true;
            string lang = _getLanguage();
            StatusText = AppStrings.Get("Updates.Checking", lang);

            try
            {
                UpdaterRuntimeContext ctx = UpdateService.ResolveContext();
                string currentVer = UpdateService.GetAssemblyVersion();
                UpdateManifest manifest = await UpdateService.FetchManifestAsync(
                    ctx.Config.ManifestUrl, currentVer, ctx.Config.McpName, CancellationToken.None);

                UpdateState state = UpdateStateStore.LoadState(ctx.StateFilePath);
                state.LastCheckedUtc = DateTime.UtcNow;

                bool hasUpdate = HasNewerVersion(currentVer, manifest.LatestVersion);
                state.AvailableUpdate = hasUpdate
                    ? new AvailableUpdateInfo
                    {
                        Version = manifest.LatestVersion,
                        InstallerUrl = manifest.InstallerUrl,
                        InstallerFile = manifest.InstallerFile,
                        Sha256 = manifest.Sha256,
                        SizeBytes = manifest.SizeBytes,
                        Releases = manifest.Releases
                    }
                    : null;

                UpdateStateStore.SaveState(ctx.StateFilePath, state);
                Refresh();

                if (hasUpdate)
                {
                    bool alreadyNotified = string.Equals(state.LastNotifiedVersion, manifest.LatestVersion, StringComparison.OrdinalIgnoreCase);
                    bool skipped = string.Equals(state.SkippedVersion, manifest.LatestVersion, StringComparison.OrdinalIgnoreCase);
                    if (!alreadyNotified && !skipped)
                    {
                        state.LastNotifiedVersion = manifest.LatestVersion;
                        state.LastNotifiedUtc = DateTime.UtcNow;
                        UpdateStateStore.SaveState(ctx.StateFilePath, state);
                        UpdateNotifier.ShowToast(
                            AppStrings.Format("Updates.ToastTitle", lang, manifest.LatestVersion),
                            AppStrings.Get("Updates.ToastBody", lang));
                    }

                    if (!silentIfUpToDate) _showSnackbar?.Invoke(AppStrings.Format("Updates.Available", lang, manifest.LatestVersion));
                    if (state.AutoInstallEnabled && !skipped && state.AvailableUpdate != null)
                        _ = PrepareAutoInstallAsync(ctx, state.AvailableUpdate);
                }
                else if (!silentIfUpToDate)
                {
                    _showSnackbar?.Invoke(AppStrings.Get("Updates.UpToDate", lang));
                }
            }
            catch (Exception ex)
            {
                Refresh();
                if (!silentIfUpToDate) _showSnackbar?.Invoke(AppStrings.Format("Updates.CheckFailed", lang, ex.Message));
            }
            finally
            {
                IsUpdateBusy = false;
            }
        }

        public async Task InstallAvailableUpdateAsync()
        {
            if (IsUpdateBusy) return;
            UpdaterRuntimeContext ctx = UpdateService.ResolveContext();
            UpdateState state = UpdateStateStore.LoadState(ctx.StateFilePath);
            AvailableUpdateInfo? avail = GetValidAvailableUpdate(state, UpdateService.GetAssemblyVersion());
            if (avail == null)
            {
                await CheckForUpdatesAsync(silentIfUpToDate: false);
                state = UpdateStateStore.LoadState(ctx.StateFilePath);
                avail = GetValidAvailableUpdate(state, UpdateService.GetAssemblyVersion());
                if (avail == null) return;
            }

            string lang = _getLanguage();
            IsUpdateBusy = true;
            IsProgressVisible = true;
            IsProgressIndeterminate = false;
            ProgressValue = 0;

            try
            {
                var progress = new Progress<DownloadProgress>(p =>
                {
                    if (p.IsVerifying)
                    {
                        IsProgressIndeterminate = true;
                        ProgressText = AppStrings.Get("Updates.Verifying", lang);
                    }
                    else
                    {
                        int pct = p.TotalBytes > 0 ? (int)Math.Min(100, (p.BytesReceived * 100L) / p.TotalBytes) : 0;
                        IsProgressIndeterminate = p.TotalBytes <= 0;
                        ProgressValue = pct;
                        ProgressText = AppStrings.Format("Updates.Downloading", lang, avail.Version, pct);
                    }
                });

                string installerPath = await UpdateService.DownloadInstallerAsync(
                    avail, ctx.UpdatesDirectory, UpdateService.GetAssemblyVersion(), ctx.Config.McpName, progress, CancellationToken.None);

                while (UpdateService.CountRunningRevitProcesses() > 0)
                {
                    int running = UpdateService.CountRunningRevitProcesses();
                    IsProgressIndeterminate = true;
                    ProgressText = AppStrings.Format("Updates.WaitingRevit", lang, running);
                    await Task.Delay(2000);
                }

                ProgressText = AppStrings.Get("Updates.Installing", lang);
                UpdateService.LaunchSilentInstaller(installerPath, ctx.RootDirectory, verySilent: false);
                _exitApplication?.Invoke();
            }
            catch (Exception ex)
            {
                _showSnackbar?.Invoke(AppStrings.Format("Updates.CheckFailed", lang, ex.Message));
            }
            finally
            {
                IsUpdateBusy = false;
                IsProgressVisible = false;
            }
        }

        public async Task RunScheduledUpdateCheckIfDueAsync()
        {
            try
            {
                UpdaterRuntimeContext ctx = UpdateService.ResolveContext();
                UpdateState state = UpdateStateStore.LoadState(ctx.StateFilePath);
                if (!IsScheduledCheckDue(state, DateTime.UtcNow)) return;
                await CheckForUpdatesAsync(silentIfUpToDate: true);
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log(nameof(UpdatesTabViewModel), caughtEx);
            }
        }

        public void OnAutoInstallSettingChanged(bool enabled)
        {
            UpdaterRuntimeContext ctx = UpdateService.ResolveContext();
            UpdateState state = UpdateStateStore.LoadState(ctx.StateFilePath);

            if (enabled)
            {
                AvailableUpdateInfo? avail = GetValidAvailableUpdate(state, UpdateService.GetAssemblyVersion());
                if (avail != null) _ = PrepareAutoInstallAsync(ctx, avail);
            }
            else
            {
                ClearReadyAutoInstall();
                Refresh();
            }
        }

        public void TryTriggerDeferredAutoInstall()
        {
            if (!ShouldTriggerDeferredAutoInstall(UpdateService.CountRunningRevitProcesses(), DateTime.UtcNow))
                return;

            MarkAutoInstallTriggered();
            try
            {
                UpdaterRuntimeContext ctx = UpdateService.ResolveContext();
                UpdateLog.Write(ctx.RootDirectory, $"Auto-installing verified update v{ReadyAutoInstallVersion} (Revit closed).");
                UpdateService.LaunchSilentInstaller(ReadyAutoInstallPath!, ctx.RootDirectory, verySilent: true);
                _exitApplication?.Invoke();
            }
            catch (Exception ex)
            {
                UpdateLog.Write(McpStorageContext.RootDirectory, $"Auto-install launch failed: {ex.Message}");
            }
        }

        private void SkipAvailableUpdate()
        {
            UpdaterRuntimeContext ctx = UpdateService.ResolveContext();
            UpdateState state = UpdateStateStore.LoadState(ctx.StateFilePath);
            if (state.AvailableUpdate != null && !string.IsNullOrWhiteSpace(state.AvailableUpdate.Version))
            {
                state.SkippedVersion = state.AvailableUpdate.Version;
                UpdateStateStore.SaveState(ctx.StateFilePath, state);
            }
            Refresh();
        }

        private async Task PrepareAutoInstallAsync(UpdaterRuntimeContext ctx, AvailableUpdateInfo avail)
        {
            if (AutoInstallTriggered || string.IsNullOrWhiteSpace(avail.InstallerUrl)) return;
            try
            {
                string installerPath = await UpdateService.DownloadInstallerAsync(
                    avail, ctx.UpdatesDirectory, UpdateService.GetAssemblyVersion(), ctx.Config.McpName, progress: null, CancellationToken.None);

                MarkReadyForAutoInstall(installerPath, avail.Version);

                Dispatcher.UIThread.Post(() =>
                {
                    Refresh();
                    TryTriggerDeferredAutoInstall();
                });
            }
            catch (Exception ex)
            {
                UpdateLog.Write(ctx.RootDirectory, $"Background auto-install download failed: {ex.Message}");
            }
        }

        public bool IsWaitingForRevit(string version)
            => !string.IsNullOrEmpty(ReadyAutoInstallPath) &&
               string.Equals(ReadyAutoInstallVersion, version, StringComparison.OrdinalIgnoreCase);

        public void MarkReadyForAutoInstall(string installerPath, string version)
        {
            ReadyAutoInstallPath = installerPath;
            ReadyAutoInstallVersion = version;
            _sessionMonitor.ResetIdleTimer();
        }

        public void ClearReadyAutoInstall()
        {
            ReadyAutoInstallPath = null;
            ReadyAutoInstallVersion = null;
            _sessionMonitor.ResetIdleTimer();
        }

        public void MarkAutoInstallTriggered() => AutoInstallTriggered = true;

        public void ToggleFullChangelog() => ShowFullChangelog = !ShowFullChangelog;

        public bool ShouldTriggerDeferredAutoInstall(
            int runningRevitCount,
            DateTime utcNow,
            Func<string, bool>? fileExists = null)
        {
            if (AutoInstallTriggered || string.IsNullOrEmpty(ReadyAutoInstallPath)) return false;
            if (!(fileExists ?? File.Exists)(ReadyAutoInstallPath!)) return false;
            return _sessionMonitor.UpdateRevitIdleState(runningRevitCount, utcNow);
        }

        public static bool IsScheduledCheckDue(UpdateState state, DateTime utcNow)
        {
            if (!state.AutoCheckEnabled) return false;
            return !state.LastCheckedUtc.HasValue || (utcNow - state.LastCheckedUtc.Value) >= TimeSpan.FromHours(6);
        }

        public static bool HasNewerVersion(string currentVersion, string latestVersion)
        {
            return SemVersion.TryParse(latestVersion, out var latestVer) &&
                   latestVer != null &&
                   SemVersion.TryParse(currentVersion, out var curVer) &&
                   curVer != null &&
                   latestVer > curVer;
        }

        public static AvailableUpdateInfo? GetValidAvailableUpdate(UpdateState state, string currentVersion)
        {
            var avail = state.AvailableUpdate;
            if (avail == null || string.IsNullOrWhiteSpace(avail.Version)) return null;
            if (!SemVersion.TryParse(avail.Version, out var availVer) || availVer == null) return null;
            if (!SemVersion.TryParse(currentVersion, out var curVer) || curVer == null) return null;
            if (availVer <= curVer) return null;

            if (!string.IsNullOrWhiteSpace(state.SkippedVersion) &&
                SemVersion.TryParse(state.SkippedVersion, out var skipVer) &&
                skipVer != null &&
                availVer == skipVer)
            {
                return null;
            }

            return avail;
        }

        public void RefreshChangelogRows(UpdateState state, string lang, Action onToggleExpanded)
        {
            ChangelogRows.Clear();
            foreach (object row in BuildChangelogRows(state, lang))
            {
                switch (row)
                {
                    case ChangelogHeaderRow header:
                        ChangelogRows.Add(new ChangelogHeaderItemViewModel(header.Title));
                        break;
                    case ChangelogReleaseRow release:
                        ChangelogRows.Add(new ChangelogReleaseItemViewModel(release.Version, release.Date, release.Notes));
                        break;
                    case ChangelogToggleRow toggle:
                        ChangelogRows.Add(new ChangelogToggleItemViewModel(toggle.TotalCount, toggle.IsExpanded, lang, onToggleExpanded));
                        break;
                }
            }
        }

        public List<object> BuildChangelogRows(UpdateState state, string lang)
        {
            List<(string Version, string Date, string Notes)> allReleases = ChangelogService.CollectEntries(state, lang);
            var releaseRows = new List<object>();
            if (allReleases.Count == 0) return releaseRows;

            releaseRows.Add(new ChangelogHeaderRow(AppStrings.Get("Updates.ChangelogHeader", lang)));

            int visibleCount = ShowFullChangelog ? allReleases.Count : Math.Min(3, allReleases.Count);
            for (int i = 0; i < visibleCount; i++)
            {
                var item = allReleases[i];
                releaseRows.Add(new ChangelogReleaseRow(item.Version, item.Date, item.Notes));
            }

            if (allReleases.Count > 3)
            {
                releaseRows.Add(new ChangelogToggleRow(allReleases.Count, ShowFullChangelog));
            }

            return releaseRows;
        }
    }
}
