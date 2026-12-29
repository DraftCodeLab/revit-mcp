using System;
using System.Diagnostics;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Plugin.Commands
{
    public class ApplyChangesHandler
    {
        public ApplyChangesPluginResult Execute(Document doc, ApplyChangesPluginRequest request, Action<double?, string?>? reportProgress = null)
        {
            var sw = Stopwatch.StartNew();

            if (doc == null)
            {
                return ErrorResult("NO_ACTIVE_DOCUMENT", "No active document open in Revit.", request?.DryRun ?? false, sw);
            }

            if (request == null)
            {
                return ErrorResult("INVALID_REQUEST", "ApplyChangesPluginRequest is null.", false, sw);
            }

            if (doc.IsReadOnly)
            {
                return ErrorResult("DOCUMENT_READONLY", "Active Revit document is read-only.", request.DryRun, sw);
            }

            string actualDocKey = DocumentKeyResolver.Resolve(doc);
            if (!string.IsNullOrWhiteSpace(request.ExpectedDocKey) &&
                !string.Equals(actualDocKey, request.ExpectedDocKey, StringComparison.Ordinal))
            {
                return ErrorResult(
                    "DOC_KEY_MISMATCH",
                    $"Active Revit document ('{doc.Title}', key={actualDocKey}) does not match staged database key ({request.ExpectedDocKey}). Switch to the matching document or re-run sync_db.",
                    request.DryRun,
                    sw);
            }

            int totalQueued = (request.TypeChanges?.Count ?? 0) +
                              (request.ParamUpdates?.Count ?? 0) +
                              (request.Deletes?.Count ?? 0);

            if (totalQueued == 0)
            {
                sw.Stop();
                return new ApplyChangesPluginResult
                {
                    Success = true,
                    Status = "ok",
                    DryRun = request.DryRun,
                    DurationMs = sw.ElapsedMilliseconds
                };
            }

            bool isAtomic = string.Equals(request.ErrorPolicy, "atomic", StringComparison.OrdinalIgnoreCase);
            int chunkSize = request.ChunkSize <= 0 ? 500 : Math.Min(Math.Max(request.ChunkSize, 1), 5000);
            string txGroupName = string.IsNullOrWhiteSpace(request.TransactionName)
                ? "Revit MCP: Apply Staged Changes"
                : request.TransactionName!.Trim();

            var result = new ApplyChangesPluginResult
            {
                DryRun = request.DryRun
            };

            bool atomicAborted = false;
            Units docUnits = doc.GetUnits();
            int processedTotal = 0;
            Action<int> onChunkDone = count =>
            {
                processedTotal += count;
                if (reportProgress != null && totalQueued > 0)
                {
                    reportProgress((double)processedTotal / totalQueued, $"{processedTotal} / {totalQueued}");
                }
            };

            try
            {
                reportProgress?.Invoke(0.0, $"0 / {totalQueued}");
                using (var tg = new TransactionGroup(doc, txGroupName))
                {
                    tg.Start();

                    // Order strictly enforced: staged_type_changes -> staged_param_updates -> staged_deletes
                    if (request.TypeChanges != null && request.TypeChanges.Count > 0 && !atomicAborted)
                    {
                        ApplyChunkRunner.ProcessChunks(
                            doc,
                            request.TypeChanges,
                            chunkSize,
                            isAtomic,
                            "Change types",
                            (item, chunkCtx) => ApplyOperationExecutors.ApplyTypeChange(doc, item, chunkCtx),
                            result,
                            ref atomicAborted,
                            onChunkDone);
                    }

                    if (request.ParamUpdates != null && request.ParamUpdates.Count > 0 && !atomicAborted)
                    {
                        ApplyChunkRunner.ProcessChunks(
                            doc,
                            request.ParamUpdates,
                            chunkSize,
                            isAtomic,
                            "Update parameters",
                            (item, chunkCtx) => ApplyOperationExecutors.ApplyParamUpdate(doc, docUnits, item, request.OnlyEmpty, chunkCtx),
                            result,
                            ref atomicAborted,
                            onChunkDone);
                    }

                    if (request.Deletes != null && request.Deletes.Count > 0 && !atomicAborted)
                    {
                        ApplyChunkRunner.ProcessChunks(
                            doc,
                            request.Deletes,
                            chunkSize,
                            isAtomic,
                            "Delete elements",
                            (item, chunkCtx) => ApplyOperationExecutors.ApplyDelete(doc, item, chunkCtx),
                            result,
                            ref atomicAborted,
                            onChunkDone);
                    }

                    if (request.DryRun || atomicAborted)
                    {
                        tg.RollBack();
                    }
                    else
                    {
                        tg.Assimilate();
                    }
                }

                sw.Stop();
                result.DurationMs = sw.ElapsedMilliseconds;

                if (atomicAborted)
                {
                    result.Success = false;
                    result.Status = "rolled_back";
                    result.UpdatedParams.Clear();
                    result.UpdatedTypes.Clear();
                    result.DeletedUniqueIds.Clear();
                    result.AffectedElementIds = null;
                }
                else
                {
                    result.Success = true;
                    result.Status = result.Summary.Failed > 0 ? "partial" : "ok";
                }

                result.Warnings = ApplyChunkRunner.CompactWarnings(result.Warnings, maxIdsPerWarning: 15);
                return result;
            }
            catch (Exception ex)
            {
                sw.Stop();
                return ErrorResult("APPLY_CHANGES_FATAL", ex.Message, request.DryRun, sw);
            }
        }

        private static ApplyChangesPluginResult ErrorResult(string code, string message, bool dryRun, Stopwatch sw)
        {
            sw.Stop();
            return new ApplyChangesPluginResult
            {
                Success = false,
                Status = "error",
                ErrorCode = code,
                ErrorMessage = message,
                DryRun = dryRun,
                DurationMs = sw.ElapsedMilliseconds
            };
        }
    }
}
