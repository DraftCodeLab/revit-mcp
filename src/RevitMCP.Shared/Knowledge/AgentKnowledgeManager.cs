using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using RevitMCP.Shared.Diagnostics;

namespace RevitMCP.Shared.Knowledge
{
    public class AgentKnowledgeManager : IKnowledgeManager
    {
        public const double ReviewThreshold = 0.60;
        public const double ConflictThreshold = 0.75;
        public const double ContradictionThreshold = 0.50;
        public const int PromotionSuccesses = 3;
        public const double DemotionFailureRatio = 0.40;
        public const int DemotionMinHits = 3;
        public const int ArchiveAfterDays = 91;
        public static readonly TimeSpan AutoMaintenanceInterval = TimeSpan.FromHours(24);

        private readonly string _storageDir;
        private static readonly object _fileLock = new object();
        private static readonly System.Text.Json.JsonSerializerOptions IndentedJsonOptions = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
        private static readonly System.Text.Json.JsonSerializerOptions GapsJsonOptions = CreateGapsJsonOptions();

        private List<KnowledgeLesson>? _cachedLessons;
        private Dictionary<string, KnowledgeLesson>? _cachedById;
        private string _cachedStamp = string.Empty;

        private static System.Text.Json.JsonSerializerOptions CreateGapsJsonOptions()
        {
            var options = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
            options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
            return options;
        }

        public AgentKnowledgeManager(string? storageDir = null)
        {
            _storageDir = string.IsNullOrWhiteSpace(storageDir) ? McpStorageContext.KnowledgeDirectory : storageDir!;
            if (!Directory.Exists(_storageDir)) Directory.CreateDirectory(_storageDir);
        }

        public string StorageDirectory => _storageDir;

        public RecordLessonResult RecordLesson(RecordLessonRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.Topic)) throw new ArgumentException("Topic cannot be empty", nameof(request));

