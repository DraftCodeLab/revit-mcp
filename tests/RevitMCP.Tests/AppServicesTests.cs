using System.Collections.Generic;
using RevitMCP.App.Services;
using RevitMCP.Shared.Activity;
using Xunit;

namespace RevitMCP.Tests
{
    public class AppServicesTests
    {
        [Fact]
        public void NaturalStringComparer_OrdersNumericSuffixesNaturally()
        {
            var list = new List<string> { "Model_10", "Model_2", "Model_1", "model_3" };
            list.Sort(NaturalStringComparer.Instance);
            Assert.Equal(new[] { "Model_1", "Model_2", "model_3", "Model_10" }, list);
        }

        [Fact]
        public void ActivityFeedController_ResolveProjectKey_PrefersDocKeyOverTitle()
        {
            Assert.Equal("abc-123", ActivityFeedController.ResolveProjectKey(" abc-123 ", "Project A"));
            Assert.Equal("title:Project A", ActivityFeedController.ResolveProjectKey(null, " Project A "));
            Assert.Null(ActivityFeedController.ResolveProjectKey(" ", ""));
        }

        [Fact]
        public void ActivityFeedController_EventMatchesProject_ChecksAffectedDocuments()
        {
            var ev = new ActivityEvent
            {
                DocumentKey = "primary",
                AffectedDocuments = new List<ActivityDocumentRef>
                {
                    new() { DocumentKey = "doc-a", DocumentTitle = "A.rvt" },
                    new() { DocumentKey = "doc-b", DocumentTitle = "B.rvt" }
                }
            };

            Assert.True(ActivityFeedController.EventMatchesProject(ev, "doc-b"));
            Assert.False(ActivityFeedController.EventMatchesProject(ev, "doc-c"));
        }

        [Fact]
        public void ActivityFeedController_MatchesStatusFilter_FiltersRunningAndErrors()
        {
            var running = new ActivityEvent { Status = "Running" };
            var error = new ActivityEvent { Status = "Error" };
            var done = new ActivityEvent { Status = "Success" };

            Assert.True(ActivityFeedController.MatchesStatusFilter(running, "running"));
            Assert.False(ActivityFeedController.MatchesStatusFilter(done, "running"));
            Assert.True(ActivityFeedController.MatchesStatusFilter(error, "errors"));
            Assert.False(ActivityFeedController.MatchesStatusFilter(running, "errors"));
            Assert.True(ActivityFeedController.MatchesStatusFilter(done, "all"));
        }

        [Fact]
        public void ChangelogService_ParseWhatsNewMarkdown_ExtractsVersionsAndCleansBullets()
        {
            string md = "## [4.0.3] - 2026-12-28\n- **Added** `export_model` tool\n- Fixed bug\n\n## [4.0.2] - 2026-12-20\n- Stage 3\n";
            var entries = ChangelogService.ParseWhatsNewMarkdown(md);

            Assert.Equal(2, entries.Count);
            Assert.Equal("4.0.3", entries[0].Version);
            Assert.Equal("2026-12-28", entries[0].Date);
            Assert.Contains("• Added export_model tool", entries[0].Notes);
            Assert.Equal("4.0.2", entries[1].Version);
        }

        [Fact]
        public void AppPreferencesService_GetLegacyTempCacheDirectories_IncludesDefaultDirs()
        {
            string[] dirs = AppPreferencesService.GetLegacyTempCacheDirectories();
            Assert.NotEmpty(dirs);
            Assert.Contains(dirs, d => d.EndsWith("db-dumps", System.StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void SessionMonitorService_GracePeriodTriggersOnlyAfterContinuousIdle()
        {
            var svc = new SessionMonitorService(System.TimeSpan.FromSeconds(10));
            var t0 = new System.DateTime(2026, 12, 28, 12, 0, 0, System.DateTimeKind.Utc);

            Assert.False(svc.UpdateRevitIdleState(1, t0));
            Assert.Null(svc.NoRevitSinceUtc);

            Assert.False(svc.UpdateRevitIdleState(0, t0));
            Assert.Equal(t0, svc.NoRevitSinceUtc);

            Assert.False(svc.UpdateRevitIdleState(0, t0.AddSeconds(9)));
            Assert.True(svc.UpdateRevitIdleState(0, t0.AddSeconds(10)));

            // Restarting Revit resets the grace period
            Assert.False(svc.UpdateRevitIdleState(1, t0.AddSeconds(12)));
            Assert.Null(svc.NoRevitSinceUtc);
        }

        [Fact]
        public void SessionMonitorService_FormatsStatusAndBuildsDeterministicSignature()
        {
            var sessions = new List<RevitMCP.Shared.Session.RevitSessionInfo>
            {
                new() { ProcessId = 200, RevitVersion = "2025", ActiveDocumentTitle = "B.rvt" },
                new() { ProcessId = 100, RevitVersion = "2024", ActiveDocumentKey = "key-a" }
            };

            string sig = RevitMCP.App.ViewModels.ActivityTabViewModel.BuildActiveProjectsSignature(sessions);
            Assert.Equal("100:key-a|200:title:B.rvt", sig);
            Assert.Equal("No Revit running", SessionMonitorService.FormatSessionStatusText(0, "en"));
            Assert.Equal("1 Revit активен", SessionMonitorService.FormatSessionStatusText(1, "ru"));
            Assert.Equal("2 Revit active", SessionMonitorService.FormatSessionStatusText(2, "en"));
        }
    }
}
