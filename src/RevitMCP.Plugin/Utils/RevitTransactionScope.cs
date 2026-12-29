using System;
using System.Linq;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Failures;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Plugin.Utils
{
    /// <summary>
    /// Unified handle wrapping either a top-level <see cref="Transaction"/> or a nested
    /// <see cref="SubTransaction"/> when <see cref="Document.IsModifiable"/> is already true.
    /// </summary>
    public sealed class RevitTransactionHandle : IDisposable
    {
        private readonly Transaction? _transaction;
        private readonly SubTransaction? _subTransaction;
        private readonly SmartFailuresPreprocessor? _preprocessor;

        private RevitTransactionHandle(Transaction transaction, SmartFailuresPreprocessor preprocessor)
        {
            _transaction = transaction;
            _preprocessor = preprocessor;
        }

        private RevitTransactionHandle(SubTransaction subTransaction)
        {
            _subTransaction = subTransaction;
        }

        public bool IsSubTransaction => _subTransaction != null;
        public System.Collections.Generic.IReadOnlyList<WarningRecord> CapturedWarnings =>
            _preprocessor != null
                ? (System.Collections.Generic.IReadOnlyList<WarningRecord>)_preprocessor.CapturedWarnings
                : Array.Empty<WarningRecord>();

        public static RevitTransactionHandle Start(
            Document doc,
            string transactionName,
            IScriptExecutionContext? warningContext = null)
        {
            if (doc == null) throw new ArgumentNullException(nameof(doc));

            if (doc.IsModifiable)
            {
                var sub = new SubTransaction(doc);
                sub.Start();
                return new RevitTransactionHandle(sub);
            }

            var tx = new Transaction(doc, string.IsNullOrWhiteSpace(transactionName) ? "Revit MCP" : transactionName);
            var preprocessor = warningContext != null
                ? new SmartFailuresPreprocessor(warningContext)
                : new SmartFailuresPreprocessor();
            var failureOptions = tx.GetFailureHandlingOptions();
            failureOptions.SetFailuresPreprocessor(preprocessor);
            failureOptions.SetClearAfterRollback(true);
            tx.SetFailureHandlingOptions(failureOptions);
            tx.Start();
            return new RevitTransactionHandle(tx, preprocessor);
        }

        public TransactionStatus GetStatus()
        {
            return _transaction != null ? _transaction.GetStatus() : _subTransaction!.GetStatus();
        }

        public bool HasStarted()
        {
            return _transaction != null ? _transaction.HasStarted() : _subTransaction!.HasStarted();
        }

        public bool HasEnded()
        {
            return _transaction != null ? _transaction.HasEnded() : _subTransaction!.HasEnded();
        }

        public TransactionStatus Commit()
        {
            return _transaction != null ? _transaction.Commit() : _subTransaction!.Commit();
        }

        public TransactionStatus RollBack()
        {
            return _transaction != null ? _transaction.RollBack() : _subTransaction!.RollBack();
        }

        public void Dispose()
        {
            _transaction?.Dispose();
            _subTransaction?.Dispose();
        }

        public static string FormatCommitFailure(TransactionStatus status, IScriptExecutionContext? warningContext)
        {
            string baseMessage = $"Revit transaction did not commit (status: {status}).";
            if (warningContext == null)
            {
                return baseMessage;
            }

            var warnings = warningContext.GetWarnings();
            if (warnings == null || warnings.Count == 0)
            {
                return baseMessage;
            }

            var errorMessages = warnings
                .Where(w => string.Equals(w.Severity, "Error", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(w.Message))
                .Select(w => w.Message)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (errorMessages.Count == 0)
            {
                errorMessages = warnings
                    .Where(w => !string.IsNullOrWhiteSpace(w.Message))
                    .Select(w => w.Message)
                    .Distinct(StringComparer.Ordinal)
                    .Take(3)
                    .ToList();
            }

            return errorMessages.Count > 0
                ? $"{baseMessage} Revit failures: {string.Join("; ", errorMessages)}"
                : baseMessage;
        }
    }
}
