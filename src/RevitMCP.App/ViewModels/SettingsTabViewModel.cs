using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows.Input;
using RevitMCP.App.Services;
using RevitMCP.App.Updates;
using RevitMCP.Shared;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.Updates;

namespace RevitMCP.App.ViewModels
{
    public sealed class SettingsTabViewModel : ViewModelBase
    {
        private readonly IAutostartService _autostartService;
        private readonly Func<string> _formatCacheStats;
        private readonly Action _clearAllCaches;

        private string _language = "ru";
        private string _theme = "system";
        private bool _minimizeToTray = true;
        private bool _autostartEnabled;
        private bool _autoCheckUpdatesEnabled;
        private bool _autoInstallUpdatesEnabled;
        private bool _isCodeProfile = true;
        private string _profileDescription = string.Empty;
        private string _cacheSizeText = "0 MB";
        private bool _isClearingCache;
        private bool _isRefreshing;

        private Action<string>? _showSnackbar;
        private Action? _onLanguageChanged;
        private Action<bool>? _onAutoInstallChanged;
        private Action<string>? _onThemeChanged;

        public SettingsTabViewModel(
            IAutostartService autostartService,
            Func<string>? formatCacheStats = null,
            Action? clearAllCaches = null)
        {
            _autostartService = autostartService ?? throw new ArgumentNullException(nameof(autostartService));
            _formatCacheStats = formatCacheStats ?? AppPreferencesService.FormatCacheStats;
            _clearAllCaches = clearAllCaches ?? AppPreferencesService.ClearAllCaches;

            SelectLanguageCommand = new RelayCommand<string>(SelectLanguage);
            SelectThemeCommand = new RelayCommand<string>(SelectTheme);
            SelectProfileCommand = new RelayCommand<string>(SelectProfile);
            ClearCacheCommand = new AsyncRelayCommand(
                ClearCacheAsync,
                canExecute: () => !IsClearingCache,
                onError: ex => _showSnackbar?.Invoke(ex.Message));
        }

        public ICommand SelectLanguageCommand { get; }
        public ICommand SelectThemeCommand { get; }
        public ICommand SelectProfileCommand { get; }
        public AsyncRelayCommand ClearCacheCommand { get; }

        public string Language
        {
            get => _language;
            set
            {
                if (SetProperty(ref _language, value))
                {
                    OnPropertyChanged(nameof(IsRussian));
                    OnPropertyChanged(nameof(IsEnglish));
                    UpdateProfileDescription();
                }
            }
        }

        public bool IsRussian => string.Equals(_language, "ru", StringComparison.OrdinalIgnoreCase);
        public bool IsEnglish => !IsRussian;

        public string Theme
        {
            get => _theme;
            set
            {
                string normalized = NormalizeTheme(value);
                if (SetProperty(ref _theme, normalized))
                {
                    OnPropertyChanged(nameof(IsSystemTheme));
                    OnPropertyChanged(nameof(IsLightTheme));
                    OnPropertyChanged(nameof(IsDarkTheme));
                }
            }
        }

        public bool IsSystemTheme => string.Equals(_theme, "system", StringComparison.OrdinalIgnoreCase);
        public bool IsLightTheme => string.Equals(_theme, "light", StringComparison.OrdinalIgnoreCase);
        public bool IsDarkTheme => string.Equals(_theme, "dark", StringComparison.OrdinalIgnoreCase);

        public static string NormalizeTheme(string? raw) => (raw ?? "system").Trim().ToLowerInvariant() switch
        {
            "light" => "light",
            "dark" => "dark",
            _ => "system"
        };

        public bool IsCodeProfile
        {
            get => _isCodeProfile;
            private set
            {
                if (SetProperty(ref _isCodeProfile, value))
                {
                    OnPropertyChanged(nameof(IsFullProfile));
                    UpdateProfileDescription();
                }
            }
        }

        public bool IsFullProfile => !_isCodeProfile;

        public string ProfileDescription
        {
            get => _profileDescription;
            private set => SetProperty(ref _profileDescription, value);
        }

        public bool MinimizeToTray
        {
            get => _minimizeToTray;
            set
            {
                if (SetProperty(ref _minimizeToTray, value) && !_isRefreshing)
                {
                    PersistMinimizeToTray(value);
                    _showSnackbar?.Invoke(AppStrings.Get("Settings.Saved", Language));
                }
            }
        }

        public bool AutostartEnabled
        {
            get => _autostartEnabled;
            set
            {
                if (SetProperty(ref _autostartEnabled, value) && !_isRefreshing)
                {
                    SetAutostartEnabled(value);
                    _showSnackbar?.Invoke(AppStrings.Get("Settings.Saved", Language));
                }
            }
        }

