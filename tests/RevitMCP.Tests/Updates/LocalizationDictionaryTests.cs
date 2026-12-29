using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using RevitMCP.App.Services;
using Xunit;

namespace RevitMCP.Tests.Updates
{
    public class LocalizationDictionaryTests
    {
        private static readonly Regex PlaceholderRegex = new Regex(@"\{(\d+)(?:[^}]*)\}", RegexOptions.Compiled);

        [Fact]
        public void AppStrings_HaveNonEmptyValuesAndMatchingPlaceholdersAcrossLanguages()
        {
            var allLanguages = AppStrings.AllLanguages;
            Assert.True(allLanguages.ContainsKey(AppStrings.DefaultLanguage), "Default 'en' locale must be embedded.");
            Assert.True(allLanguages.ContainsKey("ru"), "'ru' locale must be embedded.");

            var baseLocale = allLanguages[AppStrings.DefaultLanguage];
            Assert.NotEmpty(baseLocale);

            foreach (var (lang, map) in allLanguages)
            {
                Assert.Equal(baseLocale.Count, map.Count);

                foreach (var (key, baseValue) in baseLocale)
                {
                    Assert.False(string.IsNullOrWhiteSpace(key), "Localization key must not be empty.");
                    Assert.False(string.IsNullOrWhiteSpace(baseValue), $"Empty EN value for key '{key}'");
                    Assert.True(map.TryGetValue(key, out string? localized), $"Missing key '{key}' in locale '{lang}'.");
                    Assert.False(string.IsNullOrWhiteSpace(localized), $"Empty value for key '{key}' in locale '{lang}'.");

                    var basePlaceholders = ExtractPlaceholders(baseValue);
                    var localizedPlaceholders = ExtractPlaceholders(localized!);
                    Assert.Equal(basePlaceholders, localizedPlaceholders);
                }
            }
        }

        [Fact]
        public void AppStrings_FallsBackToEnglishForUnknownLanguage()
        {
            string expected = AppStrings.Get("Nav.Activity", "en");
            string actual = AppStrings.Get("Nav.Activity", "de");
            Assert.Equal(expected, actual);
        }

        [Fact]
        public void LocalizationManager_NotifiesIndexerOnLanguageChange()
        {
            var manager = new LocalizationManager();
            var changed = new List<string?>();
            manager.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            manager.SetLanguage("ru");
            Assert.Equal("Активность", manager["Nav.Activity"]);
            Assert.Contains("Item[]", changed);

            manager.SetLanguage("en");
            Assert.Equal("Activity", manager["Nav.Activity"]);
        }

        private static List<string> ExtractPlaceholders(string value)
            => PlaceholderRegex.Matches(value)
                .Cast<Match>()
                .Select(m => m.Groups[1].Value)
                .Distinct()
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();
    }
}
