using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using RevitMCP.App.Services;
using RevitMCP.Shared.Activity;
using RevitMCP.Shared.Session;

namespace RevitMCP.App.ViewModels
{
    public sealed class ActivityItemViewModel : ViewModelBase
    {
        private string _toolLabel = string.Empty;
        private string _summary = string.Empty;
        private string _detailText = string.Empty;
        private string _statusText = string.Empty;
        private string _statusKind = "done";
        private string _statusBrushKey = "MdSuccess";
        private string _statusBgBrushKey = "MdSuccessBg";
        private bool _isRunning;
        private bool _isIndeterminate = true;
        private double _progressPercent;
        private string _progressLabel = string.Empty;
        private bool _hasProgressLabel;
        private string _timestampText = string.Empty;
        private string _durationText = string.Empty;
        private bool _hasDuration;
        private string _revitPart = string.Empty;
        private bool _hasRevitPart;
        private string _documentBadge = string.Empty;
        private bool _hasDocumentBadge;
        private string _documentTooltip = string.Empty;
        private bool _isMultiDocument;
        private string _errorMessage = string.Empty;
        private bool _hasError;
        private bool _hasElements;
        private bool _canSelectInRevit;
        private string _selectButtonText = string.Empty;
        private string _selectDisabledTip = string.Empty;
        private ICommand? _selectInRevitCommand;
        private int? _targetPid;
        private List<long>? _elementIds;
        private Func<int, List<long>, Task>? _selectHandler;

        public ActivityItemViewModel(string id)
        {
            Id = id;
        }

        public string Id { get; }
        public string ToolLabel { get => _toolLabel; private set => SetProperty(ref _toolLabel, value); }
        public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }
        public string DetailText { get => _detailText; private set => SetProperty(ref _detailText, value); }
        public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
        public string StatusKind { get => _statusKind; private set => SetProperty(ref _statusKind, value); }
        public string StatusBrushKey { get => _statusBrushKey; private set => SetProperty(ref _statusBrushKey, value); }
        public string StatusBgBrushKey { get => _statusBgBrushKey; private set => SetProperty(ref _statusBgBrushKey, value); }
        public bool IsRunning { get => _isRunning; private set => SetProperty(ref _isRunning, value); }
        public bool IsIndeterminate { get => _isIndeterminate; private set => SetProperty(ref _isIndeterminate, value); }
        public double ProgressPercent { get => _progressPercent; private set => SetProperty(ref _progressPercent, value); }
        public string ProgressLabel { get => _progressLabel; private set => SetProperty(ref _progressLabel, value); }
        public bool HasProgressLabel { get => _hasProgressLabel; private set => SetProperty(ref _hasProgressLabel, value); }
        public string TimestampText { get => _timestampText; private set => SetProperty(ref _timestampText, value); }
        public string DurationText { get => _durationText; private set => SetProperty(ref _durationText, value); }
        public bool HasDuration { get => _hasDuration; private set => SetProperty(ref _hasDuration, value); }
        public string RevitPart { get => _revitPart; private set => SetProperty(ref _revitPart, value); }
        public bool HasRevitPart { get => _hasRevitPart; private set => SetProperty(ref _hasRevitPart, value); }
        public string DocumentBadge { get => _documentBadge; private set => SetProperty(ref _documentBadge, value); }
        public bool HasDocumentBadge { get => _hasDocumentBadge; private set => SetProperty(ref _hasDocumentBadge, value); }
        public string DocumentTooltip { get => _documentTooltip; private set => SetProperty(ref _documentTooltip, value); }
        public bool IsMultiDocument { get => _isMultiDocument; private set => SetProperty(ref _isMultiDocument, value); }
        public string ErrorMessage { get => _errorMessage; private set => SetProperty(ref _errorMessage, value); }
        public bool HasError { get => _hasError; private set => SetProperty(ref _hasError, value); }
        public bool HasElements { get => _hasElements; private set => SetProperty(ref _hasElements, value); }
        public bool CanSelectInRevit { get => _canSelectInRevit; private set { if (SetProperty(ref _canSelectInRevit, value)) OnPropertyChanged(nameof(SelectButtonOpacity)); } }
        public double SelectButtonOpacity => _canSelectInRevit ? 1.0 : 0.45;
        public string SelectButtonText { get => _selectButtonText; private set => SetProperty(ref _selectButtonText, value); }
        public string SelectDisabledTip { get => _selectDisabledTip; private set => SetProperty(ref _selectDisabledTip, value); }
        public ICommand? SelectInRevitCommand { get => _selectInRevitCommand; private set => SetProperty(ref _selectInRevitCommand, value); }

        public void NotifyThemeChanged()
        {
            OnPropertyChanged(nameof(StatusBrushKey));
            OnPropertyChanged(nameof(StatusBgBrushKey));
        }

