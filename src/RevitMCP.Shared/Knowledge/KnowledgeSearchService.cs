using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RevitMCP.Shared.Knowledge
{
    internal static class KnowledgeSearchService
    {
        private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

        public static List<KnowledgeLesson> Query(List<KnowledgeLesson> all, string query, string? category = null)
        {
            string lowerQuery = (query ?? string.Empty).Trim().ToLowerInvariant();
            string? lowerCategory = category?.Trim().ToLowerInvariant();

            return all.Where(lesson =>
            {
                if (!string.IsNullOrWhiteSpace(lowerCategory) &&
                    !lesson.Category.ToLowerInvariant().Contains(lowerCategory))
                {
                    return false;
                }

                if (string.IsNullOrWhiteSpace(lowerQuery))
                {
                    return true;
                }

                return lesson.Topic.ToLowerInvariant().Contains(lowerQuery) ||
                       lesson.Category.ToLowerInvariant().Contains(lowerQuery) ||
                       lesson.Content.ToLowerInvariant().Contains(lowerQuery);
            }).ToList();
        }

        public static string RenderCanon(List<KnowledgeLesson> all, int maxChars = 2000, string? targetRevitVersion = null)
        {
            var canon = all
                .Where(l => l.Status != KnowledgeStatus.Archived && l.Status != KnowledgeStatus.Conflicted)
                .Where(l => string.IsNullOrWhiteSpace(l.SupersededBy))
                .Where(l => IsVersionApplicable(l, targetRevitVersion))
                .OrderByDescending(l => l.Status == KnowledgeStatus.Canonical)
                .ThenByDescending(l => l.Status == KnowledgeStatus.Confirmed)
                .ThenByDescending(l => l.Successes)
                .ThenByDescending(l => l.UpdatedAt)
                .ToList();

            var sb = new StringBuilder();
            foreach (var entry in canon)
            {
                string line = "- **" + Compact(entry.Topic) + "**: " + Compact(entry.EffectiveRule);
                if (sb.Length + line.Length + 1 > maxChars)
                {
                    break;
                }

                sb.AppendLine(line);
            }

            return sb.ToString().TrimEnd();
        }

        public static string GetAggregatedRules(List<KnowledgeLesson> all, string? targetRevitVersion = null)
        {
            var lessons = all
                .Where(l => l.Status != KnowledgeStatus.Archived && string.IsNullOrWhiteSpace(l.SupersededBy))
                .Where(l => IsVersionApplicable(l, targetRevitVersion))
                .ToList();

            if (lessons.Count == 0)
            {
                return "# Revit MCP Knowledge Base & Rules\n\nNo rules recorded yet. Use `record_lesson` to record insights and best practices.";
            }

            var sb = new StringBuilder();
            sb.AppendLine("# Revit MCP Knowledge Base & API Best Practices");
            sb.AppendLine($"*Generated at: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC*\n");

            foreach (var group in lessons.GroupBy(l => l.Category).OrderBy(g => g.Key))
            {
                sb.AppendLine($"## Category: {group.Key}\n");
                foreach (var lesson in group)
                {
                    sb.AppendLine($"### {lesson.Topic}");
                    sb.AppendLine($"*Created: {lesson.Created}* | *Versions: {(lesson.RevitVersions.Count > 0 ? string.Join(", ", lesson.RevitVersions) : "All")}* | *Status: {lesson.Status}*\n");
                    if (lesson.AppliesWhen.Count > 0)
                    {
                        sb.AppendLine($"*Applies when: {string.Join("; ", lesson.AppliesWhen)}*\n");
                    }

                    if (lesson.Symptoms.Count > 0)
                    {
                        sb.AppendLine($"*Symptoms: {string.Join("; ", lesson.Symptoms)}*\n");
                    }

                    sb.AppendLine(lesson.Content);
                    sb.AppendLine("\n---");
                }
            }

            return sb.ToString();
        }

        public static bool IsVersionApplicable(KnowledgeLesson lesson, string? targetRevitVersion)
        {
            if (string.IsNullOrWhiteSpace(targetRevitVersion) || lesson.RevitVersions.Count == 0)
            {
                return true;
            }

            string target = targetRevitVersion!.Trim();
            foreach (string raw in lesson.RevitVersions)
            {
                string v = raw.Trim();
                if (string.Equals(v, target, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                int dash = v.IndexOf('-');
                if (dash > 0 &&
                    int.TryParse(v.Substring(0, dash).Trim(), out int from) &&
                    int.TryParse(v.Substring(dash + 1).Trim(), out int to) &&
                    int.TryParse(target, out int year) &&
                    year >= from && year <= to)
                {
                    return true;
                }
            }

            return false;
        }

        private static string Compact(string text)
        {
            string flat = Whitespace.Replace(text ?? string.Empty, " ").Trim();
            return flat.Length > 240 ? flat.Substring(0, 237) + "..." : flat;
        }
    }
}
