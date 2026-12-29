using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RevitMCP.Shared.Knowledge;
using Xunit;

namespace RevitMCP.Tests
{
    public class KnowledgeManagerTests : IDisposable
    {
        private static readonly System.Text.Json.JsonSerializerOptions CaseInsensitiveOptions = new() { PropertyNameCaseInsensitive = true };
        private readonly string _tempDir;
        private readonly AgentKnowledgeManager _manager;

        public KnowledgeManagerTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "RevitMcpKnowledgeTests_" + Guid.NewGuid().ToString("N"));
            _manager = new AgentKnowledgeManager(_tempDir);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempDir))
            {
                try { Directory.Delete(_tempDir, true); } catch { }
            }
        }

        private static RecordLessonRequest Lesson(string topic, string content, string category = "Geometry", params string[] appliesWhen)
        {
            return new RecordLessonRequest
            {
                Topic = topic,
                Category = category,
                Content = content,
                AppliesWhen = appliesWhen.Length > 0 ? appliesWhen.ToList() : new List<string> { "general Revit API work" }
            };
        }

        [Fact]
        public void RecordLesson_CreatesMarkdownFileWithFrontmatter()
        {
            var request = new RecordLessonRequest
            {
                Topic = "Wall Creation Coordinates",
                Category = "Geometry",
                RevitVersions = new List<string> { "2024", "2025" },
                AppliesWhen = new List<string> { "creating walls from numeric input" },
                Content = "### Проблема\nКоординаты в Revit API задаются в футах, а не миллиметрах.\n### Решение\nВсегда делить на 304.8."
            };

            var result = _manager.RecordLesson(request);
            var lesson = result.Entry;

            Assert.Equal("created", result.Status);
            Assert.NotNull(lesson);
            Assert.Equal("Wall Creation Coordinates", lesson.Topic);
            Assert.Equal("Geometry", lesson.Category);
            Assert.True(File.Exists(lesson.FilePath));

            string fileContent = File.ReadAllText(lesson.FilePath);
            Assert.Contains("---", fileContent);
            Assert.Contains("topic: \"Wall Creation Coordinates\"", fileContent);
            Assert.Contains("category: \"Geometry\"", fileContent);
            Assert.Contains("Координаты в Revit API задаются в футах", fileContent);
            Assert.Contains("appliesWhen:", fileContent);
        }

        [Fact]
        public void RecordLesson_RejectsLessonWithoutScope()
        {
            var result = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Something happened",
                Category = "General",
                Content = "No scope at all."
            });

            Assert.Equal("rejected", result.Status);
            Assert.Contains("missing_scope", result.Reasons);
            Assert.Empty(_manager.GetAllLessons());
        }

        [Fact]
        public void RecordLesson_RequiresResolutionForSimilarEntry()
        {
            var first = _manager.RecordLesson(Lesson(
                "Dimension.Curve requires bound curve",
                "The getter Dimension.Curve throws ArgumentException on unbound lines.",
                "Annotations",
                "reading dimension geometry"));
            Assert.Equal("created", first.Status);

            var second = _manager.RecordLesson(Lesson(
                "Dimension.Curve requires bound curve",
                "The getter Dimension.Curve throws ArgumentException when the line is unbounded.",
                "Annotations",
                "reading dimension geometry"));
            Assert.Equal("needs_resolution", second.Status);
            Assert.NotEmpty(second.Similar);
            Assert.Equal(first.Entry!.Id, second.Similar[0].Id);
            Assert.Null(second.Entry);

            var accepted = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Dimension.Curve requires bound curve",
                Category = "Annotations",
                Content = "Same symptom, but also applies to SpotDimension segments.",
                AppliesWhen = new List<string> { "reading dimension geometry" },
                DistinctReason = "Covers SpotDimension segment access, not only Dimension.Curve."
            });
            Assert.NotEqual("needs_resolution", accepted.Status);
            Assert.NotNull(accepted.Entry);
        }

        [Fact]
        public void RecordLesson_MergeIntoUpdatesExistingEntry()
        {
            var first = _manager.RecordLesson(Lesson(
                "Duplicate mark warning",
                "DuplicateMark warnings are suppressed by DeleteWarning.",
                "Transactions",
                "inserting elements with duplicate marks"));
            Assert.Equal("created", first.Status);

            var merged = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Duplicate mark warning",
                Category = "Transactions",
                Content = "Also applies to copied elements after CopyElements.",
                AppliesWhen = new List<string> { "inserting elements with duplicate marks" },
                MergeInto = first.Entry!.Id
            });

            Assert.Equal("merged", merged.Status);
            Assert.Equal(first.Entry!.Id, merged.Entry!.Id);

            var lessons = _manager.GetAllLessons();
            Assert.Single(lessons);
            Assert.Contains("CopyElements", lessons[0].Content);
        }

        [Fact]
        public void Query_FindsLessonsByKeyword()
        {
            _manager.RecordLesson(Lesson("Duplicate Mark Warning", "Предупреждение DuplicateMark подавляется через DeleteWarning.", "Transactions"));
            _manager.RecordLesson(Lesson("Column Insertion", "Колонны привязываются к уровням.", "Geometry"));

            var searchMark = _manager.Query("DuplicateMark");
            Assert.Single(searchMark);
            Assert.Equal("Duplicate Mark Warning", searchMark[0].Topic);

            var searchGeo = _manager.Query("", category: "Geometry");
            Assert.Single(searchGeo);
            Assert.Equal("Column Insertion", searchGeo[0].Topic);
        }

        [Fact]
        public void GetAggregatedRules_FormatsMarkdown()
        {
            _manager.RecordLesson(Lesson("Rule 1", "Do not call TaskDialog.Show.", "API"));

            string markdown = _manager.GetAggregatedRules();

            Assert.Contains("# Revit MCP Knowledge Base", markdown);
            Assert.Contains("Do not call TaskDialog.Show", markdown);
        }

        [Fact]
        public void RecordOutcome_IncrementsUsageCounters()
        {
            var request = Lesson("Unbound curve", "Check IsBound before reading Curve.", "Annotations");
            request.Symptoms = new List<string> { "The input curve is not bound." };
            var saved = _manager.RecordLesson(request);
            string savedId = saved.Entry!.Id;

            _manager.RecordOutcome(new[] { savedId }, true, "ArgumentException: The input curve is not bound.", null);
            _manager.RecordOutcome(new[] { savedId }, false, "ArgumentException: The input curve is not bound.", null);

            var lesson = _manager.FindById(savedId);
            Assert.NotNull(lesson);
            Assert.Equal(2, lesson.Hits);
            Assert.Equal(1, lesson.Successes);
            Assert.Equal(1, lesson.Failures);
        }

        [Fact]
        public void RecordOutcome_OnlyAttributesMatchingEntries()
        {
            var request = Lesson("Unbound curve", "Check IsBound before reading Curve.", "Annotations");
            request.Symptoms = new List<string> { "The input curve is not bound." };
            string savedId = _manager.RecordLesson(request).Entry!.Id;

            _manager.RecordOutcome(new[] { savedId }, true, null, null);
            var afterHit = _manager.FindById(savedId)!;
            Assert.Equal(1, afterHit.Hits);
            Assert.Equal(0, afterHit.Successes);

            _manager.RecordOutcome(new[] { savedId }, false, "Some unrelated failure", "var x = 1;");
            var afterMiss = _manager.FindById(savedId)!;
            Assert.Equal(2, afterMiss.Hits);
            Assert.Equal(0, afterMiss.Failures);

            _manager.RecordOutcome(new[] { savedId }, false, "ArgumentException: The input curve is not bound.", null);
            var afterMatch = _manager.FindById(savedId)!;
            Assert.Equal(3, afterMatch.Hits);
            Assert.Equal(1, afterMatch.Failures);
        }

        [Fact]
        public void RegisterGap_CountsRepeatedUnknownErrors()
        {
            _manager.RegisterGap("ArgumentException: The input curve is not bound.", "var c = dim.Curve;");
            _manager.RegisterGap("ArgumentException: The input curve is not bound.", "var c = dim.Curve;");

            var gaps = _manager.GetGaps();
            Assert.Single(gaps);
            Assert.Equal(2, gaps[0].Count);
            Assert.Equal("ArgumentException", gaps[0].ExceptionType);

            var report = _manager.GetHealth();
            Assert.Single(report.Gaps);
            Assert.Contains(report.Recommendations, r => r.Contains("gap"));
        }

        [Fact]
        public void GetHealth_ReportsDuplicatesConflictsAndCounts()
        {
            RecordNearDuplicatePair(out _, out _);

            var report = _manager.GetHealth();

            Assert.False(report.IsEmpty);
            Assert.Equal(2, report.ByStatus.Total);
            Assert.Single(report.Duplicates);
            Assert.Equal(2, report.Duplicates[0].Drop.Count + 1);
            Assert.NotNull(report.Recommendations);
        }

        [Fact]
        public void Consolidate_DryRunReportsPlanWithoutWriting()
        {
            RecordNearDuplicatePair(out var first, out var second);

            var plan = _manager.Consolidate(dryRun: true);

            Assert.True(plan.DryRun);
            Assert.Equal(1, plan.Merged);
            Assert.Equal(KnowledgeStatus.Draft, _manager.FindById(first)!.Status);
            Assert.Equal(KnowledgeStatus.Draft, _manager.FindById(second)!.Status);
        }

        [Fact]
        public void Consolidate_MergesDuplicatesIntoNewestProvenEntry()
        {
            RecordNearDuplicatePair(out var first, out var second);
            string keepId = _manager.GetHealth().Duplicates[0].Keep;

            var plan = _manager.Consolidate(dryRun: false);

            Assert.Equal(1, plan.Merged);
            var keep = _manager.FindById(keepId)!;
            var drop = _manager.FindById(keepId == first ? second : first)!;
            Assert.Equal(KnowledgeStatus.Archived, drop.Status);
            Assert.Equal(keepId, drop.SupersededBy);
            Assert.Contains("Merged from", keep.Content);
            Assert.True(File.Exists(Path.Combine(_tempDir, "index.json")));
        }

        [Fact]
        public void Consolidate_PromotesProvenEntryToCanonical()
        {
            var request = Lesson("Bound curve rule", "Call MakeBound before reading Curve.", "Annotations", "reading dimension curves");
            request.Symptoms = new List<string> { "The input curve is not bound." };
            request.Rule = "Call MakeBound before reading Dimension.Curve.";
            string id = _manager.RecordLesson(request).Entry!.Id;

            for (int i = 0; i < 3; i++)
            {
                _manager.RecordOutcome(new[] { id }, true, "ArgumentException: The input curve is not bound.", null);
            }

            var plan = _manager.Consolidate(dryRun: false);

            Assert.Equal(1, plan.Promoted);
            Assert.Equal(KnowledgeStatus.Canonical, _manager.FindById(id)!.Status);
            Assert.Contains("Call MakeBound before reading Dimension.Curve.", _manager.RenderCanon());
        }

        [Fact]
        public void Consolidate_NeverPromotesProjectBoundRule()
        {
            var request = Lesson("Element 3522942 offset", "Element 3522942 needs 250.5 mm offset.", "Annotations", "offsetting this element");
            request.Symptoms = new List<string> { "offset rejected" };
            request.Rule = "Offset element 3522942 by 250.5 mm.";
            string id = _manager.RecordLesson(request).Entry!.Id;

            for (int i = 0; i < 3; i++)
            {
                _manager.RecordOutcome(new[] { id }, true, "offset rejected", null);
            }

            var plan = _manager.Consolidate(dryRun: false);

            Assert.Equal(0, plan.Promoted);
            Assert.NotEqual(KnowledgeStatus.Canonical, _manager.FindById(id)!.Status);
            Assert.Contains(id, _manager.GetHealth().ProjectBound);
        }

        [Fact]
        public void Consolidate_ArchivesDraftsNobodyUsed()
        {
            string id = _manager.RecordLesson(Lesson("Dead rule", "Nobody used this.", "General", "rare case")).Entry!.Id;

            var plan = _manager.Consolidate(dryRun: false, now: DateTime.UtcNow.AddDays(120));

            Assert.Equal(1, plan.Archived);
            Assert.Equal(KnowledgeStatus.Archived, _manager.FindById(id)!.Status);
            Assert.True(File.Exists(_manager.FindById(id)!.FilePath));
        }

        [Fact]
        public void Consolidate_IsIdempotent()
        {
            RecordNearDuplicatePair(out _, out _);
            _manager.Consolidate(dryRun: false);

            var second = _manager.Consolidate(dryRun: false);

            Assert.Equal(0, second.Merged);
            Assert.Equal(0, second.Archived);
        }

        private void RecordNearDuplicatePair(out string first, out string second)
        {
            var a = Lesson(
                "Dimension curve must be bound",
                "Reading Dimension.Curve on an unbound line throws ArgumentException.",
                "Annotations",
                "reading dimension curves in plan");
            a.Symptoms = new List<string> { "The input curve is not bound." };
            first = _manager.RecordLesson(a).Entry!.Id;

            var b = Lesson(
                "Dimension curve must be bound before use",
                "Reading Dimension.Curve on an unbound line throws ArgumentException.",
                "Annotations",
                "reading dimension curves in plan");
            b.Symptoms = new List<string> { "The input curve is not bound." };
            b.DistinctReason = "Second wording kept on purpose: the scope names the call order explicitly.";
            second = _manager.RecordLesson(b).Entry!.Id;
        }

        [Fact]
        public void RenderCanon_IncludesDraftEntriesSoLegacyLessonsAreVisible()
        {
            var saved = _manager.RecordLesson(Lesson(
                "Feet versus millimetres",
                "Revit API always uses feet, users think in millimetres.",
                "Units",
                "converting coordinates between Revit and user input"));

            Assert.Equal(KnowledgeStatus.Draft, saved.Entry!.Status);

            string canon = _manager.RenderCanon();

            Assert.Contains("Feet versus millimetres", canon);
        }

        [Fact]
        public void RecordLesson_AcceptsSymptomsAsPlainString()
        {
            const string json = "{\"topic\":\"Unbound curve\",\"content\":\"Check IsBound before reading Curve.\","
                + "\"appliesWhen\":\"reading dimension curves\","
                + "\"symptoms\":\"The input curve is not bound.\","
                + "\"rule\":\"Call MakeBound first.\"}";

            var request = System.Text.Json.JsonSerializer.Deserialize<RecordLessonRequest>(
                json,
                CaseInsensitiveOptions);

            Assert.NotNull(request);
            Assert.Single(request!.Symptoms!);
            Assert.Equal("The input curve is not bound.", request.Symptoms![0]);
            Assert.Single(request.AppliesWhen!);
        }

        [Fact]
        public void Consolidate_DoesNotFlagConflictForGenericScopeTags()
        {
            var a = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Face.MaterialElementId property name",
                Category = "Geometry",
                Content = "Read material via Face.MaterialElementId, not MaterialId.",
                AppliesWhen = new List<string> { "Revit 2025", "Revit API" },
                Symptoms = new List<string> { "CS1061" },
                Rule = "Use Face.MaterialElementId to read face material."
            });
            var b = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "BindingMap shared parameter InternalDefinition",
                Category = "Parameters",
                Content = "Shared parameter keys in BindingMap appear as InternalDefinition in Revit 2025.",
                AppliesWhen = new List<string> { "Revit 2025", "Revit API" },
                Rule = "Inspect SharedParameterElement.GuidValue instead of casting BindingMap key."
            });

            Assert.Equal("created", a.Status);
            Assert.Equal("created", b.Status);

            var plan = _manager.Consolidate(dryRun: false);
            Assert.Equal(0, plan.Conflicted);
            Assert.NotEqual(KnowledgeStatus.Conflicted, _manager.FindById(a.Entry!.Id)!.Status);
            Assert.NotEqual(KnowledgeStatus.Conflicted, _manager.FindById(b.Entry!.Id)!.Status);
        }

        [Fact]
        public void RecordShownAndHelpfulOutcome_TracksRecoveryWithoutFalseFailures()
        {
            var req = Lesson("Bound curve rule", "Call MakeBound before reading Curve.", "Annotations", "reading dimension curves");
            req.Symptoms = new List<string> { "The input curve is not bound." };
            req.Rule = "Call MakeBound before reading Dimension.Curve.";
            string id = _manager.RecordLesson(req).Entry!.Id;

            _manager.RecordShown(new[] { id });
            var afterShown = _manager.FindById(id)!;
            Assert.Equal(1, afterShown.Hits);
            Assert.Equal(0, afterShown.Failures);
            Assert.Equal(0, afterShown.Successes);

            for (int i = 0; i < 3; i++)
            {
                _manager.RecordHelpfulOutcome(new[] { id });
            }

            var plan = _manager.TryAutoMaintainIfDue(force: true);
            Assert.NotNull(plan);
            Assert.Equal(1, plan!.Promoted);
            Assert.Equal(KnowledgeStatus.Canonical, _manager.FindById(id)!.Status);
        }

        [Fact]
        public void TryAutoMaintainIfDue_ThrottlesByIntervalAndRunsWhenDueOrForced()
        {
            var t0 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
            var req = Lesson("Throttle test rule", "Some rule body.", "General", "testing auto maintenance");
            req.Rule = "Always check null before reading Element.Name.";
            string id = _manager.RecordLesson(req).Entry!.Id;

            var first = _manager.TryAutoMaintainIfDue(force: false, now: t0);
            Assert.NotNull(first);

            // Within 24h interval -> skipped (returns null)
            var skipped = _manager.TryAutoMaintainIfDue(force: false, now: t0.AddHours(6));
            Assert.Null(skipped);

            // Forced run succeeds even within interval
            for (int i = 0; i < 3; i++) _manager.RecordHelpfulOutcome(new[] { id });
            var forced = _manager.TryAutoMaintainIfDue(force: true, now: t0.AddHours(6));
            Assert.NotNull(forced);
            Assert.Equal(1, forced!.Promoted);

            // After 24h interval -> runs automatically
            var nextDay = _manager.TryAutoMaintainIfDue(force: false, now: t0.AddHours(31));
            Assert.NotNull(nextDay);
        }
    }

    public class KnowledgeRetrieverTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly AgentKnowledgeManager _manager;

        public KnowledgeRetrieverTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "RevitMcpRetrieverTests_" + Guid.NewGuid().ToString("N"));
            _manager = new AgentKnowledgeManager(_tempDir);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempDir))
            {
                try { Directory.Delete(_tempDir, true); } catch { }
            }
        }

        [Fact]
        public void Build_PrefersLessonWithMatchingSymptom()
        {
            _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Parametric families",
                Category = "Geometry",
                Content = "Load families before placing instances.",
                AppliesWhen = new List<string> { "placing family instances" }
            });
            _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Unbound curve in dimensions",
                Category = "Annotations",
                Content = "Dimension.Curve throws when the underlying line is unbounded.",
                Symptoms = new List<string> { "ArgumentException: The input curve is not bound." },
                Rule = "Check curve.IsBound before reading Dimension.Curve."
            });

            var injection = new KnowledgeRetriever(_manager).Build(
                "dimension structural columns in plan",
                "ArgumentException: The input curve is not bound.");

            Assert.NotEmpty(injection.Envelope.Lessons);
            Assert.Equal("Unbound curve in dimensions", injection.Envelope.Lessons[0].Topic);
            Assert.Contains(injection.InjectedIds, id => id == injection.Envelope.Lessons[0].Id);
        }

        [Fact]
        public void Build_ReportsKnowledgeGapForUnknownError()
        {
            var injection = new KnowledgeRetriever(_manager).Build(
                "dimension walls",
                "NullReferenceException: Object reference not set to an instance of an object.");

            Assert.True(injection.Envelope.KnowledgeGap);
            Assert.NotNull(injection.Envelope.GapTemplate);
            Assert.Equal("NullReferenceException", injection.Envelope.GapTemplate!.ExceptionType);
        }

        [Fact]
        public void Build_HidesConflictedEntries()
        {
            var first = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Offsets in mm",
                Category = "Annotations",
                Content = "Offsets in dimension placement are measured in sheet millimetres, not model units.",
                Symptoms = new List<string> { "dimension offset text looks wrong on sheet" },
                AppliesWhen = new List<string> { "placing dimension offsets" },
                Rule = "Multiply offset by view scale."
            });
            Assert.Equal("created", first.Status);

            var second = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Offsets in millimetres",
                Category = "Annotations",
                Content = "Offsets in dimension placement are measured in sheet millimetres, not model units.",
                Symptoms = new List<string> { "dimension offset text looks wrong on sheet" },
                AppliesWhen = new List<string> { "placing dimension offsets" },
                Rule = "Offsets must be divided by the view scale.",
                DistinctReason = "This claims the opposite of the existing entry on purpose."
            });

            Assert.Equal("conflict", second.Status);
            Assert.Equal(KnowledgeStatus.Conflicted, _manager.FindById(first.Entry!.Id)!.Status);

            var injection = new KnowledgeRetriever(_manager).Build("placing dimension offsets");
            Assert.Empty(injection.Envelope.Lessons);
            Assert.Contains(first.Entry!.Id, injection.Envelope.Conflicts!);
            Assert.False(string.IsNullOrWhiteSpace(injection.Envelope.MaintenanceHint));
        }

        [Fact]
        public void Build_RespectsVersionFilter()
        {
            _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Revit 2027 rebar API",
                Category = "Structural",
                Content = "RebarHookOrientation was removed in 2027.",
                AppliesWhen = new List<string> { "creating rebar hooks" },
                RevitVersions = new List<string> { "2027" }
            });

            var for2022 = new KnowledgeRetriever(_manager).Build("creating rebar hooks", null, null, "2022");
            var for2027 = new KnowledgeRetriever(_manager).Build("creating rebar hooks", null, null, "2027");

            Assert.Empty(for2022.Envelope.Lessons);
            Assert.Single(for2027.Envelope.Lessons);
        }

        [Fact]
        public void Build_InjectsCanonEvenWhenNoLessonMatches()
        {
            _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Feet versus millimetres",
                Category = "Units",
                Content = "Revit API always uses feet, users think in millimetres.",
                AppliesWhen = new List<string> { "converting coordinates between Revit and user input" }
            });

            var injection = new KnowledgeRetriever(_manager).Build(
                "var length = 5000.0; // unrelated task without any overlap");

            Assert.True(injection.Envelope.Canon.Count > 0);
            Assert.True(injection.Envelope.InjectedChars > 0);
            Assert.False(injection.Envelope.KnowledgeGap);
        }
    }
}