        public void UpdateFrom(
            ActivityEvent ev,
            string lang,
            IReadOnlyList<RevitSessionInfo> sessions,
            Func<int, List<long>, Task>? onSelectInRevit = null,
            Action<Exception>? onError = null)
        {
            if (onSelectInRevit != null) _selectHandler = onSelectInRevit;

            bool isRunning = string.Equals(ev.Status, ActivityStatuses.Running, StringComparison.OrdinalIgnoreCase);
            bool isError = string.Equals(ev.Status, ActivityStatuses.Error, StringComparison.OrdinalIgnoreCase);

            StatusKind = isRunning ? "running" : (isError ? "error" : "done");
            StatusBrushKey = isRunning ? "MdWarning" : (isError ? "MdError" : "MdSuccess");
            StatusBgBrushKey = isRunning ? "MdWarningBg" : (isError ? "MdErrorBg" : "MdSuccessBg");

            string baseStatus = isRunning
                ? AppStrings.Get("Activity.StatusRunning", lang)
                : (isError ? AppStrings.Get("Activity.StatusError", lang) : AppStrings.Get("Activity.StatusDone", lang));

            IsRunning = isRunning;
            if (isRunning && ev.Progress.HasValue)
            {
                double pct = Math.Clamp(ev.Progress.Value * 100.0, 0.0, 100.0);
                IsIndeterminate = false;
                ProgressPercent = pct;
                StatusText = $"{baseStatus} · {(int)Math.Round(pct)}%";
            }
            else
            {
                IsIndeterminate = true;
                ProgressPercent = 0;
                StatusText = baseStatus;
            }

            ProgressLabel = ev.ProgressText ?? string.Empty;
            HasProgressLabel = isRunning && !string.IsNullOrWhiteSpace(ev.ProgressText);

            ToolLabel = ev.AgentName ?? string.Empty;
            Summary = ev.Summary ?? string.Empty;
            DetailText = ev.ProgressText ?? string.Empty;
            TimestampText = ev.TimestampUtc.ToLocalTime().ToString("HH:mm:ss");

            HasDuration = ev.DurationMs.HasValue && ev.DurationMs.Value > 0;
            DurationText = HasDuration ? $"{ev.DurationMs!.Value} ms" : string.Empty;

            var eventDocs = ActivityFeedController.GetEventDocuments(ev);
            string revitLabel = !string.IsNullOrWhiteSpace(ev.RevitVersion) ? $"Revit {ev.RevitVersion}" : string.Empty;

            if (eventDocs.Count > 1)
            {
                IsMultiDocument = true;
                RevitPart = revitLabel;
                HasRevitPart = !string.IsNullOrEmpty(revitLabel);
                DocumentBadge = AppStrings.Format("Activity.MultiProjects", lang, eventDocs.Count);
                HasDocumentBadge = true;
                DocumentTooltip = string.Join("\n", eventDocs
                    .Select(d => !string.IsNullOrWhiteSpace(d.DocumentTitle) ? d.DocumentTitle! : (d.DocumentKey ?? "?"))
                    .OrderBy(t => t, NaturalStringComparer.Instance)
                    .Select(t => $"• {t}"));
            }
            else
            {
                IsMultiDocument = false;
                DocumentBadge = string.Empty;
                HasDocumentBadge = false;
                DocumentTooltip = string.Empty;

                string docPart = (eventDocs.Count == 1 && !string.IsNullOrWhiteSpace(eventDocs[0].DocumentTitle))
                    ? eventDocs[0].DocumentTitle!
                    : string.Empty;

                string combined = string.IsNullOrEmpty(revitLabel)
                    ? docPart
                    : (string.IsNullOrEmpty(docPart) ? revitLabel : $"{revitLabel} · {docPart}");
                RevitPart = combined;
                HasRevitPart = !string.IsNullOrEmpty(combined);
            }

            ErrorMessage = ev.ErrorMessage ?? string.Empty;
            HasError = !string.IsNullOrWhiteSpace(ev.ErrorMessage);

            bool hasElems = ev.AffectedElementIds != null && ev.AffectedElementIds.Count > 0;
            HasElements = hasElems;
            if (hasElems)
            {
                _elementIds = ev.AffectedElementIds!;
                string? evProjectKey = ActivityFeedController.ResolveProjectKey(ev.DocumentKey, ev.DocumentTitle);
                RevitSessionInfo? matching = !string.IsNullOrEmpty(evProjectKey)
                    ? sessions.FirstOrDefault(s => string.Equals(
                        ActivityFeedController.ResolveProjectKey(s.ActiveDocumentKey, s.ActiveDocumentTitle),
                        evProjectKey,
                        StringComparison.OrdinalIgnoreCase))
                    : null;

                _targetPid = matching?.ProcessId;
                CanSelectInRevit = matching != null;
                SelectButtonText = AppStrings.Format("Activity.SelectInRevit", lang, _elementIds.Count);
                SelectDisabledTip = matching == null
                    ? AppStrings.Format("Activity.SelectProjectInactiveTip", lang, string.IsNullOrWhiteSpace(ev.DocumentTitle) ? "..." : ev.DocumentTitle!)
                    : string.Empty;

                SelectInRevitCommand ??= new AsyncRelayCommand(
                    async () =>
                    {
                        if (_targetPid.HasValue && _elementIds != null && _selectHandler != null)
                        {
                            await _selectHandler(_targetPid.Value, _elementIds);
                        }
                    },
                    canExecute: () => CanSelectInRevit,
                    onError: onError);
                (SelectInRevitCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            }
            else
            {
                _elementIds = null;
                _targetPid = null;
                CanSelectInRevit = false;
                SelectButtonText = string.Empty;
                SelectDisabledTip = string.Empty;
            }
        }
    }

    public sealed class ProjectFilterItemViewModel : ViewModelBase
    {
        private bool _isSelected;

        public ProjectFilterItemViewModel(string? key, string label, string dotBrushKey, bool showDot, bool isSelected, Action<string?> onSelect)
        {
            Key = key;
            Label = label;
            DotBrushKey = dotBrushKey;
            ShowDot = showDot;
            _isSelected = isSelected;
            SelectCommand = new RelayCommand(() => onSelect(Key));
        }

        public string? Key { get; }
        public string Label { get; }
        public string DotBrushKey { get; }
        public bool ShowDot { get; }
        public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }
        public ICommand SelectCommand { get; }

        public void NotifyThemeChanged()
        {
            OnPropertyChanged(nameof(DotBrushKey));
        }
    }
}
