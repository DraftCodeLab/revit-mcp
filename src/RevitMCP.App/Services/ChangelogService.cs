using System;
using System.Collections.Generic;
using System.IO;
using Avalonia.Platform;
using RevitMCP.Shared.Updates;

namespace RevitMCP.App.Services
{
    public static class ChangelogService
    {
        public static List<(string Version, string Date, string Notes)> CollectEntries(UpdateState state, string lang)
        {
            var result = new List<(string Version, string Date, string Notes)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddFromReleaseItems(List<ReleaseEntry>? items)
            {
                if (items == null || items.Count == 0) return;
                foreach (var loc in UpdateLanguage.ToLocalizedItems(items, lang))
                {
                    if (!string.IsNullOrWhiteSpace(loc.Version) && seen.Add(loc.Version))
                    {
                        result.Add((loc.Version, loc.Date ?? string.Empty, CleanMarkdownForPlainText(loc.Notes)));
                    }
                }
            }

            AddFromReleaseItems(state.AvailableUpdate?.Releases);
            AddFromReleaseItems(state.LastAppliedUpdate?.Releases);

            try
            {
                string assetName = string.Equals(lang, "ru", StringComparison.OrdinalIgnoreCase)
                    ? "avares://RevitMCP.App/Assets/whats-new-ru.md"
                    : "avares://RevitMCP.App/Assets/whats-new-en.md";
                using Stream stream = AssetLoader.Open(new Uri(assetName));
                using var reader = new StreamReader(stream);
                string markdown = reader.ReadToEnd();
                foreach (var parsed in ParseWhatsNewMarkdown(markdown))
                {
                    if (seen.Add(parsed.Version))
                    {
                        result.Add(parsed);
                    }
                }
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("ChangelogService", caughtEx);
                // Embedded changelog is best-effort
            }

            result.Sort((a, b) =>
            {
                bool okA = SemVersion.TryParse(a.Version, out var va) && va != null;
                bool okB = SemVersion.TryParse(b.Version, out var vb) && vb != null;
                if (okA && okB) return vb!.CompareTo(va!);
                return string.Compare(b.Version, a.Version, StringComparison.OrdinalIgnoreCase);
            });

            return result;
        }

        public static List<(string Version, string Date, string Notes)> ParseWhatsNewMarkdown(string markdown)
        {
            var list = new List<(string Version, string Date, string Notes)>();
            if (string.IsNullOrWhiteSpace(markdown)) return list;

            string? curVer = null;
            string curDate = string.Empty;
            var curLines = new List<string>();

            void Flush()
            {
                if (curVer == null) return;
                string body = string.Join("\n", curLines).Trim();
                if (!string.IsNullOrWhiteSpace(body))
                {
                    list.Add((curVer, curDate, CleanMarkdownForPlainText(body)));
                }
                curVer = null;
                curDate = string.Empty;
                curLines.Clear();
            }

            foreach (string rawLine in markdown.Replace("\r\n", "\n").Split('\n'))
            {
                string trimmed = rawLine.Trim();
                if (trimmed.StartsWith("## [", StringComparison.Ordinal))
                {
                    Flush();
                    int closeBracket = trimmed.IndexOf(']');
                    if (closeBracket > 4)
                    {
                        curVer = trimmed.Substring(4, closeBracket - 4).Trim();
                        int dash = trimmed.IndexOf('-', closeBracket);
                        curDate = dash > 0 ? trimmed.Substring(dash + 1).Trim() : string.Empty;
                    }
                    continue;
                }

                if (curVer != null)
                {
                    curLines.Add(rawLine);
                }
            }

            Flush();
            return list;
        }

        public static string CleanMarkdownForPlainText(string? md)
        {
            if (string.IsNullOrWhiteSpace(md)) return string.Empty;
            var lines = md!.Replace("\r\n", "\n").Split('\n');
            var cleaned = new List<string>();
            foreach (string l in lines)
            {
                string t = l.Trim();
                if (string.IsNullOrEmpty(t)) continue;
                if (t.StartsWith("- ", StringComparison.Ordinal))
                {
                    t = string.Concat("• ", t.AsSpan(2));
                }
                t = t.Replace("**", string.Empty).Replace("`", string.Empty);
                cleaned.Add(t);
            }
            return string.Join("\n", cleaned);
        }
    }
}
