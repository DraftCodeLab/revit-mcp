using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Cli.Database
{
    internal static class ModelDbStagingCommitter
    {
        public static ApplyChangesResult CommitApplyResults(
            string docKey,
            ApplyChangesRequest request,
            ApplyChangesPluginResult pluginResult,
            List<StagedChangeOutcome> preRejectedOutcomes,
            string stagingDbPath,
            string modelDbPath,
            object syncLock)
        {
            var allOutcomes = new List<StagedChangeOutcome>(preRejectedOutcomes.Count + (pluginResult.Outcomes?.Count ?? 0));
            allOutcomes.AddRange(preRejectedOutcomes);
            if (pluginResult.Outcomes != null) allOutcomes.AddRange(pluginResult.Outcomes);

            var summary = pluginResult.Summary ?? new ApplyChangesSummary();
            foreach (var pre in preRejectedOutcomes)
            {
                if (string.Equals(pre.ErrorCode, "linked_element_readonly", StringComparison.Ordinal))
                {
                    summary.SkippedLinked++;
                    summary.Failed++;
                }
            }

            string finalStatus = pluginResult.Status ?? (pluginResult.Success ? "ok" : "error");
            if (finalStatus == "ok" && summary.Failed > 0) finalStatus = "partial";

            long dbRevision = 0;
            StagedQueueCounts remainingPending = new StagedQueueCounts();

            lock (syncLock)
            {
                bool shouldPersistChanges = !request.DryRun &&
                                            !string.Equals(finalStatus, "rolled_back", StringComparison.OrdinalIgnoreCase) &&
                                            !string.Equals(finalStatus, "error", StringComparison.OrdinalIgnoreCase);

                if (File.Exists(stagingDbPath))
                {
                    remainingPending = UpdateStagingStatuses(stagingDbPath, allOutcomes, shouldPersistChanges, request.ClearApplied);
                }

                if (File.Exists(modelDbPath))
                {
                    dbRevision = SyncAppliedChangesToModelDb(modelDbPath, pluginResult, shouldPersistChanges);
                }
            }

            var errorGroups = allOutcomes
                .Where(o => string.Equals(o.Status, "failed", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(o.ErrorCode))
                .GroupBy(o => o.ErrorCode!, StringComparer.OrdinalIgnoreCase)
                .Select(g => new ApplyChangeErrorGroup
                {
                    ErrorCode = g.Key,
                    Count = g.Count(),
                    Samples = g.Take(5).Select(o => new ApplyChangeErrorSample
                    {
                        ChangeId = o.ChangeId, Queue = o.Queue, TargetUniqueId = o.TargetUniqueId,
                        ParamId = o.ParamId, Message = o.ErrorMessage
                    }).ToList()
                })
                .ToList();

            return new ApplyChangesResult
            {
                Success = pluginResult.Success && finalStatus != "error",
                Status = finalStatus, ErrorCode = pluginResult.ErrorCode, ErrorMessage = pluginResult.ErrorMessage,
                DocKey = docKey, DryRun = request.DryRun, DbRevision = dbRevision, DurationMs = pluginResult.DurationMs,
                Summary = summary,
                Warnings = pluginResult.Warnings != null && pluginResult.Warnings.Count > 0 ? pluginResult.Warnings : null,
                Errors = errorGroups.Count > 0 ? errorGroups : null,
                RemainingPending = remainingPending
            };
        }

        private static StagedQueueCounts UpdateStagingStatuses(
            string stagingDbPath, List<StagedChangeOutcome> allOutcomes, bool shouldPersistChanges, bool clearApplied)
        {
            var stgConnStr = new SqliteConnectionStringBuilder { DataSource = stagingDbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
            using var stgConn = new SqliteConnection(stgConnStr);
            stgConn.Open();
            ModelDbStagingStore.EnsureStagingSchema(stgConn);

            if (shouldPersistChanges)
            {
                using var tx = stgConn.BeginTransaction();
                using var updParamCmd = CreateOutcomeUpdateCmd(stgConn, tx, "staged_param_updates");
                using var updTypeCmd = CreateOutcomeUpdateCmd(stgConn, tx, "staged_type_changes");
                using var updDelCmd = CreateOutcomeUpdateCmd(stgConn, tx, "staged_deletes");

                foreach (var o in allOutcomes)
                {
                    SqliteCommand cmd = o.Queue switch { "type" => updTypeCmd, "delete" => updDelCmd, _ => updParamCmd };
                    cmd.Parameters["$st"].Value = o.Status;
                    cmd.Parameters["$ec"].Value = (object?)o.ErrorCode ?? DBNull.Value;
                    cmd.Parameters["$em"].Value = (object?)o.ErrorMessage ?? DBNull.Value;
                    cmd.Parameters["$id"].Value = o.ChangeId;
                    cmd.ExecuteNonQuery();
                }

                if (clearApplied)
                {
                    ModelDbMetaHelpers.ExecuteNonQuery(stgConn, tx, "DELETE FROM staged_param_updates WHERE status = 'applied';");
                    ModelDbMetaHelpers.ExecuteNonQuery(stgConn, tx, "DELETE FROM staged_type_changes WHERE status = 'applied';");
                    ModelDbMetaHelpers.ExecuteNonQuery(stgConn, tx, "DELETE FROM staged_deletes WHERE status = 'applied';");
                }
                tx.Commit();
            }

            return ModelDbStagingStore.ReadPendingCounts(stgConn, null);
        }

        private static long SyncAppliedChangesToModelDb(string modelDbPath, ApplyChangesPluginResult pluginResult, bool shouldPersistChanges)
        {
            var mdlConnStr = new SqliteConnectionStringBuilder { DataSource = modelDbPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString();
            using var mdlConn = new SqliteConnection(mdlConnStr);
            mdlConn.Open();
            ModelDbMetaHelpers.ExecuteNonQuery(mdlConn, null, "PRAGMA foreign_keys = ON;");

            bool hasModelUpdates = shouldPersistChanges &&
                ((pluginResult.UpdatedTypes != null && pluginResult.UpdatedTypes.Count > 0) ||
                 (pluginResult.UpdatedParams != null && pluginResult.UpdatedParams.Count > 0) ||
                 (pluginResult.DeletedUniqueIds != null && pluginResult.DeletedUniqueIds.Count > 0));

            if (!hasModelUpdates) return ModelDbMetaHelpers.ReadMetaLong(mdlConn, null, "db_revision");

            using var tx = mdlConn.BeginTransaction();

            if (pluginResult.UpdatedTypes != null && pluginResult.UpdatedTypes.Count > 0)
            {
                using var cmd = mdlConn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"
                    UPDATE elements
                    SET type_row_id = (SELECT row_id FROM elements WHERE link_row_id = 0 AND unique_id = $newTypeUid),
                        family_name = COALESCE($fam, family_name),
                        type_name   = COALESCE($tn, type_name)
                    WHERE link_row_id = 0 AND unique_id = $uid;";
                var pNewType = cmd.Parameters.Add("$newTypeUid", SqliteType.Text);
                var pFam = cmd.Parameters.Add("$fam", SqliteType.Text);
                var pTn = cmd.Parameters.Add("$tn", SqliteType.Text);
                var pUid = cmd.Parameters.Add("$uid", SqliteType.Text);
                cmd.Prepare();

                foreach (var ut in pluginResult.UpdatedTypes)
                {
                    pNewType.Value = ut.NewTypeUniqueId;
                    pFam.Value = (object?)ut.FamilyName ?? DBNull.Value;
                    pTn.Value = (object?)ut.TypeName ?? DBNull.Value;
                    pUid.Value = ut.TargetUniqueId;
                    cmd.ExecuteNonQuery();
                }
            }

            if (pluginResult.UpdatedParams != null && pluginResult.UpdatedParams.Count > 0)
            {
                using var cmd = mdlConn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"
                    INSERT OR REPLACE INTO parameters (element_row_id, param_id, value_text, value_num, value_element_id, is_readonly)
                    SELECT row_id, $pid, $vt, $vn, $ve, $ro FROM elements WHERE link_row_id = 0 AND unique_id = $uid;";
                var pPid = cmd.Parameters.Add("$pid", SqliteType.Integer);
                var pVt = cmd.Parameters.Add("$vt", SqliteType.Text);
                var pVn = cmd.Parameters.Add("$vn", SqliteType.Real);
                var pVe = cmd.Parameters.Add("$ve", SqliteType.Integer);
                var pRo = cmd.Parameters.Add("$ro", SqliteType.Integer);
                var pUid = cmd.Parameters.Add("$uid", SqliteType.Text);
                cmd.Prepare();

                foreach (var up in pluginResult.UpdatedParams)
                {
                    pPid.Value = up.ParamId;
                    pVt.Value = (object?)up.ValueText ?? DBNull.Value;
                    pVn.Value = up.ValueNum.HasValue ? (object)up.ValueNum.Value : DBNull.Value;
                    pVe.Value = up.ValueElementId.HasValue ? (object)up.ValueElementId.Value : DBNull.Value;
                    pRo.Value = up.IsReadOnly ? 1 : 0;
                    pUid.Value = up.TargetUniqueId;
                    cmd.ExecuteNonQuery();
                }
            }

            if (pluginResult.DeletedUniqueIds != null && pluginResult.DeletedUniqueIds.Count > 0)
            {
                using var cmd = mdlConn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM elements WHERE link_row_id = 0 AND unique_id = $uid;";
                var pUid = cmd.Parameters.Add("$uid", SqliteType.Text);
                cmd.Prepare();

                foreach (string delUid in pluginResult.DeletedUniqueIds)
                {
                    pUid.Value = delUid;
                    cmd.ExecuteNonQuery();
                }
            }

            long dbRevision = ModelDbMetaHelpers.ReadMetaLong(mdlConn, tx, "db_revision") + 1;
            ModelDbMetaHelpers.UpsertMeta(mdlConn, tx, "db_revision", dbRevision.ToString(CultureInfo.InvariantCulture));
            tx.Commit();
            return dbRevision;
        }

        private static SqliteCommand CreateOutcomeUpdateCmd(SqliteConnection conn, SqliteTransaction tx, string tableName)
        {
            var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"UPDATE {tableName} SET status = $st, error_code = $ec, error_message = $em WHERE change_id = $id;";
            cmd.Parameters.Add("$st", SqliteType.Text);
            cmd.Parameters.Add("$ec", SqliteType.Text);
            cmd.Parameters.Add("$em", SqliteType.Text);
            cmd.Parameters.Add("$id", SqliteType.Integer);
            cmd.Prepare();
            return cmd;
        }
    }
}
