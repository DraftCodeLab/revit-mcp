using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Client;
using RevitMCP.Cli.Database;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Cli.Database
{
    internal static class StagedChangesApplier
    {
        public const int MaxTypeChangesPerBatch = 25;
        public const int MaxDeletesPerBatch = 100;
        public const int MaxParamUpdatesPerBatch = 500;
        public const int MaxWarningElementIds = 15;

        public static async Task<ApplyChangesResult> ApplyAsync(
            IModelDbStore store,
            Func<CancellationToken, Task<RevitMcpClient>> getClientAsync,
            ApplyChangesRequest req,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(req.TransactionName))
            {
                return new ApplyChangesResult
                {
                    Success = false,
                    Status = "error",
                    ErrorCode = "INVALID_REQUEST",
                    ErrorMessage = "transactionName is required."
                };
            }

            if (!store.TryBuildPendingChangesPackage(
                req,
                out ApplyChangesPluginRequest? pluginReq,
                out string? docKey,
                out var preRejected,
                out string? errCode,
                out string? errMsg))
            {
                return new ApplyChangesResult
                {
                    Success = false,
                    Status = "error",
                    DocKey = docKey,
                    ErrorCode = errCode,
                    ErrorMessage = errMsg
                };
            }

            int pluginQueued = pluginReq!.TypeChanges.Count + pluginReq.ParamUpdates.Count + pluginReq.Deletes.Count;
            if (pluginQueued == 0)
            {
                var emptyPluginRes = new ApplyChangesPluginResult
                {
                    Success = preRejected.Count == 0,
                    Status = preRejected.Count == 0 ? "ok" : "partial",
                    DryRun = req.DryRun
                };
                return store.CommitApplyResults(docKey!, req, emptyPluginRes, preRejected);
            }

            var client = await getClientAsync(cancellationToken).ConfigureAwait(false);
            List<ApplyChangesPluginRequest> batches = BuildBatches(pluginReq);

            if (batches.Count == 1)
            {
                ApplyChangesPluginResult singleRes = await client.ApplyChangesAsync(batches[0], cancellationToken).ConfigureAwait(false);
                ApplyChangesResult finalSingle = store.CommitApplyResults(docKey!, req, singleRes, preRejected);
                finalSingle.BatchesExecuted = 1;
                if (finalSingle.Warnings != null)
                {
                    finalSingle.Warnings = CompactWarnings(finalSingle.Warnings, MaxWarningElementIds);
                }
                return finalSingle;
            }

            var aggSummary = new ApplyChangesSummary();
            var aggWarnings = new List<ApplyChangeWarning>();
            var aggErrorsByCode = new Dictionary<string, ApplyChangeErrorGroup>(StringComparer.OrdinalIgnoreCase);
            long totalDurationMs = 0;
            long lastDbRevision = 0;
            int batchesExecuted = 0;
            string? fatalErrorCode = null;
            string? fatalErrorMessage = null;
            StagedQueueCounts remainingPending = new StagedQueueCounts();

            for (int i = 0; i < batches.Count; i++)
            {
                var batchReq = batches[i];
                var batchPreRejected = i == 0 ? preRejected : new List<StagedChangeOutcome>();

                ApplyChangesPluginResult batchPluginRes = await client.ApplyChangesAsync(batchReq, cancellationToken).ConfigureAwait(false);
                batchesExecuted++;
                totalDurationMs += batchPluginRes.DurationMs;

                ApplyChangesResult batchCommitted = store.CommitApplyResults(docKey!, req, batchPluginRes, batchPreRejected);
                lastDbRevision = batchCommitted.DbRevision;
                remainingPending = batchCommitted.RemainingPending;

                MergeSummary(aggSummary, batchCommitted.Summary);
                if (batchCommitted.Warnings != null) aggWarnings.AddRange(batchCommitted.Warnings);
                if (batchCommitted.Errors != null) MergeErrors(aggErrorsByCode, batchCommitted.Errors);

                if (string.Equals(batchCommitted.Status, "error", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(batchCommitted.Status, "rolled_back", StringComparison.OrdinalIgnoreCase))
                {
                    fatalErrorCode = batchCommitted.ErrorCode;
                    fatalErrorMessage = $"Stopped at batch {i + 1}/{batches.Count}: {batchCommitted.ErrorMessage}";
                    break;
                }
            }

            string aggStatus;
            bool aggSuccess;
            if (fatalErrorCode != null)
            {
                aggStatus = aggSummary.Applied > 0 ? "partial" : "error";
                aggSuccess = false;
            }
            else if (aggSummary.Failed > 0)
            {
                aggStatus = "partial";
                aggSuccess = true;
            }
            else
            {
                aggStatus = "ok";
                aggSuccess = true;
            }

            var compactedWarnings = CompactWarnings(aggWarnings, MaxWarningElementIds);
            var errorList = aggErrorsByCode.Values.ToList();

            return new ApplyChangesResult
            {
                Success = aggSuccess,
                Status = aggStatus,
                ErrorCode = fatalErrorCode,
                ErrorMessage = fatalErrorMessage,
                DocKey = docKey,
                DryRun = req.DryRun,
                DbRevision = lastDbRevision,
                DurationMs = totalDurationMs,
                Summary = aggSummary,
                Warnings = compactedWarnings.Count > 0 ? compactedWarnings : null,
                Errors = errorList.Count > 0 ? errorList : null,
                RemainingPending = remainingPending,
                BatchesExecuted = batchesExecuted
            };
        }

        public static List<ApplyChangesPluginRequest> BuildBatches(ApplyChangesPluginRequest full)
        {
            bool isAtomic = string.Equals(full.ErrorPolicy, "atomic", StringComparison.OrdinalIgnoreCase);
            if (full.DryRun || isAtomic)
            {
                return new List<ApplyChangesPluginRequest> { full };
            }

            int paramBatchLimit = full.ChunkSize > 0
                ? Math.Min(full.ChunkSize, MaxParamUpdatesPerBatch)
                : MaxParamUpdatesPerBatch;

            var batches = new List<ApplyChangesPluginRequest>();

            for (int i = 0; i < full.TypeChanges.Count; i += MaxTypeChangesPerBatch)
            {
                var slice = full.TypeChanges.GetRange(i, Math.Min(MaxTypeChangesPerBatch, full.TypeChanges.Count - i));
                batches.Add(CloneHeader(full, typeChanges: slice));
            }

            for (int i = 0; i < full.ParamUpdates.Count; i += paramBatchLimit)
            {
                var slice = full.ParamUpdates.GetRange(i, Math.Min(paramBatchLimit, full.ParamUpdates.Count - i));
                batches.Add(CloneHeader(full, paramUpdates: slice));
            }

            for (int i = 0; i < full.Deletes.Count; i += MaxDeletesPerBatch)
            {
                var slice = full.Deletes.GetRange(i, Math.Min(MaxDeletesPerBatch, full.Deletes.Count - i));
                batches.Add(CloneHeader(full, deletes: slice));
            }

            if (batches.Count <= 1)
            {
                return new List<ApplyChangesPluginRequest> { full };
            }

            string baseSummary = !string.IsNullOrWhiteSpace(full.ActionSummary)
                ? full.ActionSummary!.Trim()
                : (full.TransactionName ?? "Apply changes");

            for (int idx = 0; idx < batches.Count; idx++)
            {
                var b = batches[idx];
                string kindLabel = b.TypeChanges.Count > 0 ? $"{b.TypeChanges.Count} types"
                    : b.ParamUpdates.Count > 0 ? $"{b.ParamUpdates.Count} params"
                    : $"{b.Deletes.Count} deletes";

                b.TransactionName = $"{full.TransactionName} ({idx + 1}/{batches.Count})";
                b.ActionSummary = $"{baseSummary} [batch {idx + 1}/{batches.Count}: {kindLabel}]";
            }

            return batches;
        }

        private static ApplyChangesPluginRequest CloneHeader(
            ApplyChangesPluginRequest src,
            List<StagedTypeChangeItem>? typeChanges = null,
            List<StagedParamUpdateItem>? paramUpdates = null,
            List<StagedDeleteItem>? deletes = null)
        {
            return new ApplyChangesPluginRequest
            {
                ActionSummary = src.ActionSummary,
                ExpectedDocKey = src.ExpectedDocKey,
                TransactionName = src.TransactionName,
                ErrorPolicy = src.ErrorPolicy,
                DryRun = src.DryRun,
                ChunkSize = src.ChunkSize,
                OnlyEmpty = src.OnlyEmpty,
                TypeChanges = typeChanges ?? new List<StagedTypeChangeItem>(),
                ParamUpdates = paramUpdates ?? new List<StagedParamUpdateItem>(),
                Deletes = deletes ?? new List<StagedDeleteItem>()
            };
        }

        public static List<ApplyChangeWarning> CompactWarnings(List<ApplyChangeWarning> rawWarnings, int maxIdsPerWarning)
        {
            if (rawWarnings == null || rawWarnings.Count == 0)
                return new List<ApplyChangeWarning>();

            var grouped = new Dictionary<string, (HashSet<long> Ids, int MinCount)>(StringComparer.Ordinal);
            var order = new List<string>();

            foreach (var w in rawWarnings)
            {
                string msg = string.IsNullOrWhiteSpace(w.Message) ? "(warning)" : w.Message.Trim();
                if (!grouped.TryGetValue(msg, out var entry))
                {
                    entry = (new HashSet<long>(), 0);
                    order.Add(msg);
                }

                if (w.ElementIds != null)
                {
                    foreach (long id in w.ElementIds)
                    {
                        if (id > 0) entry.Ids.Add(id);
                    }
                }

                int reportedCount = Math.Max(w.ElementCount, w.ElementIds?.Count ?? 0);
                entry.MinCount = Math.Max(entry.MinCount, reportedCount);
                grouped[msg] = entry;
            }

            var result = new List<ApplyChangeWarning>(order.Count);
            foreach (string msg in order)
            {
                var (ids, minCount) = grouped[msg];
                int total = Math.Max(ids.Count, minCount);
                bool truncated = ids.Count > maxIdsPerWarning || total > maxIdsPerWarning;
                result.Add(new ApplyChangeWarning
                {
                    Message = msg,
                    ElementCount = total,
                    ElementIds = ids.Count > 0 ? ids.Take(maxIdsPerWarning).ToList() : null,
                    Truncated = truncated
                });
            }

            return result;
        }

        private static void MergeSummary(ApplyChangesSummary target, ApplyChangesSummary part)
        {
            if (part == null) return;
            target.Applied += part.Applied;
            target.SkippedReadonly += part.SkippedReadonly;
            target.SkippedCheckedOut += part.SkippedCheckedOut;
            target.SkippedNonEmpty += part.SkippedNonEmpty;
            target.SkippedUnchanged += part.SkippedUnchanged;
            target.SkippedNotFound += part.SkippedNotFound;
            target.SkippedLinked += part.SkippedLinked;
            target.Failed += part.Failed;
        }

        private static void MergeErrors(Dictionary<string, ApplyChangeErrorGroup> target, List<ApplyChangeErrorGroup> part)
        {
            foreach (var g in part)
            {
                if (!target.TryGetValue(g.ErrorCode, out var existing))
                {
                    existing = new ApplyChangeErrorGroup { ErrorCode = g.ErrorCode };
                    target[g.ErrorCode] = existing;
                }
                existing.Count += g.Count;
                foreach (var s in g.Samples)
                {
                    if (existing.Samples.Count < 5)
                    {
                        existing.Samples.Add(s);
                    }
                }
            }
        }
    }
}
