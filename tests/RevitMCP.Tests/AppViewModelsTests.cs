using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using RevitMCP.App.Services;
using RevitMCP.App.ViewModels;
using RevitMCP.Shared.Activity;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.Session;
using RevitMCP.Shared.Setup;
using RevitMCP.Shared.Updates;
using Xunit;

namespace RevitMCP.Tests
{
    public class AppViewModelsTests
    {
        private sealed class FakeAppHost : IAppHost
        {
            public bool IsExplicitExit { get; set; }
            public string? LastTrayLang { get; private set; }
            public string? LastAvailableVersion { get; private set; }
            public string? LastAvailableLang { get; private set; }
            public string? LastTooltip { get; private set; }
            public string? LastTheme { get; private set; }
            public int ExitCalls { get; private set; }

            public void UpdateTrayLocalization(string lang) => LastTrayLang = lang;

            public void UpdateTrayAvailableVersion(string? version, string lang)
            {
                LastAvailableVersion = version;
                LastAvailableLang = lang;
            }

            public void UpdateTrayTooltip(string tooltip) => LastTooltip = tooltip;

            public void ApplyTheme(string themeMode) => LastTheme = themeMode;

            public void ExitApplication() => ExitCalls++;
        }

        private sealed class FakeAutostartService : IAutostartService
        {
            public bool Enabled { get; private set; }
            public int SetCalls { get; private set; }

            public bool IsEnabled() => Enabled;

            public void SetEnabled(bool enabled)
            {
                Enabled = enabled;
                SetCalls++;
            }
        }

        private sealed class FakeSessionMonitorService : ISessionMonitorService
        {
            public DateTime? NoRevitSinceUtc { get; set; }
            public int ResetCalls { get; private set; }
            public int LastRunningCount { get; private set; }
            public bool NextDecision { get; set; }

            public void ResetIdleTimer()
            {
                ResetCalls++;
                NoRevitSinceUtc = null;
            }

            public bool UpdateRevitIdleState(int runningRevitCount, DateTime utcNow)
            {
                LastRunningCount = runningRevitCount;
                if (runningRevitCount > 0)
                {
                    NoRevitSinceUtc = null;
                    return false;
                }

                NoRevitSinceUtc ??= utcNow;
                return NextDecision;
            }
        }

        [Fact]
        public void ActivityTabViewModel_PushLive_DetectsRunningInPlaceUpdateAndCapsSize()
        {
            var vm = new ActivityTabViewModel();
            var first = new ActivityEvent { Id = "ev-1", ProcessId = 1, Status = ActivityStatuses.Running, Summary = "Start" };
            var tick = new ActivityEvent { Id = "ev-1", ProcessId = 1, Status = ActivityStatuses.Running, Summary = "50%", Progress = 0.5 };
            var done = new ActivityEvent { Id = "ev-1", ProcessId = 1, Status = ActivityStatuses.Success, Summary = "Done" };

            Assert.False(vm.PushLive(first));
            Assert.True(vm.PushLive(tick));
            Assert.Single(vm.Activities);
            Assert.Equal("50%", vm.Activities[0].Summary);
            Assert.False(vm.PushLive(done));

            for (int i = 0; i < ActivityTabViewModel.MaxInMemoryActivities + 10; i++)
            {
                vm.PushLive(new ActivityEvent { Id = $"bulk-{i}", ProcessId = 1, Status = ActivityStatuses.Success });
            }

            Assert.Equal(ActivityTabViewModel.MaxInMemoryActivities, vm.Activities.Count);
        }