            var incoming = new KnowledgeLesson
            {
                Id = KnowledgeFileRepository.SanitizeFileName(request.Topic.Trim()),
                Topic = request.Topic.Trim(),
                Category = string.IsNullOrWhiteSpace(request.Category) ? "General" : request.Category.Trim(),
                RevitVersions = request.RevitVersions?.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).Distinct().ToList() ?? new List<string>(),
                Content = request.Content?.Trim() ?? string.Empty,
                AppliesWhen = Clean(request.AppliesWhen),
                Symptoms = CleanSymptoms(request.Symptoms),
                Cause = string.IsNullOrWhiteSpace(request.Cause) ? null : request.Cause!.Trim(),
                Rule = string.IsNullOrWhiteSpace(request.Rule) ? null : request.Rule!.Trim(),
                CodeRef = string.IsNullOrWhiteSpace(request.CodeRef) ? null : request.CodeRef!.Trim()
            };

            var result = new RecordLessonResult();
            if (incoming.AppliesWhen.Count == 0 && incoming.Symptoms.Count == 0)
            {
                result.Status = "rejected";
                result.Reasons.Add("missing_scope");
                return result;
            }

            lock (_fileLock)
            {
                if (!string.IsNullOrWhiteSpace(request.MergeInto))
                {
                    var target = FindByIdUnlocked(request.MergeInto!);
                    if (target == null)
                    {
                        result.Status = "rejected";
                        result.Reasons.Add("merge_target_not_found");
                        return result;
                    }

                    target.Content = AppendSection(target.Content, incoming.Category, incoming.Content, incoming.Rule);
                    if (!string.IsNullOrWhiteSpace(incoming.Rule))
                        target.Rule = incoming.Rule;
                    if (!string.IsNullOrWhiteSpace(incoming.Cause))
                        target.Cause = incoming.Cause;
                    if (!string.IsNullOrWhiteSpace(incoming.CodeRef))
                        target.CodeRef = incoming.CodeRef;
                    if (incoming.AppliesWhen.Count > 0)
                        target.AppliesWhen = target.AppliesWhen.Union(incoming.AppliesWhen, StringComparer.OrdinalIgnoreCase).ToList();
                    target.Symptoms = target.Symptoms.Union(incoming.Symptoms, StringComparer.OrdinalIgnoreCase).ToList();
                    target.RevitVersions = target.RevitVersions.Union(incoming.RevitVersions, StringComparer.OrdinalIgnoreCase).ToList();

                    if (target.Status == KnowledgeStatus.Conflicted || (target.ConflictsWith != null && target.ConflictsWith.Count > 0))
                    {
                        var partnerIds = target.ConflictsWith != null
                            ? new List<string>(target.ConflictsWith)
                            : new List<string>();
                        target.ConflictsWith = null;
                        target.NeedsReview = false;
                        target.Status = target.Successes >= 1 && target.Failures == 0
                            ? KnowledgeStatus.Confirmed
                            : KnowledgeStatus.Draft;

                        foreach (string partnerId in partnerIds)
                        {
                            var partner = FindByIdUnlocked(partnerId);
                            if (partner == null || partner.ConflictsWith == null) continue;
                            int removed = partner.ConflictsWith.RemoveAll(id => string.Equals(id, target.Id, StringComparison.OrdinalIgnoreCase));
                            if (removed > 0)
                            {
                                if (partner.ConflictsWith.Count == 0)
                                    partner.ConflictsWith = null;
                                partner.UpdatedAt = DateTime.UtcNow;
                                SaveUnlocked(partner);
                            }
                        }
                    }

                    target.UpdatedAt = DateTime.UtcNow;
                    SaveUnlocked(target);

                    result.Status = "merged";
                    result.Entry = target;
                    return result;
                }

                var all = GetAllLessonsUnlocked();
                var similar = all
                    .Where(e => e.Status != KnowledgeStatus.Archived && string.IsNullOrWhiteSpace(e.SupersededBy))
                    .Select(e => new SimilarEntry { Id = e.Id, Topic = e.Topic, Status = e.Status, Score = Math.Round(KnowledgeText.Similarity(incoming, e), 3) })
                    .Where(s => s.Score >= ReviewThreshold)
                    .OrderByDescending(s => s.Score)
                    .ToList();

                if (similar.Count > 0)
                {
                    result.Similar = similar;
                    bool highOverlap = similar[0].Score >= ConflictThreshold;
                    bool callerExplained = !string.IsNullOrWhiteSpace(request.DistinctReason) && request.DistinctReason!.Trim().Length >= 20;
                    if (!callerExplained)
                    {
                        result.Status = "needs_resolution";
                        result.Reasons.Add(highOverlap ? "conflict_suspected" : "similar_entry_exists");
                        result.Reasons.Add("pass mergeInto to update the existing entry, or distinctReason (>=20 chars) explaining why both are needed");
                        return result;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(request.DistinctReason))
                {
                    incoming.DistinctReason = request.DistinctReason!.Trim();
                }

                string filePath = Path.Combine(_storageDir, incoming.Id + ".md");
                var existingSameId = all.FirstOrDefault(e => string.Equals(e.Id, incoming.Id, StringComparison.OrdinalIgnoreCase));
                if (existingSameId != null)
                {
                    incoming.Content = AppendSection(existingSameId.Content, incoming.Category, incoming.Content, incoming.Rule);
                    incoming.AppliesWhen = existingSameId.AppliesWhen.Union(incoming.AppliesWhen, StringComparer.OrdinalIgnoreCase).ToList();
                    incoming.Symptoms = existingSameId.Symptoms.Union(incoming.Symptoms, StringComparer.OrdinalIgnoreCase).ToList();
                    incoming.RevitVersions = existingSameId.RevitVersions.Union(incoming.RevitVersions, StringComparer.OrdinalIgnoreCase).ToList();
                    if (string.IsNullOrWhiteSpace(incoming.Rule)) incoming.Rule = existingSameId.Rule;
                    if (string.IsNullOrWhiteSpace(incoming.Cause)) incoming.Cause = existingSameId.Cause;
                    if (string.IsNullOrWhiteSpace(incoming.CodeRef)) incoming.CodeRef = existingSameId.CodeRef;
                    incoming.Supersedes = existingSameId.Supersedes;
                    incoming.ConflictsWith = existingSameId.ConflictsWith != null
                        ? existingSameId.ConflictsWith.Where(c => !string.Equals(c, incoming.Id, StringComparison.OrdinalIgnoreCase)).ToList()
                        : null;
                    if (incoming.ConflictsWith != null && incoming.ConflictsWith.Count == 0)
                        incoming.ConflictsWith = null;
                    incoming.Hits = existingSameId.Hits;
                    incoming.Successes = existingSameId.Successes;
                    incoming.Failures = existingSameId.Failures;
                    incoming.Created = existingSameId.Created;
                    incoming.LastUsedAt = existingSameId.LastUsedAt;
                    incoming.Status = existingSameId.Status;
                }
                else
                {
                    incoming.Status = KnowledgeStatus.Draft;
                }

                incoming.FilePath = filePath;
                incoming.UpdatedAt = DateTime.UtcNow;

                var externalSimilar = similar
                    .Where(s => !string.Equals(s.Id, incoming.Id, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (externalSimilar.Count > 0 && externalSimilar[0].Score >= ConflictThreshold)
                {
                    var against = all.FirstOrDefault(e => string.Equals(e.Id, externalSimilar[0].Id, StringComparison.OrdinalIgnoreCase));
                    bool sameRule = against != null && KnowledgeText.RuleSimilarity(incoming, against) >= ContradictionThreshold;

                    if (sameRule)
                    {
                        incoming.NeedsReview = true;
                        if (!string.IsNullOrWhiteSpace(request.DistinctReason)) incoming.DistinctReason = request.DistinctReason!.Trim();
                    }
                    else
                    {
                        incoming.Status = KnowledgeStatus.Conflicted;
                        incoming.NeedsReview = true;
                        incoming.ConflictsWith = externalSimilar
                            .Where(s => s.Score >= ConflictThreshold)
                            .Select(s => s.Id)
                            .Where(id => !string.Equals(id, incoming.Id, StringComparison.OrdinalIgnoreCase))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();
                        if (against != null)
                        {
                            against.ConflictsWith = (against.ConflictsWith ?? new List<string>())
                                .Union(new[] { incoming.Id }, StringComparer.OrdinalIgnoreCase)
                                .Where(id => !string.Equals(id, against.Id, StringComparison.OrdinalIgnoreCase))
                                .ToList();
                            against.NeedsReview = true;
                            if (against.Status != KnowledgeStatus.Archived) against.Status = KnowledgeStatus.Conflicted;
                            SaveUnlocked(against);
                        }
                        if (!string.IsNullOrWhiteSpace(request.DistinctReason)) incoming.DistinctReason = request.DistinctReason!.Trim();
                    }
                }
                else if (!string.IsNullOrWhiteSpace(request.DistinctReason))
                {
                    incoming.DistinctReason = request.DistinctReason!.Trim();
                }

                SaveUnlocked(incoming);
                result.Status = incoming.Status == KnowledgeStatus.Conflicted ? "conflict" : "created";
                result.Entry = incoming;
                if (incoming.Status == KnowledgeStatus.Conflicted) result.Reasons.Add("different_rule_for_same_scope");
                return result;
            }
        }

        public void RecordOutcome(IEnumerable<string> ids, bool success) => RecordOutcome(ids, success, null, null);

        public void RecordOutcome(IEnumerable<string> ids, bool success, string? errorText, string? code)
        {
            var distinctIds = ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (distinctIds.Count == 0) return;

            lock (_fileLock)
            {
                foreach (string id in distinctIds)
                {
                    var entry = FindByIdUnlocked(id);
                    if (entry == null) continue;

                    entry.Hits++;
                    if (IsAttributed(entry, errorText, code))
                    {
                        if (success) entry.Successes++;
                        else entry.Failures++;
                    }

                    entry.LastUsedAt = DateTime.UtcNow;
                    SaveUnlocked(entry);
                }
            }
        }

        public void RecordShown(IEnumerable<string> ids)
        {
            var distinctIds = ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (distinctIds.Count == 0) return;

            lock (_fileLock)
            {
                foreach (string id in distinctIds)
                {
                    var entry = FindByIdUnlocked(id);
                    if (entry == null) continue;

                    entry.Hits++;
                    entry.LastUsedAt = DateTime.UtcNow;
                    SaveUnlocked(entry);
                }
            }
        }

        public void RecordHelpfulOutcome(IEnumerable<string> ids)
        {
            var distinctIds = ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (distinctIds.Count == 0) return;

            lock (_fileLock)
            {
                foreach (string id in distinctIds)
                {
                    var entry = FindByIdUnlocked(id);
                    if (entry == null) continue;

                    entry.Hits++;
                    entry.Successes++;
                    entry.LastUsedAt = DateTime.UtcNow;
                    SaveUnlocked(entry);
                }
            }
        }

        public void RegisterGap(string? errorText, string? code)
        {
            if (string.IsNullOrWhiteSpace(errorText)) return;

            var template = KnowledgeText.BuildGapTemplate(errorText, code);
            string sample = FirstLine(errorText!);

            lock (_fileLock)
            {
                var gaps = ReadGapsUnlocked();
                var gap = gaps.FirstOrDefault(g =>
                    string.Equals(g.ExceptionType, template.ExceptionType, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(g.Member, template.Member, StringComparison.OrdinalIgnoreCase));

                if (gap == null)
                {
                    gap = new HealthGap { ExceptionType = template.ExceptionType ?? string.Empty, Member = template.Member ?? string.Empty, Sample = sample };
                    gaps.Add(gap);
                }

                gap.Count++;
                gap.LastSeen = DateTime.UtcNow;
                if (string.IsNullOrWhiteSpace(gap.Sample)) gap.Sample = sample;
                if (gaps.Count > 200)
                {
                    gaps = gaps
                        .OrderByDescending(g => g.Count)
                        .ThenByDescending(g => g.LastSeen)
                        .Take(200)
                        .ToList();
                }
                WriteGapsUnlocked(gaps);
            }
        }

        public List<HealthGap> GetGaps()
        {
            lock (_fileLock)
            {
                return ReadGapsUnlocked().OrderByDescending(g => g.Count).ThenBy(g => g.ExceptionType, StringComparer.Ordinal).ToList();
            }
        }

        public KnowledgeHealthReport GetHealth(DateTime? now = null)
        {
            lock (_fileLock)
            {
                var all = GetAllLessonsUnlocked();
                var gaps = ReadGapsUnlocked().OrderByDescending(g => g.Count).ThenBy(g => g.ExceptionType, StringComparer.Ordinal).ToList();
                return KnowledgeConsolidator.GetHealth(all, gaps, KnowledgeSearchService.RenderCanon(all, 3200).Length, now);
            }
        }

        public ConsolidationPlan Consolidate(bool dryRun = true, DateTime? now = null)
        {
            lock (_fileLock)
            {
                return KnowledgeConsolidator.Consolidate(GetAllLessonsUnlocked(), SaveUnlocked, AppendSection, r => RebuildIndexUnlocked(r), dryRun, now);
            }
        }

        public ConsolidationPlan? TryAutoMaintainIfDue(bool force = false, DateTime? now = null)
        {
            DateTime reference = now ?? DateTime.UtcNow;
            try
            {
                lock (_fileLock)
                {
                    string stampPath = Path.Combine(_storageDir, ".maintenance.stamp");
                    if (!force && File.Exists(stampPath))
                    {
                        string raw = File.ReadAllText(stampPath, Encoding.UTF8).Trim();
                        if (DateTime.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture,
                                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                                out DateTime lastRun) &&
                            (reference - lastRun) < AutoMaintenanceInterval)
                        {
                            return null;
                        }
                    }

                    var all = GetAllLessonsUnlocked();
                    var plan = all.Count > 0
                        ? KnowledgeConsolidator.Consolidate(all, SaveUnlocked, AppendSection, r => RebuildIndexUnlocked(r), dryRun: false, now: reference)
                        : new ConsolidationPlan { DryRun = false };

                    KnowledgeFileRepository.WriteAtomic(stampPath, reference.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
                    return plan;
                }
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("AgentKnowledgeManager.TryAutoMaintainIfDue", caughtEx);
                return null;
            }
        }

        public string RebuildIndex(DateTime? now = null)
        {
            lock (_fileLock)
            {
                return RebuildIndexUnlocked(now);
            }
        }

        private string RebuildIndexUnlocked(DateTime? now = null)
        {
            var index = GetAllLessonsUnlocked().Select(e => new
            {
                id = e.Id, file = Path.GetFileName(e.FilePath), key = e.Key,
                status = e.Status.ToString(), hits = e.Hits, successes = e.Successes,
                failures = e.Failures, updatedAt = e.UpdatedAt
            }).ToList();

            string path = Path.Combine(_storageDir, "index.json");
            string json = System.Text.Json.JsonSerializer.Serialize(new { generatedAt = now ?? DateTime.UtcNow, entries = index }, IndentedJsonOptions);
            KnowledgeFileRepository.WriteAtomic(path, json);
            return path;
        }

        public KnowledgeLesson? FindById(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            lock (_fileLock)
            {
                return FindByIdUnlocked(id);
            }
        }

        public List<KnowledgeLesson> GetAllLessons()
        {
            lock (_fileLock)
            {
                return new List<KnowledgeLesson>(GetAllLessonsUnlocked());
            }
        }

        public List<KnowledgeLesson> Query(string query, string? category = null)
            => KnowledgeSearchService.Query(GetAllLessons(), query, category);

        public string RenderCanon(int maxChars = 2000, string? targetRevitVersion = null)
            => KnowledgeSearchService.RenderCanon(GetAllLessons(), maxChars, targetRevitVersion);

        public string GetAggregatedRules(string? targetRevitVersion = null)
            => KnowledgeSearchService.GetAggregatedRules(GetAllLessons(), targetRevitVersion);

        public static bool IsVersionApplicable(KnowledgeLesson lesson, string? targetRevitVersion)
            => KnowledgeSearchService.IsVersionApplicable(lesson, targetRevitVersion);

        private KnowledgeLesson? FindByIdUnlocked(string id)
        {
            EnsureCacheUnlocked();
            if (_cachedById != null && _cachedById.TryGetValue(id, out var found))
            {
                return found;
            }
            return null;
        }

        private List<KnowledgeLesson> GetAllLessonsUnlocked()
        {
            EnsureCacheUnlocked();
            return _cachedLessons!;
        }

        private void EnsureCacheUnlocked()
        {
            if (!Directory.Exists(_storageDir))
            {
                _cachedLessons = new List<KnowledgeLesson>();
                _cachedById = new Dictionary<string, KnowledgeLesson>(StringComparer.OrdinalIgnoreCase);
                _cachedStamp = string.Empty;
                return;
            }

            string[] files = Directory.GetFiles(_storageDir, "*.md");
            string stamp = ComputeDirectoryStamp(files);
            if (_cachedLessons != null && _cachedById != null && string.Equals(stamp, _cachedStamp, StringComparison.Ordinal))
            {
                return;
            }

            var list = new List<KnowledgeLesson>(files.Length);
            bool anyRepaired = false;
            foreach (var file in files)
            {
                try
                {
                    var lesson = KnowledgeFileRepository.ParseLessonFile(file, _fileLock, out bool wasRepaired);
                    if (lesson != null)
                    {
                        if (wasRepaired)
                        {
                            try
                            {
                                KnowledgeFileRepository.Save(_storageDir, _fileLock, lesson);
                                anyRepaired = true;
                            }
                            catch (Exception repairEx)
                            {
                                ExceptionTrace.Log("AgentKnowledgeManager.Repair", repairEx);
                            }
                        }
                        list.Add(lesson);
                    }
                }
                catch (Exception caughtEx) { ExceptionTrace.Log("AgentKnowledgeManager", caughtEx); }
            }

            if (anyRepaired)
            {
                stamp = ComputeDirectoryStamp(Directory.GetFiles(_storageDir, "*.md"));
            }

            _cachedLessons = list.OrderByDescending(l => l.Created, StringComparer.Ordinal).ToList();
            _cachedById = new Dictionary<string, KnowledgeLesson>(_cachedLessons.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var lesson in _cachedLessons)
            {
                if (!string.IsNullOrWhiteSpace(lesson.Id) && !_cachedById.ContainsKey(lesson.Id))
                {
                    _cachedById[lesson.Id] = lesson;
                }
            }
            _cachedStamp = stamp;
        }

        private static string ComputeDirectoryStamp(string[] files)
        {
            if (files.Length == 0) return "0";
            long maxTicks = 0;
            long totalLen = 0;
            foreach (string file in files)
            {
                try
                {
                    var fi = new FileInfo(file);
                    long ticks = fi.LastWriteTimeUtc.Ticks;
                    if (ticks > maxTicks) maxTicks = ticks;
                    totalLen += fi.Length;
                }
                catch (Exception caughtEx) { ExceptionTrace.Log("AgentKnowledgeManager", caughtEx); }
            }
            return $"{files.Length}:{maxTicks}:{totalLen}";
        }

        private void InvalidateCacheUnlocked()
        {
            _cachedLessons = null;
            _cachedById = null;
            _cachedStamp = string.Empty;
        }

        private void SaveUnlocked(KnowledgeLesson lesson)
        {
            KnowledgeFileRepository.Save(_storageDir, _fileLock, lesson);
            InvalidateCacheUnlocked();
        }

        private List<HealthGap> ReadGapsUnlocked()
        {
            string path = Path.Combine(_storageDir, "gaps.json");
            try
            {
                if (!File.Exists(path)) return new List<HealthGap>();
                string json = File.ReadAllText(path, Encoding.UTF8);
                return System.Text.Json.JsonSerializer.Deserialize<List<HealthGap>>(json) ?? new List<HealthGap>();
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("AgentKnowledgeManager", caughtEx); return new List<HealthGap>(); }
        }

        private void WriteGapsUnlocked(List<HealthGap> gaps)
        {
            string path = Path.Combine(_storageDir, "gaps.json");
            string json = System.Text.Json.JsonSerializer.Serialize(gaps, GapsJsonOptions);
            KnowledgeFileRepository.WriteAtomic(path, json);
        }

        private static bool IsAttributed(KnowledgeLesson entry, string? errorText, string? code)
        {
            if (!string.IsNullOrWhiteSpace(errorText) && entry.Symptoms.Any(s => KnowledgeText.SymptomMatches(s, errorText!)))
                return true;
            return !string.IsNullOrWhiteSpace(entry.CodeRef) && !string.IsNullOrWhiteSpace(code) &&
                   code!.IndexOf(entry.CodeRef!, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string FirstLine(string text)
        {
            string line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? text.Trim();
            return line.Length <= 300 ? line : line.Substring(0, 297) + "...";
        }

        private static List<string> Clean(IEnumerable<string>? values)
            => values?.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? new List<string>();

        private static List<string> CleanSymptoms(IEnumerable<string>? values)
            => values?.Where(KnowledgeText.IsValidSymptom).Select(v => v.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? new List<string>();

        private static string AppendSection(string? existing, string category, string content, string? rule)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(existing)) { sb.AppendLine(existing!.TrimEnd()); sb.AppendLine(); }
            sb.AppendLine($"#### Update {DateTime.UtcNow:yyyy-MM-dd} ({category})");
            if (!string.IsNullOrWhiteSpace(rule)) { sb.AppendLine("Rule: " + rule!.Trim()); sb.AppendLine(); }
            sb.Append(content?.Trim() ?? string.Empty);
            return sb.ToString().TrimEnd();
        }
    }
}
