using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Plugin.Failures
{
    /// <summary>
    /// Lightweight <see cref="IScriptExecutionContext"/> used by command handlers to capture
    /// Revit warnings, dialogs, logs, and affected elements without a Roslyn script session.
    /// </summary>
    internal sealed class WarningCollectorContext : IScriptExecutionContext
    {
        private readonly List<WarningRecord> _warnings = new List<WarningRecord>();
        private readonly List<CapturedDialogRecord> _dialogs = new List<CapturedDialogRecord>();
        private readonly List<string> _logs = new List<string>();
        private readonly List<long> _affected = new List<long>();

        public void Log(object? message) => _logs.Add(message?.ToString() ?? string.Empty);
        public void Print(object? message) => _logs.Add(message?.ToString() ?? string.Empty);
        public void TrackElement(long elementId) => _affected.Add(elementId);
        public void AddAffectedElements(IEnumerable<long> ids) { if (ids != null) _affected.AddRange(ids); }
        public void AddWarning(WarningRecord warning) => _warnings.Add(warning);
        public IReadOnlyList<WarningRecord> GetWarnings() => _warnings;
        public void AddCapturedDialog(CapturedDialogRecord dialog) => _dialogs.Add(dialog);
        public IReadOnlyList<CapturedDialogRecord> GetCapturedDialogs() => _dialogs;
        public IReadOnlyList<string> GetLogs() => _logs;
        public IReadOnlyList<long> GetAffectedElementIds() => _affected;
    }
}
