using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace RevitMCP.App.Services
{
    public static class AppStrings
    {
        public const string DefaultLanguage = "en";

        private static readonly Dictionary<string, IReadOnlyDictionary<string, string>> Locales = LoadEmbeddedLocales();

        public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> AllLanguages => Locales;

        public static IReadOnlyCollection<string> AvailableLanguages => Locales.Keys;

        public static string Get(string key, string lang)
        {
            if (string.IsNullOrWhiteSpace(key)) return string.Empty;

            if (!string.IsNullOrWhiteSpace(lang) &&
                Locales.TryGetValue(lang.Trim(), out var targetMap) &&
                targetMap.TryGetValue(key, out var localized) &&
                !string.IsNullOrEmpty(localized))
            {
                return localized;
            }

            if (Locales.TryGetValue(DefaultLanguage, out var fallbackMap) &&
                fallbackMap.TryGetValue(key, out var fallback) &&
                !string.IsNullOrEmpty(fallback))
            {
                return fallback;
            }

            return key;
        }

        public static string Format(string key, string lang, params object[] args)
        {
            return string.Format(Get(key, lang), args);
        }

        private static Dictionary<string, IReadOnlyDictionary<string, string>> LoadEmbeddedLocales()
        {
            var result = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            Assembly assembly = typeof(AppStrings).Assembly;
            const string marker = ".Locales.";

            foreach (string resourceName in assembly.GetManifestResourceNames())
            {
                if (!resourceName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                int idx = resourceName.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) continue;

                string fileName = resourceName.Substring(idx + marker.Length);
                string langCode = Path.GetFileNameWithoutExtension(fileName);
                if (string.IsNullOrWhiteSpace(langCode)) continue;

                using Stream? stream = assembly.GetManifestResourceStream(resourceName);
                if (stream == null) continue;

                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
                if (parsed == null) continue;

                result[langCode] = new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);
            }

            return result;
        }
    }

    /// <summary>
    /// Observable localization source for XAML bindings via <c>{loc:Tr Key}</c>.
    /// </summary>
    public sealed class LocalizationManager : INotifyPropertyChanged
    {
        public static LocalizationManager Instance { get; } = new();

        private string _currentLanguage = AppStrings.DefaultLanguage;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string CurrentLanguage
        {
            get => _currentLanguage;
            set
            {
                string normalized = string.IsNullOrWhiteSpace(value) ? AppStrings.DefaultLanguage : value.Trim().ToLowerInvariant();
                if (string.Equals(_currentLanguage, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _currentLanguage = normalized;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLanguage)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item"));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
            }
        }

        public string this[string key] => AppStrings.Get(key, _currentLanguage);

        public void SetLanguage(string language) => CurrentLanguage = language;
    }
}
