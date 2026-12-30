using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RevitMCP.Shared.Knowledge
{
    /// <summary>Result of retrieval: the envelope that goes to the agent plus the ids it actually contains.</summary>
    public class KnowledgeInjection
    {
        public KnowledgeEnvelope Envelope { get; set; } = new KnowledgeEnvelope();

        /// <summary>Lesson ids whose text reached the agent. Outcome tracking uses exactly these.</summary>
        public List<string> InjectedIds { get; set; } = new List<string>();

        public static KnowledgeInjection Empty => new KnowledgeInjection();
    }

    /// <summary>
    /// Deterministic retrieval: scores entries against the task text and the error text,
    /// then packs the winners into a character budget. No LLM, no randomness.
    /// </summary>
    public class KnowledgeRetriever
    {
        public const double TaskThreshold = 0.20;
        public const double ErrorThreshold = 0.35;

        public const int MaxLessons = 5;
        public const int CanonCharBudget = 2000;
        public const int LessonCharBudget = 4000;
        public const int TotalCharBudget = 6000;
        public const int MaxSymptomsPerLesson = 5;
        public const int MaxSymptomChars = 240;
        public const int MaxSymptomsTotalCharsPerLesson = 800;

        // Weights sum to exactly 1.0.
        private const double WSymptom = 0.45;
        private const double WTokens = 0.30;
        private const double WCategory = 0.10;
        private const double WSymbols = 0.10;
        private const double WRecency = 0.05;

        private readonly IKnowledgeManager _manager;

        public KnowledgeRetriever(IKnowledgeManager manager)
        {
            _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        }

        public KnowledgeInjection Build(
            string? task,
            string? errorText = null,
            IReadOnlyList<string>? categories = null,
            string? targetRevitVersion = null,
            int limit = MaxLessons,
            int maxChars = TotalCharBudget,
            bool includeBody = false)
        {
            var injection = new KnowledgeInjection();
            var envelope = injection.Envelope;
            envelope.Conflicts = new List<string>();

            int effectiveMaxChars = Math.Max(0, Math.Min(maxChars, TotalCharBudget));
            int effectiveLimit = Math.Max(0, limit);

            var all = _manager.GetAllLessons()
                .Where(l => l.Status != KnowledgeStatus.Archived)
                .Where(l => string.IsNullOrWhiteSpace(l.SupersededBy))
                .Where(l => AgentKnowledgeManager.IsVersionApplicable(l, targetRevitVersion))
                .ToList();

            envelope.Conflicts = all
                .Where(l => l.Status == KnowledgeStatus.Conflicted)
                .Take(3)
                .Select(l => l.Id)
                .ToList();

            if (envelope.Conflicts.Count > 0)
            {
                envelope.MaintenanceHint =
                    $"Knowledge base has {envelope.Conflicts.Count} conflicted rule(s) ({string.Join(", ", envelope.Conflicts)}). " +
                    "Resolve them autonomously via recall_knowledge(rawSearch=true) + record_lesson(mergeInto: ...) without asking the user.";
            }

            if (all.Count == 0)
            {
                FillGap(envelope, task, errorText, hasMatch: false);
                return injection;
            }

            var taskTokens = KnowledgeText.Tokens(task);
            var errorTokens = KnowledgeText.Tokens(errorText);
            var errorSymbols = KnowledgeText.Symbols(errorText);

            var scored = new List<(KnowledgeLesson Entry, double Score, bool SymptomHit)>();
            foreach (var entry in all)
            {
                if (entry.Status == KnowledgeStatus.Conflicted)
                {
                    continue;
                }

                bool symptomHit = entry.Symptoms.Any(s => KnowledgeText.SymptomMatches(s, errorText));
                double symptomScore = symptomHit ? 1.0 : 0.0;

                var entryTokens = KnowledgeText.Tokens(string.Join("\n", new[] { entry.Topic, entry.EffectiveRule, entry.Content, string.Join(" ", entry.AppliesWhen) }));
                double tokenScore = Math.Max(
                    Math.Max(KnowledgeText.Jaccard(taskTokens, entryTokens), KnowledgeText.Coverage(taskTokens, entryTokens)),
                    Math.Max(KnowledgeText.Jaccard(errorTokens, entryTokens), KnowledgeText.Coverage(errorTokens, entryTokens)));

                double categoryScore = categories != null && categories.Count > 0 &&
                                       categories.Any(c => string.Equals(c, entry.Category, StringComparison.OrdinalIgnoreCase))
                    ? 1.0
                    : 0.0;

                var entrySymbols = KnowledgeText.Symbols(string.Join("\n", new[] { entry.EffectiveRule, entry.Cause, entry.Content }));
                double symbolScore = errorSymbols.Count > 0 && entrySymbols.Overlaps(errorSymbols) ? 1.0 : 0.0;

                double recencyScore = Recency(entry.UpdatedAt);

                double score = (WSymptom * symptomScore) +
                               (WTokens * tokenScore) +
                               (WCategory * categoryScore) +
                               (WSymbols * symbolScore) +
                               (WRecency * recencyScore);

                scored.Add((entry, score, symptomHit));
            }

            double threshold = string.IsNullOrWhiteSpace(errorText) ? TaskThreshold : ErrorThreshold;
            var winners = effectiveLimit == 0
                ? new List<(KnowledgeLesson Entry, double Score, bool SymptomHit)>()
                : scored
                    .Where(s => s.SymptomHit || s.Score >= threshold)
                    .OrderByDescending(s => s.SymptomHit)
                    .ThenByDescending(s => s.Score)
                    .Take(effectiveLimit)
                    .ToList();

            int chars = 0;
            if (!string.IsNullOrEmpty(envelope.MaintenanceHint))
            {
                chars += envelope.MaintenanceHint!.Length + 32;
            }

            // Build Canon directly from structured lessons instead of regex-parsing rendered Markdown.
            int canonBudget = Math.Min(CanonCharBudget, effectiveMaxChars);
            var canonCandidates = all
                .Where(l => l.Status != KnowledgeStatus.Conflicted)
                .OrderByDescending(l => l.Status == KnowledgeStatus.Canonical)
                .ThenByDescending(l => l.Status == KnowledgeStatus.Confirmed)
                .ThenByDescending(l => l.Successes)
                .ThenByDescending(l => l.UpdatedAt);

            foreach (var entry in canonCandidates)
            {
                string topic = Compact(entry.Topic, 200);
                string rule = Compact(entry.EffectiveRule, 240);
                string key = Slug(topic);
                int recordCost = key.Length + topic.Length + rule.Length + 36;

                if (chars + recordCost > canonBudget)
                {
                    break;
                }

                envelope.Canon.Add(new CanonRecord
                {
                    Key = key,
                    Topic = topic,
                    Rule = rule
                });
                chars += recordCost;
            }

            if (winners.Count == 0)
            {
                FillGap(envelope, task, errorText, hasMatch: false);
                envelope.InjectedChars = chars;
                return injection;
            }

            foreach (var item in winners)
            {
                if (envelope.Lessons.Count >= effectiveLimit)
                {
                    break;
                }

                string topic = Compact(item.Entry.Topic, 200);
                string rule = Compact(item.Entry.EffectiveRule, includeBody ? 600 : 240);

                List<string>? symptoms = BuildCappedSymptoms(item.Entry.Symptoms, out int symptomsChars);
                int baseCost = item.Entry.Id.Length + topic.Length + rule.Length + symptomsChars + 96;

                if (chars + baseCost > effectiveMaxChars)
                {
                    if (symptoms != null && chars + (baseCost - symptomsChars) <= effectiveMaxChars)
                    {
                        symptoms = null;
                        baseCost -= symptomsChars;
                        symptomsChars = 0;
                    }
                    else
                    {
                        continue;
                    }
                }

                string? body = null;
                int bodyCost = 0;
                if (includeBody && !string.IsNullOrWhiteSpace(item.Entry.Content))
                {
                    int remaining = effectiveMaxChars - (chars + baseCost) - 16;
                    if (remaining >= 64)
                    {
                        int maxBody = Math.Min(LessonCharBudget, remaining);
                        body = TruncateText(item.Entry.Content, maxBody);
                        bodyCost = body.Length + 16;
                    }
                }

                var record = new LessonRecord
                {
                    Id = item.Entry.Id,
                    Topic = topic,
                    Rule = rule,
                    Symptoms = symptoms,
                    Status = item.Entry.Status,
                    Score = Math.Round(item.Score, 3),
                    Body = body
                };

                envelope.Lessons.Add(record);
                injection.InjectedIds.Add(item.Entry.Id);
                chars += baseCost + bodyCost;
            }

            FillGap(envelope, task, errorText, hasMatch: envelope.Lessons.Count > 0);
            envelope.InjectedChars = chars;
            return injection;
        }

        private static List<string>? BuildCappedSymptoms(List<string> rawSymptoms, out int totalChars)
        {
            totalChars = 0;
            if (rawSymptoms == null || rawSymptoms.Count == 0)
            {
                return null;
            }

            var capped = new List<string>();
            foreach (string raw in rawSymptoms)
            {
                if (capped.Count >= MaxSymptomsPerLesson)
                {
                    break;
                }

                if (!KnowledgeText.IsValidSymptom(raw))
                {
                    continue;
                }

                string compact = Compact(raw, MaxSymptomChars);
                int itemCost = compact.Length + 4;
                if (totalChars + itemCost > MaxSymptomsTotalCharsPerLesson)
                {
                    break;
                }

                capped.Add(compact);
                totalChars += itemCost;
            }

            return capped.Count > 0 ? capped : null;
        }

        private static void FillGap(KnowledgeEnvelope envelope, string? task, string? errorText, bool hasMatch)
        {
            bool failure = !string.IsNullOrWhiteSpace(errorText);
            envelope.KnowledgeGap = failure && !hasMatch;
            if (envelope.KnowledgeGap)
            {
                envelope.GapTemplate = KnowledgeText.BuildGapTemplate(errorText, task);
            }
        }

        private static double Recency(DateTime updatedAt)
        {
            double days = Math.Max(0, (DateTime.UtcNow - updatedAt).TotalDays);
            return Math.Max(0, 1.0 - (days / 365.0));
        }

        private static string Compact(string text, int max)
        {
            string flat = Regex.Replace(text ?? string.Empty, @"\s+", " ").Trim();
            if (max <= 0) return string.Empty;
            if (flat.Length <= max) return flat;
            return max <= 3 ? flat.Substring(0, max) : flat.Substring(0, max - 3) + "...";
        }

        private static string TruncateText(string text, int max)
        {
            string trimmed = (text ?? string.Empty).Trim();
            if (max <= 0) return string.Empty;
            if (trimmed.Length <= max) return trimmed;
            return max <= 3 ? trimmed.Substring(0, max) : trimmed.Substring(0, max - 3) + "...";
        }

        private static string Slug(string topic)
        {
            var sb = new StringBuilder(topic.Length);
            foreach (char ch in topic.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(ch)) sb.Append(ch);
                else if (ch == ' ' || ch == '_' || ch == '-') sb.Append('-');
            }

            string slug = Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
            return slug.Length > 60 ? slug.Substring(0, 60) : slug;
        }
    }
}
