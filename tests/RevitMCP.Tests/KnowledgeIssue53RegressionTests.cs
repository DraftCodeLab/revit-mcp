using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using RevitMCP.Cli.Mcp;
using RevitMCP.Shared.Knowledge;
using Xunit;

namespace RevitMCP.Tests
{
    /// <summary>
    /// Regression and diagnostic tests for Issue #53 (exponential backslash growth in knowledge .md files,
    /// trivial symptom matching, unbounded Symptoms injection) and additional edge-case bugs discovered
    /// during the deep audit of the Knowledge subsystem.
    /// </summary>
    public class KnowledgeIssue53RegressionTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly AgentKnowledgeManager _manager;

        public KnowledgeIssue53RegressionTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "RevitMcpIssue53Tests_" + Guid.NewGuid().ToString("N"));
            _manager = new AgentKnowledgeManager(_tempDir);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempDir))
            {
                try { Directory.Delete(_tempDir, true); } catch { }
            }
        }

        // =========================================================================
        // 1. Issue #53: YAML frontmatter serialization / deserialization corruption
        // =========================================================================

        [Fact]
        public void Issue53_SymptomsWithQuotes_RoundTripLosslessly_NoExponentialBackslashGrowth()
        {
            const string symptom = "CS0117: \"BuiltInCategory\" does not contain a definition for \"OST_InternalOrigin\".";
            var created = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Verify BuiltInCategory member for internal origin",
                Category = "API",
                Content = "Check BuiltInCategory enum values before using OST_InternalOrigin.",
                Symptoms = new List<string> { symptom },
                Rule = "Use BuiltInCategory.OST_IOS_GeoSite or verify enum member existence."
            });

            Assert.Equal("created", created.Status);
            string id = created.Entry!.Id;
            string filePath = created.Entry!.FilePath!;
            long initialSize = new FileInfo(filePath).Length;

            // Simulate 14 repeated hits/outcomes (on buggy code: 2^14 = 16K+ backslashes per quote)
            for (int i = 0; i < 14; i++)
            {
                _manager.RecordOutcome(new[] { id }, false, symptom, null);
            }

            var reloaded = new AgentKnowledgeManager(_tempDir).FindById(id);
            Assert.NotNull(reloaded);
            Assert.Single(reloaded!.Symptoms);
            Assert.Equal(symptom, reloaded.Symptoms[0]);

            long finalSize = new FileInfo(filePath).Length;
            Assert.True(finalSize < initialSize + 512,
                $"Knowledge file grew unexpectedly from {initialSize} B to {finalSize} B after 14 saves.");
        }

        [Fact]
        public void ArrayFields_WithSingleQuotesOrApostrophes_RoundTripLosslessly()
        {
            const string applies = "Don't call TaskDialog.Show in 'headless' mode";
            const string symptom = "Can't modify element 'Wall' outside transaction";

            var created = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Apostrophes in array fields",
                Category = "Transactions",
                Content = "Wrap modifications in a Transaction.",
                AppliesWhen = new List<string> { applies },
                Symptoms = new List<string> { symptom }
            });

            var reloaded = new AgentKnowledgeManager(_tempDir).FindById(created.Entry!.Id);
            Assert.NotNull(reloaded);
            Assert.Equal(new[] { applies }, reloaded!.AppliesWhen);
            Assert.Equal(new[] { symptom }, reloaded.Symptoms);
        }

        [Fact]
        public void ScalarFields_WithBackslashesAndQuotes_RoundTripLosslessly_NoExponentialGrowth()
        {
            const string codeRef = @"src\RevitMCP.Plugin\Commands\WallHelper.cs:120";
            const string rule = "Never pass \"null\" to 'GetElement'; write output to C:\\Temp\\out.json";
            const string cause = "Quoted \"value\" ending with 'single'";
            const string distinctReason = "Differs from \"legacy\" rule under C:\\Revit\\2025";

            var created = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Windows path in CodeRef and quotes in scalars",
                Category = "General",
                Content = "Scalar frontmatter fields must survive repeated saves intact.",
                AppliesWhen = new List<string> { "working with Windows file paths" },
                CodeRef = codeRef,
                Rule = rule,
                Cause = cause,
                DistinctReason = distinctReason
            });

            string id = created.Entry!.Id;
            string filePath = created.Entry!.FilePath!;
            long initialSize = new FileInfo(filePath).Length;

            for (int i = 0; i < 10; i++)
            {
                _manager.RecordShown(new[] { id });
            }

            var reloaded = new AgentKnowledgeManager(_tempDir).FindById(id);
            Assert.NotNull(reloaded);
            Assert.Equal(codeRef, reloaded!.CodeRef);
            Assert.Equal(rule, reloaded.Rule);
            Assert.Equal(cause, reloaded.Cause);
            Assert.Equal(distinctReason, reloaded.DistinctReason);

            long finalSize = new FileInfo(filePath).Length;
            Assert.True(finalSize < initialSize + 512,
                $"File grew from {initialSize} B to {finalSize} B due to scalar backslash doubling.");
        }

        [Fact]
        public void FrontmatterFields_WithNewlinesAndYamlDelimiter_DoNotCorruptFrontmatter()
        {
            const string multilineSymptom = "System.InvalidOperationException: Bad state\n   at Foo.Bar() in C:\\src\\Foo.cs:line 42";
            const string adversarialRule = "Line 1\nstatus: Archived\n---\nLine 2";
            const string body = "Original body content.";

            var created = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Multiline frontmatter safety",
                Category = "General",
                Content = body,
                Symptoms = new List<string> { multilineSymptom },
                Rule = adversarialRule
            });

            var reloaded = new AgentKnowledgeManager(_tempDir).FindById(created.Entry!.Id);
            Assert.NotNull(reloaded);
            Assert.Equal(KnowledgeStatus.Draft, reloaded!.Status);
            Assert.Single(reloaded.Symptoms);
            Assert.Equal(multilineSymptom, reloaded.Symptoms[0]);
            Assert.Equal(adversarialRule, reloaded.Rule);
            Assert.Equal(body, reloaded.Content);
        }

        // =========================================================================
        // 2. Issue #53: SymptomMatches trivial/punctuation matching & false triggers
        // =========================================================================

        [Theory]
        [InlineData(".")]
        [InlineData("...")]
        [InlineData(":")]
        [InlineData("::")]
        [InlineData("a")]
        [InlineData("at")]
        [InlineData("in")]
        [InlineData("()")]
        public void Issue53_SymptomMatches_RejectsTrivialOrPunctuationOnlySymptoms(string trivialSymptom)
        {
            const string errorText = "System::NullReferenceException: Object reference not set... \n   at UserScript.Run()";

            Assert.False(KnowledgeText.SymptomMatches(trivialSymptom, errorText),
                $"Trivial symptom '{trivialSymptom}' must not match arbitrary exceptions.");
        }

        [Theory]
        [InlineData("CS0117", "error CS0117: 'BuiltInCategory' does not contain a definition for 'OST_Foo'")]
        [InlineData("The input curve is not bound.", "Autodesk.Revit.Exceptions.ArgumentException: The input curve is not bound.")]
        public void SymptomMatches_StillMatchesRealErrorCodesAndMessages(string validSymptom, string errorText)
        {
            Assert.True(KnowledgeText.SymptomMatches(validSymptom, errorText));
        }

        [Fact]
        public void Issue53_EndToEnd_QuotedSymptomDoesNotMatchUnrelatedNullReferenceException()
        {
            const string quotedSymptom = "CS0117: \"BuiltInCategory\" does not contain a definition for \"OST_InternalOrigin\".";
            const string unrelatedError = "NullReferenceException: Object reference not set to an instance of an object.";

            var created = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "BuiltInCategory internal origin",
                Category = "API",
                Content = "Check BuiltInCategory values.",
                Symptoms = new List<string> { quotedSymptom },
                Rule = "Verify BuiltInCategory member before compiling."
            });

            string id = created.Entry!.Id;
            string filePath = created.Entry!.FilePath!;
            long initialSize = new FileInfo(filePath).Length;

            var retriever = new KnowledgeRetriever(_manager);
            for (int i = 0; i < 12; i++)
            {
                var injection = retriever.Build("var x = 1;", unrelatedError);
                Assert.Empty(injection.Envelope.Lessons);
                Assert.True(injection.Envelope.KnowledgeGap);

                if (injection.InjectedIds.Count > 0)
                {
                    _manager.RecordOutcome(injection.InjectedIds, false, unrelatedError, "var x = 1;");
                }
            }

            long finalSize = new FileInfo(filePath).Length;
            Assert.True(finalSize <= initialSize + 256,
                $"Unrelated failures caused file growth from {initialSize} B to {finalSize} B.");
        }

        // =========================================================================
        // 3. Issue #53 & Related: KnowledgeRetriever character budget enforcement
        // =========================================================================

        [Fact]
        public void Issue53_Retriever_CapsSymptomsAndEnforcesTotalCharBudget()
        {
            string hugeSymptom = "ArgumentException: " + new string('X', 20_000);
            _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Huge symptom budget test",
                Category = "API",
                Content = "Short body.",
                Symptoms = new List<string> { hugeSymptom },
                Rule = "Short rule."
            });

            var injection = new KnowledgeRetriever(_manager).Build(
                "run script",
                hugeSymptom,
                maxChars: KnowledgeRetriever.TotalCharBudget);

            string json = JsonSerializer.Serialize(injection.Envelope);
            Assert.True(json.Length <= KnowledgeRetriever.TotalCharBudget + 1500,
                $"Serialized KnowledgeEnvelope ({json.Length} chars) vastly exceeded TotalCharBudget ({KnowledgeRetriever.TotalCharBudget}). InjectedChars reported {injection.Envelope.InjectedChars}.");

            if (injection.Envelope.Lessons.Count > 0 && injection.Envelope.Lessons[0].Symptoms != null)
            {
                Assert.All(injection.Envelope.Lessons[0].Symptoms!, s =>
                    Assert.True(s.Length <= 500, $"Injected symptom length ({s.Length}) should be capped."));
            }
        }

        [Fact]
        public void Retriever_IncludeBodyTrue_EnforcesBudgetOnLargeBody()
        {
            string hugeBody = "Detailed explanation: " + new string('B', 25_000);
            _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Large body budget test",
                Category = "Geometry",
                Content = hugeBody,
                AppliesWhen = new List<string> { "creating structural walls" },
                Rule = "Use Wall.Create with valid level."
            });

            var injection = new KnowledgeRetriever(_manager).Build(
                "creating structural walls",
                includeBody: true,
                maxChars: KnowledgeRetriever.TotalCharBudget);

            string json = JsonSerializer.Serialize(injection.Envelope);
            Assert.True(json.Length <= KnowledgeRetriever.TotalCharBudget + 1500,
                $"Serialized KnowledgeEnvelope with includeBody=true ({json.Length} chars) exceeded TotalCharBudget ({KnowledgeRetriever.TotalCharBudget}). InjectedChars reported {injection.Envelope.InjectedChars}.");
        }

        // =========================================================================
        // 4. Additional bugs discovered in Knowledge subsystem
        // =========================================================================

        [Fact]
        public void LastUsedAt_PersistsAcrossReload_AndPreventsFalseStaleArchival()
        {
            var created = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Actively used draft lesson",
                Category = "General",
                Content = "Used frequently via RecordShown.",
                AppliesWhen = new List<string> { "inspecting views" }
            });
            string id = created.Entry!.Id;

            _manager.RecordShown(new[] { id });

            var reloaded = new AgentKnowledgeManager(_tempDir).FindById(id);
            Assert.NotNull(reloaded);
            Assert.NotNull(reloaded!.LastUsedAt);
        }

        [Fact]
        public void RecordLesson_SameTopicWithDistinctReasonAndDifferentRule_DoesNotSelfConflict()
        {
            var first = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Dimension curve handling",
                Category = "Annotations",
                Content = "Check IsBound before accessing Dimension.Curve.",
                AppliesWhen = new List<string> { "reading dimension curves" },
                Symptoms = new List<string> { "The input curve is not bound." },
                Rule = "Always call IsBound before reading Dimension.Curve."
            });
            Assert.Equal("created", first.Status);

            var second = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Dimension curve handling",
                Category = "Annotations",
                Content = "Check IsBound before accessing Dimension.Curve in detail views.",
                AppliesWhen = new List<string> { "reading dimension curves" },
                Symptoms = new List<string> { "The input curve is not bound." },
                Rule = "Use Segment.Origin instead of Dimension.Curve for multi-segment dimensions.",
                DistinctReason = "Applies specifically to multi-segment dimensions where Curve is unbound."
            });

            Assert.NotNull(second.Entry);
            if (second.Entry!.ConflictsWith != null)
            {
                Assert.DoesNotContain(second.Entry.Id, second.Entry.ConflictsWith, StringComparer.OrdinalIgnoreCase);
            }
        }

        [Fact]
        public void RecordLesson_MergeInto_UpdatesRuleAndClearsConflict()
        {
            var first = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Offsets in mm",
                Category = "Annotations",
                Content = "Offsets in dimension placement are measured in sheet millimetres, not model units.",
                AppliesWhen = new List<string> { "placing dimension offsets" },
                Symptoms = new List<string> { "dimension offset text looks wrong on sheet" },
                Rule = "Multiply offset by view scale."
            });
            var second = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Offsets in millimetres",
                Category = "Annotations",
                Content = "Offsets in dimension placement are measured in sheet millimetres, not model units.",
                AppliesWhen = new List<string> { "placing dimension offsets" },
                Symptoms = new List<string> { "dimension offset text looks wrong on sheet" },
                Rule = "Offsets must be divided by the view scale.",
                DistinctReason = "Contradictory observation from a different project template."
            });
            Assert.Equal("conflict", second.Status);
            Assert.Equal(KnowledgeStatus.Conflicted, _manager.FindById(first.Entry!.Id)!.Status);

            // Follow MaintenanceHint: resolve via record_lesson(mergeInto: ...)
            const string unifiedRule = "Use sheet mm multiplied by view scale for model-space offsets.";
            var merged = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Offsets in mm",
                Category = "Annotations",
                Content = "Verified unified formula across templates.",
                AppliesWhen = new List<string> { "placing dimension offsets" },
                Rule = unifiedRule,
                MergeInto = first.Entry!.Id
            });

            Assert.Equal("merged", merged.Status);
            var reloaded = new AgentKnowledgeManager(_tempDir).FindById(first.Entry!.Id)!;
            Assert.Equal(unifiedRule, reloaded.Rule);
            Assert.NotEqual(KnowledgeStatus.Conflicted, reloaded.Status);
        }

        [Fact]
        public void Consolidate_RepeatedRunsOnFailingDraft_IsIdempotent()
        {
            var created = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Failing draft rule",
                Category = "General",
                Content = "Rule that keeps failing.",
                Symptoms = new List<string> { "SpecificErrorCode_9911" },
                Rule = "Try X."
            });
            string id = created.Entry!.Id;

            for (int i = 0; i < 3; i++)
            {
                _manager.RecordOutcome(new[] { id }, false, "SpecificErrorCode_9911", null);
            }

            var firstPlan = _manager.Consolidate(dryRun: false);
            var secondPlan = _manager.Consolidate(dryRun: false);

            Assert.Equal(0, secondPlan.Demoted);
        }

        [Fact]
        public void RenderCanon_And_Retriever_PreserveTopicContainingMarkdownBoldColon()
        {
            const string topic = "Avoid **raw**: ElementId casts";
            const string rule = "Use ElementId.Value on Revit 2024+.";

            _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = topic,
                Category = "API",
                Content = rule,
                AppliesWhen = new List<string> { "converting ElementId to integer" },
                Rule = rule
            });

            var injection = new KnowledgeRetriever(_manager).Build("unrelated task");
            Assert.Single(injection.Envelope.Canon);
            Assert.Equal(topic, injection.Envelope.Canon[0].Topic);
            Assert.Equal(rule, injection.Envelope.Canon[0].Rule);
        }

        [Fact]
        public void RecordLesson_VeryLongTopic_DoesNotThrowPathTooLong()
        {
            string longTopic = new string('A', 260);
            var result = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = longTopic,
                Category = "General",
                Content = "Long topic test.",
                AppliesWhen = new List<string> { "testing long filenames" }
            });

            Assert.Equal("created", result.Status);
            Assert.True(File.Exists(result.Entry!.FilePath));
        }

        [Fact]
        public void RecordLesson_WindowsReservedTopicName_SavesSafely()
        {
            var result = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "CON",
                Category = "General",
                Content = "Reserved device name on Windows must not fail.",
                AppliesWhen = new List<string> { "testing reserved names" }
            });

            Assert.Equal("created", result.Status);
            Assert.True(File.Exists(result.Entry!.FilePath));
            Assert.NotEqual("CON", Path.GetFileNameWithoutExtension(result.Entry!.FilePath), StringComparer.OrdinalIgnoreCase);
        }

        [Fact]
        public void RecordLesson_OnlyTrivialSymptom_IsRejectedAsMissingScope()
        {
            var result = _manager.RecordLesson(new RecordLessonRequest
            {
                Topic = "Dot symptom only",
                Category = "General",
                Content = "Should not accept punctuation-only scope.",
                Symptoms = new List<string> { ".", "::", "a" }
            });

            Assert.Equal("rejected", result.Status);
            Assert.Contains("missing_scope", result.Reasons);
        }

        // =========================================================================
        // 5. Self-healing recovery for already-corrupted legacy user files
        // =========================================================================

        [Fact]
        public void LegacyCorruptedFile_OverSizeLimit_StreamingRepairsInPlaceAndPreservesLesson()
        {
            // Simulate a multi-megabyte corrupted .md file produced by v4.0.3 / v5.0.0 (Issue #53: 512MB+)
            string filePath = Path.Combine(_tempDir, "Verify_BuiltInCategory_legacy.md");
            string millionSlashes = new string('\\', 1_000_000);
            var sb = new StringBuilder(2_050_000);
            sb.AppendLine("---");
            sb.AppendLine("id: \"Verify_BuiltInCategory_legacy\"");
            sb.AppendLine("topic: \"Verify BuiltInCategory member for internal origin\"");
            sb.AppendLine("category: \"API\"");
            sb.AppendLine("created: \"2026-12-27\"");
            sb.AppendLine("updated: \"2026-12-27T08:31:05Z\"");
            sb.AppendLine("status: \"Draft\"");
            sb.AppendLine("symptoms: [\"CS0117: " + millionSlashes + "\", \" does not contain a definition for " + millionSlashes + "\", \".\"]");
            sb.AppendLine("cause: \"OST_InternalOrigin does not exist in older Revit API versions.\"");
            sb.AppendLine("rule: \"Use BuiltInCategory.OST_IOS_GeoSite or verify enum member.\"");
            sb.AppendLine("hits: 28");
            sb.AppendLine("successes: 0");
            sb.AppendLine("failures: 28");
            sb.AppendLine("---");
            sb.AppendLine();
            sb.AppendLine("### Details");
            sb.AppendLine("Important human-written explanation that must survive recovery.");

            File.WriteAllText(filePath, sb.ToString(), new UTF8Encoding(false));
            long corruptedSize = new FileInfo(filePath).Length;
            Assert.True(corruptedSize > 2_000_000);

            var freshManager = new AgentKnowledgeManager(_tempDir);
            var recovered = freshManager.FindById("Verify_BuiltInCategory_legacy");

            Assert.NotNull(recovered);
            Assert.Equal("Verify BuiltInCategory member for internal origin", recovered!.Topic);
            Assert.Equal("Use BuiltInCategory.OST_IOS_GeoSite or verify enum member.", recovered.Rule);
            Assert.Equal("OST_InternalOrigin does not exist in older Revit API versions.", recovered.Cause);
            Assert.Equal(28, recovered.Hits);
            Assert.Contains("Important human-written explanation", recovered.Content);
            Assert.DoesNotContain(".", recovered.Symptoms);
            Assert.All(recovered.Symptoms, s => Assert.DoesNotContain("\\\\", s));

            // File on disk must have been automatically compacted in place
            long healedSize = new FileInfo(filePath).Length;
            Assert.True(healedSize < 2048, $"Expected auto-healed file < 2 KB, got {healedSize} B.");

            // Must no longer falsely trigger on unrelated exceptions
            var injection = new KnowledgeRetriever(freshManager).Build(
                "var x = 1;",
                "NullReferenceException: Object reference not set to an instance of an object.");
            Assert.Empty(injection.Envelope.Lessons);
        }

        [Fact]
        public void LegacyModeratelyCorruptedFile_UnderSizeLimit_AutoRepairsScalarsSymptomsAndSelfConflict()
        {
            string filePath = Path.Combine(_tempDir, "Legacy_Moderate_Bug.md");
            string slashes64 = new string('\\', 64);
            string rawLegacy =
                "---\n" +
                "id: \"Legacy_Moderate_Bug\"\n" +
                "topic: \"Legacy Moderate Bug\"\n" +
                "category: \"API\"\n" +
                "created: \"2026-12-27\"\n" +
                "updated: \"2026-12-27T08:00:00Z\"\n" +
                "status: \"Draft\"\n" +
                $"symptoms: [\"CS0117: {slashes64}\", \".\"]\n" +
                $"codeRef: \"src{slashes64}Plugin{slashes64}Helper.cs:42\"\n" +
                "conflictsWith: [\"Legacy_Moderate_Bug\"]\n" +
                "rule: \"Always verify API member.\"\n" +
                "---\n\nBody text.\n";

            File.WriteAllText(filePath, rawLegacy, new UTF8Encoding(false));

            var freshManager = new AgentKnowledgeManager(_tempDir);
            var healed = freshManager.FindById("Legacy_Moderate_Bug");

            Assert.NotNull(healed);
            Assert.Equal(@"src\Plugin\Helper.cs:42", healed!.CodeRef);
            Assert.DoesNotContain(".", healed.Symptoms);
            Assert.Null(healed.ConflictsWith);

            string rewrittenDiskText = File.ReadAllText(filePath, Encoding.UTF8);
            Assert.DoesNotContain(new string('\\', 8), rewrittenDiskText);
        }

        [Fact]
        public void McpOutputGuard_Cleanup_EvictsOversizedSpillFilesOverByteQuota()
        {
            string outDir = Path.Combine(_tempDir, "outputs");
            Directory.CreateDirectory(outDir);
            string hugeSpill = Path.Combine(outDir, "20261227-083105_execute-csharp_a30dd1.json");
            File.WriteAllText(hugeSpill, new string('X', 600_000), new UTF8Encoding(false));

            var guard = new McpOutputGuard(
                rootDirectory: outDir,
                maxAge: TimeSpan.FromDays(3),
                maxFiles: 50,
                maxTotalBytes: 256 * 1024);

            int deleted = guard.Cleanup();

            Assert.Equal(1, deleted);
            Assert.False(File.Exists(hugeSpill));
        }
    }
}
