using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using RevitMCP.App.Services;
using RevitMCP.App.ViewModels;
using RevitMCP.Shared.Activity;
using RevitMCP.Shared.Session;
using ActivityEvent = RevitMCP.Shared.Activity.ActivityEvent;

namespace RevitMCP.App
{
    public partial class MainWindow
    {
        private void TryTriggerDeferredAutoInstall() => _vm.Updates.TryTriggerDeferredAutoInstall();

        public void SetSessionFilter(int pid)
        {
            RefreshSessions();
            RevitSessionInfo? match = _sessions.FirstOrDefault(s => s.ProcessId == pid);
            string? key = ActivityFeedController.ResolveProjectKey(match?.ActiveDocumentKey, match?.ActiveDocumentTitle);
            if (!string.IsNullOrEmpty(key))
            {
                _vm.Activity.SelectedProjectKey = key;
                RefreshProjectChips();
                TryTriggerDeferredAutoInstall();
                RenderActivityList();
            }
        }

        public void PushLiveActivity(ActivityEvent ev)
        {
            bool isRunningTick = _vm.Activity.PushLive(ev);
            if (!_vm.IsActivityTabActive) return;

            if (isRunningTick && _vm.Activity.TryUpdateLiveItemInPlace(
                ev, _vm.Settings.Language, _sessions, OnSelectElementsInRevitAsync, ex => ShowSnackbar(ex.Message)))
            {
                return;
            }

            RefreshProjectChips();
            TryTriggerDeferredAutoInstall();
            RenderActivityList();
        }

        public void RemoveProjectActivity(string projectKey)
        {
            if (string.IsNullOrWhiteSpace(projectKey)) return;
            int removed = _vm.Activity.RemoveByProject(projectKey);
            _activityStore.RemoveByProject(projectKey);

            if (removed > 0 || _vm.IsActivityTabActive)
            {
                RefreshProjectChips();
                TryTriggerDeferredAutoInstall();
                RenderActivityList();
            }
        }

        private void LoadActivityHistory()
        {
            List<RevitSessionInfo> liveSessions = SessionRegistry.GetActiveSessions();
            var alivePids = new HashSet<int>(liveSessions.Select(s => s.ProcessId));
            _activityStore.PruneToProcesses(alivePids);
            _vm.Activity.LoadHistory(liveSessions, alivePids.Count == 0 ? Enumerable.Empty<ActivityEvent>() : _activityStore.ReadRecent(200));
            RenderActivityList();
        }

        private void RefreshSessions()
        {
            _sessions = SessionRegistry.GetActiveSessions();
            var alivePids = new HashSet<int>(_sessions.Select(s => s.ProcessId));

            if (_vm.Activity.PruneDeadProcesses(alivePids) > 0)
            {
                _activityStore.PruneToProcesses(alivePids);
                if (_vm.IsActivityTabActive) RenderActivityList();
            }

            string tooltip = string.Join("\n", _sessions.Select(s =>
                $"Revit {s.RevitVersion} · {(string.IsNullOrWhiteSpace(s.ActiveDocumentTitle) ? "No document" : s.ActiveDocumentTitle)} ({s.UiState}, PID {s.ProcessId})"));
            _vm.UpdateSessionStatus(_sessions.Count, _vm.Settings.Language, tooltip);

            RefreshProjectChips();
            TryTriggerDeferredAutoInstall();

            string sig = ActivityTabViewModel.BuildActiveProjectsSignature(_sessions);
            if (!string.Equals(sig, _vm.Activity.LastActiveProjectsSignature, StringComparison.Ordinal))
            {
                _vm.Activity.LastActiveProjectsSignature = sig;
                if (_vm.IsActivityTabActive) RenderActivityList();
            }
        }

        private void RefreshProjectChips()
        {
            if (_vm.Activity.IsProjectDropDownOpen) return;
            _vm.Activity.SyncProjectItems(_sessions, _vm.Settings.Language, OnProjectSelected);
        }

        private void OnProjectSelected(string? projectKey)
        {
            bool toggleOff = _vm.Activity.UseChipSelector &&
                             !string.IsNullOrEmpty(projectKey) &&
                             string.Equals(_vm.Activity.SelectedProjectKey, projectKey, StringComparison.OrdinalIgnoreCase);

            string? nextKey = toggleOff ? null : projectKey;
            if (string.Equals(_vm.Activity.SelectedProjectKey, nextKey, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _vm.Activity.SelectedProjectKey = nextKey;
            RefreshProjectChips();
            TryTriggerDeferredAutoInstall();
            RenderActivityList();
        }

        private void RenderActivityList()
        {
            _vm.Activity.SyncFilteredItems(
                _vm.Settings.Language,
                _sessions,
                OnSelectElementsInRevitAsync,
                ex => ShowSnackbar(ex.Message));
        }

        private async Task OnSelectElementsInRevitAsync(int targetPid, List<long> ids)
        {
            var (ok, err) = await RevitSelectionClient.SelectElementsAsync(targetPid, ids);
            ShowSnackbar(ok
                ? AppStrings.Format("Activity.SelectSent", _vm.Settings.Language, ids.Count, targetPid)
                : AppStrings.Format("Activity.SelectFailed", _vm.Settings.Language, err ?? "Error"));
        }

        private void OnClearActivityRequested()
        {
            string? clearedKey = _vm.Activity.ClearCurrent();
            if (clearedKey != null) _activityStore.RemoveByProject(clearedKey);
            else _activityStore.Clear();

            RefreshProjectChips();
            TryTriggerDeferredAutoInstall();
            RenderActivityList();
        }
    }
}