        public bool AutoCheckUpdatesEnabled
        {
            get => _autoCheckUpdatesEnabled;
            set
            {
                if (SetProperty(ref _autoCheckUpdatesEnabled, value) && !_isRefreshing)
                {
                    PersistAutoCheckUpdates(value);
                    _showSnackbar?.Invoke(AppStrings.Get("Settings.Saved", Language));
                }
            }
        }

        public bool AutoInstallUpdatesEnabled
        {
            get => _autoInstallUpdatesEnabled;
            set
            {
                if (SetProperty(ref _autoInstallUpdatesEnabled, value) && !_isRefreshing)
                {
                    PersistAutoInstallUpdates(value);
                    _showSnackbar?.Invoke(AppStrings.Get("Settings.Saved", Language));
                    _onAutoInstallChanged?.Invoke(value);
                }
            }
        }

        public string CacheSizeText
        {
            get => _cacheSizeText;
            private set => SetProperty(ref _cacheSizeText, value);
        }

        public bool IsClearingCache
        {
            get => _isClearingCache;
            private set
            {
                if (SetProperty(ref _isClearingCache, value))
                {
                    ClearCacheCommand.RaiseCanExecuteChanged();
                }
            }
        }

        public void BindHost(
            Action<string> showSnackbar,
            Action onLanguageChanged,
            Action<bool> onAutoInstallChanged,
            Action<string>? onThemeChanged = null)
        {
            _showSnackbar = showSnackbar ?? throw new ArgumentNullException(nameof(showSnackbar));
            _onLanguageChanged = onLanguageChanged ?? throw new ArgumentNullException(nameof(onLanguageChanged));
            _onAutoInstallChanged = onAutoInstallChanged ?? throw new ArgumentNullException(nameof(onAutoInstallChanged));
            _onThemeChanged = onThemeChanged;
        }

        public bool IsAutostartEnabled() => _autostartService.IsEnabled();

        public void SetAutostartEnabled(bool enabled) => _autostartService.SetEnabled(enabled);

        public string FormatCacheStats() => _formatCacheStats();

        public string ClearCacheAndGetStats()
        {
            _clearAllCaches();
            return _formatCacheStats();
        }

        public void Refresh()
        {
            _isRefreshing = true;
            try
            {
                string settingsPath = McpToolProfileResolver.GetSettingsFilePath(McpStorageContext.RootDirectory);
                bool isCode = McpToolProfileResolver.Resolve(
                    null,
                    Environment.GetEnvironmentVariable(McpToolProfileResolver.EnvVarName),
                    settingsPath).Profile == McpToolProfile.Code;
                IsCodeProfile = isCode;
                UpdateProfileDescription();

                SetProperty(ref _autostartEnabled, IsAutostartEnabled(), nameof(AutostartEnabled));

                UpdateState uState = UpdateStateStore.LoadState(UpdateStateStore.GetStateFilePath(McpStorageContext.RootDirectory));
                SetProperty(ref _autoCheckUpdatesEnabled, uState.AutoCheckEnabled, nameof(AutoCheckUpdatesEnabled));
                SetProperty(ref _autoInstallUpdatesEnabled, uState.AutoInstallEnabled, nameof(AutoInstallUpdatesEnabled));

                CacheSizeText = FormatCacheStats();
            }
            finally
            {
                _isRefreshing = false;
            }
        }

        public void LoadPreferences()
        {
            _isRefreshing = true;
            try
            {
                try
                {
                    string statePath = UpdateStateStore.GetStateFilePath(McpStorageContext.RootDirectory);
                    UpdateState state = UpdateStateStore.LoadState(statePath);
                    Language = UpdateLanguage.ResolveLanguage(state.PreferredLanguage);
                }
                catch (Exception caughtEx)
                {
                    ExceptionTrace.Log(nameof(SettingsTabViewModel), caughtEx);
                    Language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("ru", StringComparison.OrdinalIgnoreCase) ? "ru" : "en";
                }

                try
                {
                    string settingsPath = McpToolProfileResolver.GetSettingsFilePath(McpStorageContext.RootDirectory);
                    McpUserSettings settings = McpToolProfileResolver.LoadSettings(settingsPath);
                    SetProperty(ref _minimizeToTray, settings.MinimizeToTray ?? true, nameof(MinimizeToTray));
                    Theme = NormalizeTheme(settings.Theme);
                }
                catch (Exception caughtEx)
                {
                    ExceptionTrace.Log(nameof(SettingsTabViewModel), caughtEx);
                    SetProperty(ref _minimizeToTray, true, nameof(MinimizeToTray));
                    Theme = "system";
                }
            }
            finally
            {
                _isRefreshing = false;
            }
        }