        [Fact]
        public void ActivityTabViewModel_FiltersProjectsStatusesAndBuildsDeterministicSignature()
        {
            var vm = new ActivityTabViewModel();
            var sessions = new List<RevitSessionInfo>
            {
                new() { ProcessId = 10, RevitVersion = "2024", ActiveDocumentKey = "proj-b", ActiveDocumentTitle = "Model_10.rvt", UiState = RevitUiStates.Ready }
            };

            vm.LoadHistory(sessions, new[]
            {
                new ActivityEvent { Id = "1", ProcessId = 99, DocumentKey = "dead", Status = ActivityStatuses.Error },
                new ActivityEvent { Id = "2", ProcessId = 10, DocumentKey = "proj-a", DocumentTitle = "Model_2.rvt", RevitVersion = "2024", Status = ActivityStatuses.Running },
                new ActivityEvent { Id = "3", ProcessId = 10, DocumentKey = "proj-b", DocumentTitle = "Model_10.rvt", RevitVersion = "2024", Status = ActivityStatuses.Error }
            });

            Assert.Equal(2, vm.Activities.Count);

            var projects = vm.BuildProjectItems(sessions);
            Assert.Equal(new[] { "proj-b", "proj-a" }, projects.Select(p => p.Key).ToArray());
            Assert.True(projects[0].IsActive);
            Assert.False(projects[1].IsActive);

            vm.SelectedProjectKey = "proj-b";
            vm.Filter = "errors";
            Assert.Single(vm.GetFilteredActivities());
            Assert.Equal("3", vm.GetFilteredActivities()[0].Id);

            string sig1 = vm.BuildProjectSelectorSignature("ru", projects);
            string sig2 = vm.BuildProjectSelectorSignature("en", projects);
            Assert.NotEqual(sig1, sig2);

            string? clearedKey = vm.ClearCurrent();
            Assert.Equal("proj-b", clearedKey);
            Assert.Null(vm.SelectedProjectKey);
            Assert.Single(vm.Activities);
        }

        [Fact]
        public void ClientsTabViewModel_GroupsInstalledAndTogglesNotInstalled()
        {
            var vm = new ClientsTabViewModel();
            vm.SetClients(new[]
            {
                MakeDetection("Zeta", AiClientStatus.NotConnected),
                MakeDetection("Alpha", AiClientStatus.Connected),
                MakeDetection("Beta", AiClientStatus.NotInstalled)
            });

            Assert.Single(vm.GetConnectableClients());
            Assert.Equal("Zeta", vm.GetConnectableClients()[0].Client.DisplayName);

            var collapsedRows = vm.BuildRows("en");
            Assert.Equal(2, collapsedRows.Count);
            var firstPair = Assert.IsType<ClientPairRow>(collapsedRows[0]);
            Assert.Equal("Alpha", firstPair.Left.Client.DisplayName);
            Assert.Equal("Zeta", firstPair.Right!.Client.DisplayName);
            var toggle = Assert.IsType<NotInstalledToggleRow>(collapsedRows[1]);
            Assert.Equal(1, toggle.Count);
            Assert.False(toggle.IsExpanded);

            vm.ToggleShowNotInstalled();
            var expandedRows = vm.BuildRows("en");
            Assert.Equal(3, expandedRows.Count);
            Assert.True(Assert.IsType<NotInstalledToggleRow>(expandedRows[1]).IsExpanded);
            Assert.Equal("Beta", Assert.IsType<ClientPairRow>(expandedRows[2]).Left.Client.DisplayName);
        }

        [Fact]
        public void UpdatesTabViewModel_DelegatesAutoInstallDecisionToSessionMonitor()
        {
            var fakeMonitor = new FakeSessionMonitorService();
            var vm = new UpdatesTabViewModel(fakeMonitor);
            var now = new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);

            Assert.False(vm.ShouldTriggerDeferredAutoInstall(0, now, _ => true));

            vm.MarkReadyForAutoInstall("C:\\fake\\installer.exe", "4.1.0");
            Assert.Equal(1, fakeMonitor.ResetCalls);
            Assert.True(vm.IsWaitingForRevit("4.1.0"));
            Assert.False(vm.IsWaitingForRevit("4.0.0"));

            // File missing prevents auto-install even if monitor says ready
            fakeMonitor.NextDecision = true;
            Assert.False(vm.ShouldTriggerDeferredAutoInstall(0, now, _ => false));

            // Revit running blocks auto-install
            Assert.False(vm.ShouldTriggerDeferredAutoInstall(1, now, _ => true));
            Assert.Equal(1, fakeMonitor.LastRunningCount);

            // Revit closed and monitor approves -> triggers
            Assert.True(vm.ShouldTriggerDeferredAutoInstall(0, now.AddSeconds(5), _ => true));

            // Once marked triggered, it does not re-trigger
            vm.MarkAutoInstallTriggered();
            Assert.False(vm.ShouldTriggerDeferredAutoInstall(0, now.AddSeconds(10), _ => true));

