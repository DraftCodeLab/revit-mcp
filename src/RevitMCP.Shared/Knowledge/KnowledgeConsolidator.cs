using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RevitMCP.Shared.Knowledge
{
    internal static class KnowledgeConsolidator
    {
        public static KnowledgeHealthReport GetHealth(
            List<KnowledgeLesson> all,
            List<HealthGap> gaps,
            int canonChars,
            DateTime? now = null)
        {
            DateTime reference = now ?? DateTime.UtcNow;
            var report = new KnowledgeHealthReport { GeneratedAt = reference };

            foreach (var entry in all)
            {
                report.ByStatus.Total++;
                switch (entry.Status)
                {
                    case KnowledgeStatus.Draft: report.ByStatus.Draft++; break;
                    case KnowledgeStatus.Confirmed: report.ByStatus.Confirmed++; break;
                    case KnowledgeStatus.Canonical: report.ByStatus.Canonical++; break;
                    case KnowledgeStatus.Conflicted: report.ByStatus.Conflicted++; break;
                    case KnowledgeStatus.Archived: report.ByStatus.Archived++; break;
                }
            }

            report.IsEmpty = all.Count == 0;
            report.Conflicts = all
                .Where(e => e.Status == KnowledgeStatus.Conflicted || (e.ConflictsWith != null && e.ConflictsWith.Count > 0))
                .OrderBy(e => e.Id, StringComparer.Ordinal)
                .Select(e => new HealthConflict { Id = e.Id, Topic = e.Topic, With = e.ConflictsWith ?? new List<string>() })
                .ToList();
            report.Duplicates = FindDuplicateClusters(all);
            report.Stale = all
                .Where(e => e.Status == KnowledgeStatus.Draft || e.Status == KnowledgeStatus.Conflicted)
                .Where(e => string.IsNullOrWhiteSpace(e.SupersededBy))
                .Select(e => new { Entry = e, Days = (int)(reference - LastTouched(e)).TotalDays })
                .Where(x => x.Days >= AgentKnowledgeManager.ArchiveAfterDays)
                .OrderByDescending(x => x.Days)
                .Select(x => new HealthStale { Id = x.Entry.Id, Topic = x.Entry.Topic, DaysSinceUse = x.Days, Status = x.Entry.Status })
                .ToList();
            report.Gaps = gaps;
            report.ProjectBound = all
                .Where(e => e.Status != KnowledgeStatus.Archived && string.IsNullOrWhiteSpace(e.SupersededBy))
                .Where(e => KnowledgeText.LooksProjectSpecific(e.EffectiveRule))
                .Select(e => e.Id)
                .ToList();
            report.CanonChars = canonChars;

            AddRecommendations(report);
            return report;
        }

        public static ConsolidationPlan Consolidate(
            List<KnowledgeLesson> allLessons,
            Action<KnowledgeLesson> save,
            Func<string?, string, string, string?, string> appendSection,
            Action<DateTime?> rebuildIndex,
            bool dryRun = true,
            DateTime? now = null)
        {
            DateTime reference = now ?? DateTime.UtcNow;
            var plan = new ConsolidationPlan { DryRun = dryRun };
            var all = allLessons
                .Where(e => e.Status != KnowledgeStatus.Archived && string.IsNullOrWhiteSpace(e.SupersededBy))
                .OrderBy(e => e.Id, StringComparer.Ordinal)
                .ToList();

            foreach (var cluster in FindDuplicateClusters(all))
            {
                var losers = cluster.Drop
                    .Select(id => all.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)))
                    .Where(e => e != null)
                    .Select(e => e!)
                    .ToList();
                if (losers.Count == 0) continue;

                plan.Merged += losers.Count;
                plan.Actions.Add(new ConsolidationAction
                {
                    Kind = "merged", Id = cluster.Keep, Topic = cluster.KeepTopic, Related = cluster.Drop,
                    Reason = "similarity " + cluster.Score.ToString("0.00", CultureInfo.InvariantCulture) + " >= " + AgentKnowledgeManager.ReviewThreshold.ToString("0.00", CultureInfo.InvariantCulture)
                });
                if (dryRun) continue;

                var winner = all.First(e => string.Equals(e.Id, cluster.Keep, StringComparison.OrdinalIgnoreCase));
                foreach (var loser in losers)
                {
                    winner.Content = appendSection(winner.Content, "Merged from " + loser.Topic, loser.Content, loser.Rule);
                    winner.AppliesWhen = winner.AppliesWhen.Union(loser.AppliesWhen, StringComparer.OrdinalIgnoreCase).ToList();
                    winner.Symptoms = winner.Symptoms.Union(loser.Symptoms, StringComparer.OrdinalIgnoreCase).ToList();
                    winner.RevitVersions = winner.RevitVersions.Union(loser.RevitVersions, StringComparer.OrdinalIgnoreCase).ToList();
                    loser.Status = KnowledgeStatus.Archived;
                    loser.SupersededBy = winner.Id;
                    loser.UpdatedAt = reference;
                    save(loser);
                }
                winner.UpdatedAt = reference;
                save(winner);
            }

            var live = all.Where(e => e.Status != KnowledgeStatus.Archived).ToList();
            for (int i = 0; i < live.Count; i++)
            {
                for (int j = i + 1; j < live.Count; j++)
                {
                    var a = live[i];
                    var b = live[j];
                    if (!SharesScope(a, b) || KnowledgeText.RuleSimilarity(a, b) >= AgentKnowledgeManager.ContradictionThreshold)
                        continue;

                    bool alreadyPaired = (a.ConflictsWith ?? new List<string>()).Contains(b.Id, StringComparer.OrdinalIgnoreCase) &&
                                         (b.ConflictsWith ?? new List<string>()).Contains(a.Id, StringComparer.OrdinalIgnoreCase);
                    if (alreadyPaired) continue;

                    plan.Conflicted++;
                    plan.Actions.Add(new ConsolidationAction
                    {
                        Kind = "conflicted", Id = a.Id, Topic = a.Topic, Related = new List<string> { b.Id },
                        Reason = "same scope, different rules"
                    });
                    if (dryRun) continue;

                    a.ConflictsWith = (a.ConflictsWith ?? new List<string>()).Union(new[] { b.Id }).ToList();
                    b.ConflictsWith = (b.ConflictsWith ?? new List<string>()).Union(new[] { a.Id }).ToList();
                    a.Status = KnowledgeStatus.Conflicted;
                    b.Status = KnowledgeStatus.Conflicted;
                    a.NeedsReview = true;
                    b.NeedsReview = true;
                    a.UpdatedAt = reference;
                    b.UpdatedAt = reference;
                    save(a);
                    save(b);
                }
            }

            foreach (var entry in live.Where(e => e.Status != KnowledgeStatus.Conflicted && e.Status != KnowledgeStatus.Archived))
            {
                if (entry.Failures != 0) continue;
                bool conflicted = (entry.ConflictsWith ?? new List<string>()).Count > 0;
                bool projectBound = KnowledgeText.LooksProjectSpecific(entry.EffectiveRule);

                if (entry.Successes >= AgentKnowledgeManager.PromotionSuccesses && !conflicted && !projectBound && entry.Status != KnowledgeStatus.Canonical)
                {
                    plan.Promoted++;
                    plan.Actions.Add(new ConsolidationAction { Kind = "promoted", Id = entry.Id, Topic = entry.Topic, Reason = "successes " + entry.Successes + ", failures 0" });
                    if (!dryRun) { entry.Status = KnowledgeStatus.Canonical; entry.UpdatedAt = reference; save(entry); }
                    continue;
                }

                if (entry.Successes >= 1 && entry.Status == KnowledgeStatus.Draft && !conflicted)
                {
                    plan.Actions.Add(new ConsolidationAction { Kind = "confirmed", Id = entry.Id, Topic = entry.Topic, Reason = "successes " + entry.Successes + ", failures 0" });
                    if (!dryRun) { entry.Status = KnowledgeStatus.Confirmed; entry.UpdatedAt = reference; save(entry); }
                }
            }

            foreach (var entry in live.Where(e => e.Hits >= AgentKnowledgeManager.DemotionMinHits && e.Status != KnowledgeStatus.Archived))
            {
                double ratio = entry.Hits == 0 ? 0 : (double)entry.Failures / entry.Hits;
                if (ratio <= AgentKnowledgeManager.DemotionFailureRatio || entry.Status == KnowledgeStatus.Conflicted) continue;
                if (entry.Status == KnowledgeStatus.Draft && entry.NeedsReview) continue;

                plan.Demoted++;
                plan.Actions.Add(new ConsolidationAction { Kind = "demoted", Id = entry.Id, Topic = entry.Topic, Reason = "failures " + entry.Failures + " of " + entry.Hits + " uses" });
                if (!dryRun) { entry.Status = KnowledgeStatus.Draft; entry.NeedsReview = true; entry.UpdatedAt = reference; save(entry); }
            }

            foreach (var entry in live)
            {
                if (entry.Status != KnowledgeStatus.Draft && entry.Status != KnowledgeStatus.Conflicted) continue;
                if (entry.Successes > 0 || (entry.Hits > 0 && entry.Status == KnowledgeStatus.Conflicted)) continue;

                int days = (int)(reference - LastTouched(entry)).TotalDays;
                if (days < AgentKnowledgeManager.ArchiveAfterDays) continue;

                plan.Archived++;
                plan.Actions.Add(new ConsolidationAction { Kind = "archived", Id = entry.Id, Topic = entry.Topic, Reason = "not used for " + days + " days" });
                if (!dryRun) { entry.Status = KnowledgeStatus.Archived; entry.UpdatedAt = reference; save(entry); }
            }

            if (!dryRun) rebuildIndex(reference);
            return plan;
        }

        private static void AddRecommendations(KnowledgeHealthReport report)
        {
            if (report.Conflicts.Count > 0)
                report.Recommendations.Add("Resolve " + report.Conflicts.Count + " conflict(s): keep one rule per scope, then merge or archive the other.");
            if (report.Duplicates.Count > 0)
                report.Recommendations.Add("Run consolidate_knowledge to fold " + report.Duplicates.Sum(d => d.Drop.Count) + " duplicate(s) into their best entry.");
            if (report.Gaps.Count > 0)
                report.Recommendations.Add("Turn the " + report.Gaps.Count + " recorded gap(s) into lessons: the error was seen but no rule covers it.");
            if (report.ProjectBound.Count > 0)
                report.Recommendations.Add("These entries contain element ids or coordinates and will never be promoted: " + string.Join(", ", report.ProjectBound));
            if (report.Stale.Count > 0)
                report.Recommendations.Add(report.Stale.Count + " draft(s) have not been used for " + AgentKnowledgeManager.ArchiveAfterDays + " days and can be archived.");
            if (report.ByStatus.Total > 0 && report.CanonChars > 2800)
                report.Recommendations.Add("Canon uses " + report.CanonChars + " of 3200 characters; tighten the rules or archive dead entries.");
        }

        private static List<HealthDuplicate> FindDuplicateClusters(IEnumerable<KnowledgeLesson> entries)
        {
            var pool = entries
                .Where(e => e.Status != KnowledgeStatus.Archived && string.IsNullOrWhiteSpace(e.SupersededBy))
                .OrderBy(e => e.Id, StringComparer.Ordinal)
                .ToList();

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var clusters = new List<HealthDuplicate>();

            foreach (var seed in pool)
            {
                if (visited.Contains(seed.Id)) continue;

                var group = pool
                    .Where(e => !visited.Contains(e.Id))
                    .Select(e => new { Entry = e, Score = Math.Round(KnowledgeText.Similarity(seed, e), 3) })
                    .Where(x => x.Score >= AgentKnowledgeManager.ReviewThreshold)
                    .ToList();
                if (group.Count < 2) continue;

                var ranked = group
                    .OrderByDescending(x => x.Entry.Successes)
                    .ThenByDescending(x => x.Entry.UpdatedAt)
                    .ThenBy(x => x.Entry.Id, StringComparer.Ordinal)
                    .ToList();

                var keep = ranked[0].Entry;
                visited.Add(keep.Id);
                var drop = new List<string>();
                foreach (var item in ranked.Skip(1))
                {
                    visited.Add(item.Entry.Id);
                    drop.Add(item.Entry.Id);
                }

                clusters.Add(new HealthDuplicate { Keep = keep.Id, KeepTopic = keep.Topic, Drop = drop, Score = ranked[0].Score });
            }

            return clusters;
        }

        private static readonly HashSet<string> GenericScopeTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "revit", "revit api", "revit mcp", "api", "c#", "csharp", "general", "all",
            "execute_csharp", "scripting", "roslyn", "worksharing",
            "revit 2019", "revit 2020", "revit 2021", "revit 2022", "revit 2023",
            "revit 2024", "revit 2025", "revit 2026", "revit 2027", "revit 2028",
            "2019", "2020", "2021", "2022", "2023", "2024", "2025", "2026", "2027", "2028"
        };

        private static readonly HashSet<string> GenericSymptoms = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "compilation failed", "argumentexception", "invalidoperationexception",
            "nullreferenceexception", "exception", "cs1061", "cs0029", "cs0126"
        };

        private static bool IsGenericScopeTag(string tag)
        {
            string normalized = (tag ?? string.Empty).Trim();
            return normalized.Length == 0 || GenericScopeTags.Contains(normalized);
        }

        private static bool IsGenericSymptom(string symptom)
        {
            string normalized = (symptom ?? string.Empty).Trim();
            return normalized.Length < 10 || GenericSymptoms.Contains(normalized);
        }

        private static bool SharesScope(KnowledgeLesson a, KnowledgeLesson b)
        {
            var specificA = a.AppliesWhen.Where(x => !IsGenericScopeTag(x)).Select(x => x.Trim()).ToList();
            var specificB = b.AppliesWhen.Where(x => !IsGenericScopeTag(x)).Select(x => x.Trim()).ToList();

            bool sameSpecificScope = specificA.Any(x => specificB.Any(y => string.Equals(x, y, StringComparison.OrdinalIgnoreCase)));
            if (!sameSpecificScope) return false;

            var symA = a.Symptoms.Where(s => !IsGenericSymptom(s)).Select(s => s.Trim()).ToList();
            var symB = b.Symptoms.Where(s => !IsGenericSymptom(s)).Select(s => s.Trim()).ToList();

            if (symA.Count > 0 && symB.Count > 0)
            {
                return symA.Any(x => symB.Any(y => string.Equals(x, y, StringComparison.OrdinalIgnoreCase)));
            }

            // When at least one entry has no specific symptoms, require meaningful overall similarity
            // so unrelated rules sharing a broad tag are never falsely flagged as conflicts.
            return KnowledgeText.Similarity(a, b) >= AgentKnowledgeManager.ReviewThreshold;
        }

        private static DateTime LastTouched(KnowledgeLesson entry)
        {
            if (entry.LastUsedAt.HasValue && entry.LastUsedAt.Value > DateTime.MinValue) return entry.LastUsedAt.Value;
            if (entry.UpdatedAt > DateTime.MinValue) return entry.UpdatedAt;
            return DateTime.TryParse(entry.Created, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var created)
                ? created : DateTime.UtcNow;
        }
    }
}
