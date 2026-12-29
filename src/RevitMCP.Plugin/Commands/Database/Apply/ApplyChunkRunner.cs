using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Plugin.Commands
{
    internal sealed class ApplyChunkContext
    {
        public readonly List<(StagedChangeOutcome Outcome, long ElementIdLong)> Entries = new List<(StagedChangeOutcome, long)>();
        public readonly List<AppliedParamSnapshot> UpdatedParams = new List<AppliedParamSnapshot>();
        public readonly List<AppliedTypeSnapshot> UpdatedTypes = new List<AppliedTypeSnapshot>();
        public readonly List<string> DeletedUniqueIds = new List<string>();
    }

    internal static class ApplyChunkRunner
    {
        private sealed class ApplyFailuresPreprocessor : IFailuresPreprocessor
        {
            public readonly List<ApplyChangeWarning> Warnings = new List<ApplyChangeWarning>();
            public readonly List<string> ErrorMessages = new List<string>();
            public readonly HashSet<long> FailingElementIds = new HashSet<long>();

            public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
            {
                bool hasError = false;
                IList<FailureMessageAccessor> failures = failuresAccessor.GetFailureMessages();
                foreach (FailureMessageAccessor f in failures)
                {
                    FailureSeverity sev = f.GetSeverity();
                    string desc = f.GetDescriptionText() ?? string.Empty;
                    var ids = new List<long>();
                    foreach (ElementId eid in f.GetFailingElementIds())
                    {
                        long idLong = eid.ToLongId();
                        if (idLong != -1) ids.Add(idLong);
                    }

                    if (sev == FailureSeverity.Warning)
                    {
                        Warnings.Add(new ApplyChangeWarning
                        {
                            Message = desc,
                            ElementIds = ids.Count > 0 ? ids : null
                        });
                        failuresAccessor.DeleteWarning(f);
                    }
                    else if (sev == FailureSeverity.Error)
                    {
                        hasError = true;
                        ErrorMessages.Add(desc);
                        foreach (long idLong in ids)
                        {
                            FailingElementIds.Add(idLong);
                        }
                    }
                }

                if (hasError)
                {
                    FailureHandlingOptions opts = failuresAccessor.GetFailureHandlingOptions();
                    opts.SetClearAfterRollback(true);
                    failuresAccessor.SetFailureHandlingOptions(opts);
                    return FailureProcessingResult.ProceedWithRollBack;
                }

                return FailureProcessingResult.Continue;
            }
        }

        public static void ProcessChunks<T>(
            Document doc,
            List<T> items,
            int chunkSize,
            bool isAtomic,
            string txPrefix,
            Func<T, ApplyChunkContext, bool> applyItem,
            ApplyChangesPluginResult result,
            ref bool atomicAborted,
            Action<int>? onChunkDone = null)
        {
            int chunkIndex = 0;
            for (int offset = 0; offset < items.Count && !atomicAborted; offset += chunkSize)
            {
                chunkIndex++;
                int count = Math.Min(chunkSize, items.Count - offset);
                var slice = items.GetRange(offset, count);

                RunChunkWithRetry(
                    doc,
                    slice,
                    $"{txPrefix} ({chunkIndex})",
                    isAtomic,
                    applyItem,
                    result,
                    ref atomicAborted,
                    allowRetry: !isAtomic);

                onChunkDone?.Invoke(count);
            }
        }

        private static void RunChunkWithRetry<T>(
            Document doc,
            List<T> slice,
            string txName,
            bool isAtomic,
            Func<T, ApplyChunkContext, bool> applyItem,
            ApplyChangesPluginResult result,
            ref bool atomicAborted,
            bool allowRetry)
        {
            var chunkCtx = new ApplyChunkContext();
            var preprocessor = new ApplyFailuresPreprocessor();
            bool localFatalForAtomic = false;

            TransactionStatus commitStatus;
            using (var tx = new Transaction(doc, txName))
            {
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(preprocessor);
                fho.SetClearAfterRollback(true);
                tx.SetFailureHandlingOptions(fho);

                tx.Start();

                for (int i = 0; i < slice.Count; i++)
                {
                    bool hadError = !applyItem(slice[i], chunkCtx);
                    if (hadError && isAtomic)
                    {
                        localFatalForAtomic = true;
                        break;
                    }
                }

                if (localFatalForAtomic)
                {
                    tx.RollBack();
                    commitStatus = TransactionStatus.RolledBack;
                }
                else
                {
                    commitStatus = tx.Commit();
                }
            }

            if (preprocessor.Warnings.Count > 0)
            {
                result.Warnings.AddRange(preprocessor.Warnings);
            }

            if (localFatalForAtomic)
            {
                atomicAborted = true;
                RecordOutcomes(chunkCtx, result, isCommitted: false);
                return;
            }

            if (commitStatus == TransactionStatus.Committed)
            {
                RecordOutcomes(chunkCtx, result, isCommitted: true);
                return;
            }

            // Transaction rolled back by Revit due to FailureSeverity.Error
            string revitErrText = preprocessor.ErrorMessages.Count > 0
                ? string.Join(" | ", preprocessor.ErrorMessages.Distinct())
                : "Revit rolled back the transaction due to a model error.";

            if (isAtomic)
            {
                atomicAborted = true;
                foreach (var (outcome, _) in chunkCtx.Entries)
                {
                    if (outcome.Status == "applied")
                    {
                        outcome.Status = "failed";
                        outcome.ErrorCode = "revit_error";
                        outcome.ErrorMessage = revitErrText;
                    }
                }
                RecordOutcomes(chunkCtx, result, isCommitted: false);
                return;
            }

            // best_effort: isolate failing elements and retry once without culprits
            if (allowRetry && preprocessor.FailingElementIds.Count > 0)
            {
                var retrySlice = new List<T>();
                var failedEntries = new List<StagedChangeOutcome>();

                for (int i = 0; i < slice.Count && i < chunkCtx.Entries.Count; i++)
                {
                    var (outcome, eid) = chunkCtx.Entries[i];
                    if (outcome.Status == "applied" && eid > 0 && preprocessor.FailingElementIds.Contains(eid))
                    {
                        outcome.Status = "failed";
                        outcome.ErrorCode = "revit_error";
                        outcome.ErrorMessage = revitErrText;
                        failedEntries.Add(outcome);
                    }
                    else if (outcome.Status == "applied")
                    {
                        retrySlice.Add(slice[i]);
                    }
                    else
                    {
                        // Already skipped/failed before commit
                        failedEntries.Add(outcome);
                    }
                }

                if (failedEntries.Count > 0 && retrySlice.Count > 0 && retrySlice.Count < slice.Count)
                {
                    foreach (var o in failedEntries)
                    {
                        AccumulateOutcome(o, result);
                    }

                    RunChunkWithRetry(
                        doc,
                        retrySlice,
                        txName + " (retry)",
                        isAtomic: false,
                        applyItem,
                        result,
                        ref atomicAborted,
                        allowRetry: false);
                    return;
                }
            }

            // Could not isolate or retry also failed: mark all previously applied items as chunk_rolled_back
            foreach (var (outcome, _) in chunkCtx.Entries)
            {
                if (outcome.Status == "applied")
                {
                    outcome.Status = "failed";
                    outcome.ErrorCode = "chunk_rolled_back";
                    outcome.ErrorMessage = revitErrText;
                }
            }
            RecordOutcomes(chunkCtx, result, isCommitted: false);
        }

        private static void RecordOutcomes(ApplyChunkContext chunkCtx, ApplyChangesPluginResult result, bool isCommitted)
        {
            const int MaxAffectedIdsForUi = 200;
            foreach (var (outcome, eid) in chunkCtx.Entries)
            {
                AccumulateOutcome(outcome, result);
                if (isCommitted && outcome.Status == "applied" && eid > 0)
                {
                    result.AffectedElementIds ??= new List<long>();
                    if (result.AffectedElementIds.Count < MaxAffectedIdsForUi && !result.AffectedElementIds.Contains(eid))
                    {
                        result.AffectedElementIds.Add(eid);
                    }
                }
            }

            if (isCommitted)
            {
                result.UpdatedParams.AddRange(chunkCtx.UpdatedParams);
                result.UpdatedTypes.AddRange(chunkCtx.UpdatedTypes);
                result.DeletedUniqueIds.AddRange(chunkCtx.DeletedUniqueIds);
            }
        }

        private static void AccumulateOutcome(StagedChangeOutcome o, ApplyChangesPluginResult result)
        {
            result.Outcomes.Add(o);
            switch (o.Status)
            {
                case "applied":
                    result.Summary.Applied++;
                    break;
                case "skipped":
                    switch (o.ErrorCode)
                    {
                        case "readonly":
                            result.Summary.SkippedReadonly++;
                            break;
                        case "already_filled":
                            result.Summary.SkippedNonEmpty++;
                            break;
                        case "unchanged":
                            result.Summary.SkippedUnchanged++;
                            break;
                    }
                    break;
                case "failed":
                    result.Summary.Failed++;
                    switch (o.ErrorCode)
                    {
                        case "not_found":
                            result.Summary.SkippedNotFound++;
                            break;
                        case "checked_out":
                            result.Summary.SkippedCheckedOut++;
                            break;
                    }
                    break;
            }
        }

        public static List<ApplyChangeWarning> CompactWarnings(List<ApplyChangeWarning> rawWarnings, int maxIdsPerWarning)
        {
            if (rawWarnings == null || rawWarnings.Count == 0)
                return new List<ApplyChangeWarning>();

            var grouped = new Dictionary<string, HashSet<long>>(StringComparer.Ordinal);
            var order = new List<string>();

            foreach (var w in rawWarnings)
            {
                string msg = string.IsNullOrWhiteSpace(w.Message) ? "(warning)" : w.Message.Trim();
                if (!grouped.TryGetValue(msg, out var idSet))
                {
                    idSet = new HashSet<long>();
                    grouped[msg] = idSet;
                    order.Add(msg);
                }

                if (w.ElementIds != null)
                {
                    foreach (long id in w.ElementIds)
                    {
                        if (id > 0) idSet.Add(id);
                    }
                }
            }

            var compacted = new List<ApplyChangeWarning>(order.Count);
            foreach (string msg in order)
            {
                var idSet = grouped[msg];
                int total = idSet.Count;
                bool truncated = total > maxIdsPerWarning;
                List<long>? sample = total > 0
                    ? idSet.Take(maxIdsPerWarning).ToList()
                    : null;

                compacted.Add(new ApplyChangeWarning
                {
                    Message = msg,
                    ElementCount = total,
                    ElementIds = sample,
                    Truncated = truncated
                });
            }

            return compacted;
        }

        public static StagedChangeOutcome MakeOutcome(
            string queue,
            long changeId,
            string targetUniqueId,
            long? paramId,
            string status,
            string? errorCode,
            string? errorMessage)
        {
            return new StagedChangeOutcome
            {
                Queue = queue,
                ChangeId = changeId,
                TargetUniqueId = targetUniqueId,
                ParamId = paramId,
                Status = status,
                ErrorCode = errorCode,
                ErrorMessage = errorMessage
            };
        }
    }
}