            vm.ClearReadyAutoInstall();
            Assert.Equal(2, fakeMonitor.ResetCalls);
            Assert.Null(vm.ReadyAutoInstallPath);
        }

        [Fact]
        public void UpdatesTabViewModel_ValidatesVersionsAndBuildsChangelogRows()
        {
            var vm = new UpdatesTabViewModel(new FakeSessionMonitorService());
            var state = new UpdateState
            {
                AutoCheckEnabled = true,
                LastCheckedUtc = new DateTime(2026, 12, 28, 0, 0, 0, DateTimeKind.Utc),
                AvailableUpdate = new AvailableUpdateInfo
                {
                    Version = "4.2.0",
                    Releases = new List<ReleaseEntry>
                    {
                        new() { Version = "4.2.0", Date = "2026-12-28", Notes = "Note 1" },
                        new() { Version = "4.1.0", Date = "2026-12-20", Notes = "Note 2" },
                        new() { Version = "4.0.0", Date = "2026-12-10", Notes = "Note 3" },
                        new() { Version = "3.9.0", Date = "2026-12-01", Notes = "Note 4" }
                    }
                }
            };

            Assert.True(UpdatesTabViewModel.IsScheduledCheckDue(state, new DateTime(2026, 12, 28, 6, 0, 0, DateTimeKind.Utc)));
            Assert.False(UpdatesTabViewModel.IsScheduledCheckDue(state, new DateTime(2026, 12, 28, 5, 59, 0, DateTimeKind.Utc)));
            Assert.NotNull(UpdatesTabViewModel.GetValidAvailableUpdate(state, "4.1.0"));
            Assert.Null(UpdatesTabViewModel.GetValidAvailableUpdate(state, "4.2.0"));

            state.SkippedVersion = "4.2.0";
            Assert.Null(UpdatesTabViewModel.GetValidAvailableUpdate(state, "4.1.0"));

            var collapsed = vm.BuildChangelogRows(state, "en");
            Assert.Equal(5, collapsed.Count); // header + 3 + toggle
            Assert.IsType<ChangelogHeaderRow>(collapsed[0]);
            Assert.IsType<ChangelogToggleRow>(collapsed[4]);

            vm.ToggleFullChangelog();
            var expanded = vm.BuildChangelogRows(state, "en");
            Assert.Equal(6, expanded.Count); // header + 4 + toggle
        }

        [Fact]
        public void SettingsTabViewModel_UsesInjectedAutostartAndCacheDelegates()
        {
            var fakeAutostart = new FakeAutostartService();
            int clearCount = 0;
            string stats = "1.50 MB (3 files)";

            var vm = new SettingsTabViewModel(
                fakeAutostart,
                formatCacheStats: () => stats,
                clearAllCaches: () =>
                {
                    clearCount++;
                    stats = "0.00 MB (0 files)";
                });

            Assert.False(vm.IsAutostartEnabled());
            vm.SetAutostartEnabled(true);
            Assert.True(vm.IsAutostartEnabled());
            Assert.Equal(1, fakeAutostart.SetCalls);

            Assert.Equal("1.50 MB (3 files)", vm.FormatCacheStats());
            Assert.Equal("0.00 MB (0 files)", vm.ClearCacheAndGetStats());
            Assert.Equal(1, clearCount);

            Assert.Equal("system", vm.Theme);
            Assert.True(vm.IsSystemTheme);
            Assert.Equal("light", SettingsTabViewModel.NormalizeTheme("Light"));
            Assert.Equal("dark", SettingsTabViewModel.NormalizeTheme("DARK"));
            Assert.Equal("system", SettingsTabViewModel.NormalizeTheme("invalid"));

            vm.Theme = "dark";
            Assert.True(vm.IsDarkTheme);
            Assert.False(vm.IsLightTheme);
            Assert.False(vm.IsSystemTheme);
        }

