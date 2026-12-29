using System;
using System.Collections.Generic;

namespace RevitMCP.Shared.Knowledge
{
    public interface IKnowledgeManager
    {
        string StorageDirectory { get; }
        RecordLessonResult RecordLesson(RecordLessonRequest request);
        void RecordOutcome(IEnumerable<string> ids, bool success);
        void RecordOutcome(IEnumerable<string> ids, bool success, string? errorText, string? code);
        void RecordShown(IEnumerable<string> ids);
        void RecordHelpfulOutcome(IEnumerable<string> ids);
        void RegisterGap(string? errorText, string? code);
        List<HealthGap> GetGaps();
        KnowledgeHealthReport GetHealth(DateTime? now = null);
        ConsolidationPlan Consolidate(bool dryRun = true, DateTime? now = null);
        ConsolidationPlan? TryAutoMaintainIfDue(bool force = false, DateTime? now = null);
        string RebuildIndex(DateTime? now = null);
        KnowledgeLesson? FindById(string id);
        List<KnowledgeLesson> GetAllLessons();
        List<KnowledgeLesson> Query(string query, string? category = null);
        string RenderCanon(int maxChars = 2000, string? targetRevitVersion = null);
        string GetAggregatedRules(string? targetRevitVersion = null);
    }
}