        public void SaveLanguage(string targetLang)
        {
            Language = targetLang;
            try
            {
                string statePath = UpdateStateStore.GetStateFilePath(McpStorageContext.RootDirectory);
                UpdateState state = UpdateStateStore.LoadState(statePath);
                state.PreferredLanguage = targetLang;
                UpdateStateStore.SaveState(statePath, state);
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log(nameof(SettingsTabViewModel), caughtEx);
            }
        }

        public void SaveMinimizeToTray(bool minimizeToTray)
        {
            _isRefreshing = true;
            try
            {
                SetProperty(ref _minimizeToTray, minimizeToTray, nameof(MinimizeToTray));
            }
            finally
            {
                _isRefreshing = false;
            }

            PersistMinimizeToTray(minimizeToTray);
        }

        public void SaveToolProfile(string profile)
        {
            string settingsPath = McpToolProfileResolver.GetSettingsFilePath(McpStorageContext.RootDirectory);
            McpUserSettings settings = McpToolProfileResolver.LoadSettings(settingsPath);
            settings.ToolProfile = profile;
            McpToolProfileResolver.SaveSettings(settingsPath, settings);
        }

        public void SaveTheme(string themeMode)
        {
            string normalized = NormalizeTheme(themeMode);
            Theme = normalized;
            try
            {
                string settingsPath = McpToolProfileResolver.GetSettingsFilePath(McpStorageContext.RootDirectory);
                McpUserSettings settings = McpToolProfileResolver.LoadSettings(settingsPath);
                settings.Theme = normalized;
                McpToolProfileResolver.SaveSettings(settingsPath, settings);
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log(nameof(SettingsTabViewModel), caughtEx);
            }
        }

        private void SelectLanguage(string? targetLang)
        {
            if (string.IsNullOrWhiteSpace(targetLang)) return;
            SaveLanguage(targetLang);
            Refresh();
            _onLanguageChanged?.Invoke();
        }

        private void SelectTheme(string? themeMode)
        {
            if (string.IsNullOrWhiteSpace(themeMode)) return;
            SaveTheme(themeMode);
            _onThemeChanged?.Invoke(Theme);
            _showSnackbar?.Invoke(AppStrings.Get("Settings.Saved", Language));
        }

        private void SelectProfile(string? profile)
        {
            if (string.IsNullOrWhiteSpace(profile)) return;
            SaveToolProfile(profile);
            Refresh();
            _showSnackbar?.Invoke(AppStrings.Get("Settings.Saved", Language));
        }

        private async Task ClearCacheAsync()
        {
            IsClearingCache = true;
            try
            {
                CacheSizeText = await Task.Run(ClearCacheAndGetStats);
                _showSnackbar?.Invoke(AppStrings.Get("Settings.CacheCleared", Language));
            }
            finally
            {
                IsClearingCache = false;
            }
        }

        private void UpdateProfileDescription()
        {
            ProfileDescription = AppStrings.Get(_isCodeProfile ? "Settings.ProfileCodeDesc" : "Settings.ProfileFullDesc", Language);
        }

        private static void PersistMinimizeToTray(bool minimizeToTray)
        {
            try
            {
                string settingsPath = McpToolProfileResolver.GetSettingsFilePath(McpStorageContext.RootDirectory);
                McpUserSettings settings = McpToolProfileResolver.LoadSettings(settingsPath);
                settings.MinimizeToTray = minimizeToTray;
                McpToolProfileResolver.SaveSettings(settingsPath, settings);
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log(nameof(SettingsTabViewModel), caughtEx);
            }
        }

        private static void PersistAutoCheckUpdates(bool enabled)
        {
            UpdaterRuntimeContext ctx = UpdateService.ResolveContext();
            UpdateState state = UpdateStateStore.LoadState(ctx.StateFilePath);
            state.AutoCheckEnabled = enabled;
            UpdateStateStore.SaveState(ctx.StateFilePath, state);
            if (enabled) UpdateTaskRegistrar.Register(ctx);
            else UpdateTaskRegistrar.Unregister(ctx);
        }

        private static void PersistAutoInstallUpdates(bool enabled)
        {
            UpdaterRuntimeContext ctx = UpdateService.ResolveContext();
            UpdateState state = UpdateStateStore.LoadState(ctx.StateFilePath);
            state.AutoInstallEnabled = enabled;
            UpdateStateStore.SaveState(ctx.StateFilePath, state);
        }
    }
}