        [Fact]
        public void ActivityItemViewModel_UpdateFrom_RaisesPropertyChangedInPlace()
        {
            var tab = new ActivityTabViewModel();
            var sessions = new List<RevitSessionInfo>
            {
                new() { ProcessId = 42, RevitVersion = "2024", ActiveDocumentKey = "proj-1", ActiveDocumentTitle = "Tower.rvt", UiState = RevitUiStates.Ready }
            };

            var start = new ActivityEvent
            {
                Id = "live-1",
                ProcessId = 42,
                DocumentKey = "proj-1",
                DocumentTitle = "Tower.rvt",
                RevitVersion = "2024",
                Status = ActivityStatuses.Running,
                Summary = "Syncing",
                Progress = 0.2,
                ProgressText = "20 / 100"
            };
            tab.PushLive(start);
            tab.SyncFilteredItems("en", sessions);
            ActivityItemViewModel initialItem = Assert.Single(tab.FilteredItems);

            var changed = new HashSet<string>();
            initialItem.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != null) changed.Add(e.PropertyName);
            };

            var tick = new ActivityEvent
            {
                Id = "live-1",
                ProcessId = 42,
                DocumentKey = "proj-1",
                DocumentTitle = "Tower.rvt",
                RevitVersion = "2024",
                Status = ActivityStatuses.Running,
                Summary = "Syncing",
                Progress = 0.75,
                ProgressText = "75 / 100"
            };
            Assert.True(tab.PushLive(tick));
            Assert.True(tab.TryUpdateLiveItemInPlace(tick, "en", sessions));

            Assert.Same(initialItem, Assert.Single(tab.FilteredItems));
            Assert.Equal(75.0, initialItem.ProgressPercent);
            Assert.Equal("75 / 100", initialItem.ProgressLabel);
            Assert.True(initialItem.IsRunning);
            Assert.Contains(nameof(ActivityItemViewModel.ProgressPercent), changed);
            Assert.Contains(nameof(ActivityItemViewModel.StatusText), changed);
            Assert.Contains(nameof(ActivityItemViewModel.ProgressLabel), changed);

            changed.Clear();
            var finished = new ActivityEvent
            {
                Id = "live-1",
                ProcessId = 42,
                DocumentKey = "proj-1",
                DocumentTitle = "Tower.rvt",
                RevitVersion = "2024",
                Status = ActivityStatuses.Success,
                Summary = "Done",
                AffectedElementIds = new List<long> { 101, 102 }
            };
            Assert.False(tab.PushLive(finished));
            Assert.True(tab.TryUpdateLiveItemInPlace(finished, "en", sessions));

            Assert.False(initialItem.IsRunning);
            Assert.True(initialItem.HasElements);
            Assert.True(initialItem.CanSelectInRevit);
            Assert.NotNull(initialItem.SelectInRevitCommand);
            Assert.Contains(nameof(ActivityItemViewModel.IsRunning), changed);
        }

        [Fact]
        public async Task RelayCommands_AndAsyncRelayCommand_RespectCanExecuteAndCaptureExceptions()
        {
            bool allowed = false;
            int executed = 0;
            var cmd = new RelayCommand(() => executed++, () => allowed);
            Assert.False(cmd.CanExecute(null));
            cmd.Execute(null);
            Assert.Equal(0, executed);

            allowed = true;
            cmd.RaiseCanExecuteChanged();
            Assert.True(cmd.CanExecute(null));
            cmd.Execute(null);
            Assert.Equal(1, executed);

            string? received = null;
            var typedCmd = new RelayCommand<string>(s => received = s, s => !string.IsNullOrEmpty(s));
            Assert.False(typedCmd.CanExecute(""));
            typedCmd.Execute("");
            Assert.Null(received);
            typedCmd.Execute("updates");
            Assert.Equal("updates", received);

            ExceptionTrace.Clear();
            Exception? captured = null;
            var asyncCmd = new AsyncRelayCommand(
                async () =>
                {
                    await Task.Yield();
                    throw new InvalidOperationException("boom-test");
                },
                onError: ex => captured = ex);

            await asyncCmd.ExecuteAsync();

            Assert.IsType<InvalidOperationException>(captured);
            Assert.Equal("boom-test", captured!.Message);
            Assert.True(asyncCmd.CanExecute(null));
            Assert.Contains(
                ExceptionTrace.GetRecent(10),
                entry => entry.Context == nameof(AsyncRelayCommand) && entry.Message.Contains("boom-test"));
        }

        [Fact]
        public void MainWindowViewModel_CoordinatesTabsSnackbarAndAppHost()
        {
            var host = new FakeAppHost();
            var vm = new MainWindowViewModel(host, new FakeSessionMonitorService(), new FakeAutostartService());

            Assert.True(vm.IsActivityTabActive);
            Assert.False(vm.IsClientsTabActive);

            vm.SwitchTabCommand.Execute("clients");
            Assert.Equal("clients", vm.ActiveTab);
            Assert.True(vm.IsClientsTabActive);
            Assert.False(vm.IsActivityTabActive);

            vm.SwitchTabCommand.Execute("unknown");
            Assert.Equal("activity", vm.ActiveTab);
            Assert.True(vm.IsActivityTabActive);

            vm.ShowSnackbar("Saved");
            Assert.True(vm.IsSnackbarVisible);
            Assert.Equal("Saved", vm.SnackbarMessage);
            vm.DismissSnackbarCommand.Execute(null);
            Assert.False(vm.IsSnackbarVisible);

            vm.UpdateSessionStatus(0, "en", string.Empty);
            Assert.Equal("MdOnSurfaceMuted", vm.RevitStatusBrushKey);
            Assert.NotNull(host.LastTooltip);

            vm.UpdateSessionStatus(2, "en", "2 active");
            Assert.Equal("MdSuccess", vm.RevitStatusBrushKey);
            Assert.Equal("2 active", vm.RevitStatusTooltip);

            vm.UpdateAvailableUpdateBadge("4.3.0", "en");
            Assert.True(vm.HasAvailableUpdate);
            Assert.Equal("4.3.0", host.LastAvailableVersion);
            Assert.Equal("en", host.LastAvailableLang);

            vm.UpdateAvailableUpdateBadge(null, "en");
            Assert.False(vm.HasAvailableUpdate);
            Assert.Null(host.LastAvailableVersion);
        }

        [Fact]
        public void ClientsAndUpdatesTabViewModels_RefreshBindableRowsAndCommands()
        {
            var clientsVm = new ClientsTabViewModel();
            clientsVm.SetClients(new[]
            {
                MakeDetection("Alpha", AiClientStatus.Connected),
                MakeDetection("Beta", AiClientStatus.NotInstalled)
            });

            clientsVm.RefreshRows("en", _ => { }, clientsVm.ToggleShowNotInstalled);
            Assert.Equal(2, clientsVm.Rows.Count);
            var pair = Assert.IsType<ClientPairRowViewModel>(clientsVm.Rows[0]);
            Assert.Equal("Alpha", pair.Left.DisplayName);
            var toggleClients = Assert.IsType<NotInstalledToggleRowViewModel>(clientsVm.Rows[1]);
            toggleClients.ToggleCommand.Execute(null);
            Assert.True(clientsVm.ShowNotInstalledClients);

            var updatesVm = new UpdatesTabViewModel(new FakeSessionMonitorService());
            var state = new UpdateState
            {
                AvailableUpdate = new AvailableUpdateInfo
                {
                    Version = "4.2.0",
                    Releases = new List<ReleaseEntry>
                    {
                        new() { Version = "4.2.0", Date = "2026-12-28", Notes = "1" },
                        new() { Version = "4.1.0", Date = "2026-12-20", Notes = "2" },
                        new() { Version = "4.0.0", Date = "2026-12-10", Notes = "3" },
                        new() { Version = "3.9.0", Date = "2026-12-01", Notes = "4" }
                    }
                }
            };

            updatesVm.RefreshChangelogRows(state, "en", updatesVm.ToggleFullChangelog);
            Assert.Equal(5, updatesVm.ChangelogRows.Count);
            Assert.IsType<ChangelogHeaderItemViewModel>(updatesVm.ChangelogRows[0]);
            Assert.IsType<ChangelogReleaseItemViewModel>(updatesVm.ChangelogRows[1]);
            var toggleChangelog = Assert.IsType<ChangelogToggleItemViewModel>(updatesVm.ChangelogRows[4]);
            toggleChangelog.ToggleCommand.Execute(null);
            Assert.True(updatesVm.ShowFullChangelog);
        }

        private static AiClientDetectionResult MakeDetection(string name, AiClientStatus status)
        {
            return new AiClientDetectionResult
            {
                Client = new AiClientDescriptor
                {
                    Id = name.ToLowerInvariant(),
                    DisplayName = name,
                    ConfigPath = $"C:\\fake\\{name}.json"
                },
                Status = status
            };
        }
    }
}
