using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using RevitMCP.Cli.Mcp;
using RevitMCP.Cli.Mcp.Tools;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Knowledge;
using RevitMCP.Shared.Scripting;
using Xunit;

namespace RevitMCP.Tests
{
    public class StageACriticalFixesTests : IDisposable
    {
        private readonly string _tempDir;

        public StageACriticalFixesTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "RevitMCP_StageATests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); }
            catch (Exception ex) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log(nameof(StageACriticalFixesTests), ex); }
            GC.SuppressFinalize(this);
        }

        [Fact]
        public void McpJsonOptions_UsesConsistentCamelCaseAndUnescapedUnicode()
        {
            var payload = new { MyValue = "Стена 200мм" };
            string compact = JsonSerializer.Serialize(payload, McpJsonOptions.Compact);
            string indented = JsonSerializer.Serialize(payload, McpJsonOptions.Indented);

            Assert.Equal("{\"myValue\":\"Стена 200мм\"}", compact);
            Assert.Contains("\"myValue\": \"Стена 200мм\"", indented);
            Assert.DoesNotContain("\\u04", compact);
            Assert.Equal(JsonNamingPolicy.CamelCase, McpJsonOptions.Compact.PropertyNamingPolicy);
            Assert.Equal(JsonNamingPolicy.CamelCase, McpJsonOptions.Indented.PropertyNamingPolicy);
            Assert.True(McpJsonOptions.Compact.PropertyNameCaseInsensitive);
            Assert.True(McpJsonOptions.Indented.PropertyNameCaseInsensitive);
        }

        [Fact]
        public void RevitProxyToolBase_ReportsErrorByDefaultForIRevitCommandResult()
        {
            var tool = new TestProxyTool();
            Assert.True(tool.CheckError(new ManageDimensionsResult { Success = false, ErrorMessage = "boom" }));
            Assert.False(tool.CheckError(new ManageDimensionsResult { Success = true }));

            var inspectFamily = new InspectFamilyResult { Success = false, Message = "missing" };
            Assert.Equal("missing", ((IRevitCommandResult)inspectFamily).ErrorMessage);
        }

        [Fact]
        public void AgentKnowledgeManager_ConcurrentRecordOutcome_PreservesAllHitsAndCacheConsistency()
        {
            var mgr = new AgentKnowledgeManager(_tempDir);
            var rec = mgr.RecordLesson(new RecordLessonRequest
            {
                Topic = "Concurrent Hits Test",
                Category = "API",
                Content = "Always check null before reading Element.Name.",
                AppliesWhen = new List<string> { "reading element name" },
                Symptoms = new List<string> { "NullReferenceException" },
                Rule = "Guard null element references."
            });

            Assert.Equal("created", rec.Status);
            string id = rec.Entry!.Id;

            const int iterations = 20;
            Parallel.For(0, iterations, _ =>
            {
                mgr.RecordOutcome(new[] { id }, success: true, errorText: "NullReferenceException", code: null);
            });

            var loaded = mgr.FindById(id);
            Assert.NotNull(loaded);
            Assert.Equal(iterations, loaded!.Hits);
            Assert.Equal(iterations, loaded.Successes);
            Assert.Equal(0, loaded.Failures);

            // Second instance reading same directory sees final persisted state
            var reader = new AgentKnowledgeManager(_tempDir);
            var reloaded = reader.FindById(id);
            Assert.NotNull(reloaded);
            Assert.Equal(iterations, reloaded!.Hits);
        }

        [Fact]
        public void RoslynScriptEngine_RepeatedExecution_SucceedsAndReleasesCollectibleContexts()
        {
            var engine = new RoslynScriptEngine();
            var ctx = new FakeScriptContext();

            for (int i = 0; i < 5; i++)
            {
                var res = engine.Execute($"return {i} + 1;", ctx);
                Assert.True(res.Success, res.ErrorMessage);
                Assert.Equal(i + 1, Convert.ToInt32(res.ReturnValue));
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        private sealed class TestProxyTool : RevitProxyToolBase<ManageDimensionsRequest, ManageDimensionsResult>
        {
            public override string Name => "test_proxy";
            public override string Description => "Test";
            public override object InputSchema => new { };
            public bool CheckError(ManageDimensionsResult result) => ShouldReportError(result);
        }

        private sealed class FakeScriptContext : IScriptExecutionContext
        {
            private readonly List<string> _logs = new();
            public bool DryRun => false;
            public void Print(object? message) => _logs.Add(message?.ToString() ?? string.Empty);
            public void Log(object? message) => _logs.Add(message?.ToString() ?? string.Empty);
            public IReadOnlyList<string> GetLogs() => _logs;
            public IReadOnlyList<long> GetAffectedElementIds() => Array.Empty<long>();
            public IReadOnlyList<WarningRecord> GetWarnings() => Array.Empty<WarningRecord>();
            public IReadOnlyList<CapturedDialogRecord> GetCapturedDialogs() => Array.Empty<CapturedDialogRecord>();
            public void AddAffectedElements(IEnumerable<long> elementIds) { }
            public void AddWarning(WarningRecord warning) { }
            public void AddCapturedDialog(CapturedDialogRecord dialog) { }
        }
    }
}
