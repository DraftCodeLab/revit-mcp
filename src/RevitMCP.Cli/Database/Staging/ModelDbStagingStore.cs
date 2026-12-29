using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;
using RevitMCP.Shared.Commands;
using SQLitePCL;

namespace RevitMCP.Cli.Database
{
    internal static class ModelDbStagingStore
    {
        private static readonly HashSet<string> AllowedStagingTables = new(StringComparer.OrdinalIgnoreCase)
        {
            "staged_param_updates",
            "staged_type_changes",
            "staged_deletes"
        };

        public static void AttachStagingReadOnly(SqliteConnection conn, string stagingPath)
        {
            string escaped = stagingPath.Replace("'", "''");
            ModelDbMetaHelpers.ExecuteNonQuery(conn, null, $"ATTACH DATABASE '{escaped}' AS staging;");
            ModelDbMetaHelpers.ExecuteNonQuery(conn, null, @"
                CREATE TEMP VIEW IF NOT EXISTS v_staged_diff AS
                SELECT
                    s.change_id, s.status, s.error_code, s.error_message, s.target_unique_id,
                    e.element_id, e.is_type, e.category, e.family_name, e.type_name,
                    s.param_id, d.name AS param_name, d.storage_type, d.unit_symbol,
                    p.value_text AS old_value_text, p.value_num AS old_value_num, p.value_element_id AS old_element_id,
                    s.new_value_text, s.new_value_num, s.new_element_id, s.new_element_unique_id,
                    s.value_mode, s.note
                FROM staging.staged_param_updates s
                LEFT JOIN main.elements e ON e.link_row_id = 0 AND e.unique_id = s.target_unique_id
                LEFT JOIN main.param_defs d ON d.param_id = s.param_id
                LEFT JOIN main.parameters p ON p.element_row_id = e.row_id AND p.param_id = s.param_id;");
        }

        public static void EnsureStagingSchema(SqliteConnection conn)
        {
            ModelDbMetaHelpers.ExecuteNonQuery(conn, null, "PRAGMA journal_mode = WAL;");
            ModelDbMetaHelpers.ExecuteNonQuery(conn, null, "PRAGMA synchronous = NORMAL;");
            ModelDbMetaHelpers.ExecuteNonQuery(conn, null, @"
                CREATE TABLE IF NOT EXISTS staged_param_updates (
                    change_id             INTEGER PRIMARY KEY AUTOINCREMENT,
                    target_unique_id      TEXT NOT NULL,
                    param_id              INTEGER NOT NULL,
                    new_value_text        TEXT,
                    new_value_num         REAL,
                    new_element_id        INTEGER,
                    new_element_unique_id TEXT,
                    value_mode            TEXT NOT NULL DEFAULT 'auto',
                    note                  TEXT,
                    status                TEXT NOT NULL DEFAULT 'pending',
                    error_code            TEXT,
                    error_message         TEXT
                );
                CREATE INDEX IF NOT EXISTS idx_staged_params_status ON staged_param_updates(status);
                CREATE UNIQUE INDEX IF NOT EXISTS ux_staged_params_pending
                    ON staged_param_updates(target_unique_id, param_id) WHERE status = 'pending';

                CREATE TABLE IF NOT EXISTS staged_type_changes (
                    change_id          INTEGER PRIMARY KEY AUTOINCREMENT,
                    target_unique_id   TEXT NOT NULL,
                    new_type_unique_id TEXT NOT NULL,
                    status             TEXT NOT NULL DEFAULT 'pending',
                    error_code         TEXT,
                    error_message      TEXT
                );
                CREATE UNIQUE INDEX IF NOT EXISTS ux_staged_types_pending
                    ON staged_type_changes(target_unique_id) WHERE status = 'pending';

                CREATE TABLE IF NOT EXISTS staged_deletes (
                    change_id         INTEGER PRIMARY KEY AUTOINCREMENT,
                    target_unique_id  TEXT NOT NULL,
                    status            TEXT NOT NULL DEFAULT 'pending',
                    error_code        TEXT,
                    error_message     TEXT
                );
                CREATE UNIQUE INDEX IF NOT EXISTS ux_staged_deletes_pending
                    ON staged_deletes(target_unique_id) WHERE status = 'pending';");
        }

        public static StageSqlResult StageSql(
            StageSqlRequest request, string? lastSyncedDocKey,
            Func<string, string> getModelDbPath, Func<string, string> getStagingDbPath, object syncLock)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Sql))
                return new StageSqlResult { Success = false, ErrorCode = "INVALID_SQL", ErrorMessage = "sql parameter is required." };

            string? docKey = !string.IsNullOrWhiteSpace(request.DocKey) ? request.DocKey!.Trim() : lastSyncedDocKey;
            if (string.IsNullOrWhiteSpace(docKey))
                return new StageSqlResult { Success = false, ErrorCode = "DB_NOT_SYNCED", ErrorMessage = "No synced model database found in this session. Call sync_db first." };

            string modelDbPath = getModelDbPath(docKey);
            if (!File.Exists(modelDbPath))
                return new StageSqlResult { Success = false, DocKey = docKey, ErrorCode = "DB_NOT_FOUND", ErrorMessage = $"Model database for docKey '{docKey}' does not exist. Call sync_db first." };

            string stagingDbPath = getStagingDbPath(docKey);
            var sw = Stopwatch.StartNew();

            try
            {
                lock (syncLock)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(stagingDbPath)!);

                    var connString = new SqliteConnectionStringBuilder
                    {
                        DataSource = ModelDbMetaHelpers.ToSqliteFileUri(stagingDbPath, readOnly: false),
                        Mode = SqliteOpenMode.ReadWriteCreate,
                        Pooling = false
                    }.ToString();

                    using var conn = new SqliteConnection(connString);
                    conn.Open();
                    EnsureStagingSchema(conn);

                    string modelUri = ModelDbMetaHelpers.ToSqliteFileUri(modelDbPath, readOnly: true).Replace("'", "''");
                    ModelDbMetaHelpers.ExecuteNonQuery(conn, null, $"ATTACH DATABASE '{modelUri}' AS model;");

                    int affectedRows;
                    using (var tx = conn.BeginTransaction())
                    {
                        raw.sqlite3_set_authorizer(conn.Handle, StageSqlAuthorizer, null);
                        try
                        {
                            using var cmd = conn.CreateCommand();
                            cmd.Transaction = tx;
                            cmd.CommandText = request.Sql;
                            cmd.CommandTimeout = ModelDbStore.QueryTimeoutSeconds;
                            affectedRows = cmd.ExecuteNonQuery();
                        }
                        finally
                        {
                            raw.sqlite3_set_authorizer(conn.Handle, (strdelegate_authorizer?)null, null);
                        }
                        tx.Commit();
                    }

                    StagedQueueCounts pending = ReadPendingCounts(conn, null);
                    sw.Stop();
                    return new StageSqlResult { Success = true, DocKey = docKey, AffectedRows = affectedRows, Pending = pending, DurationMs = sw.ElapsedMilliseconds };
                }
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == raw.SQLITE_AUTH || ex.Message.IndexOf("not authorized", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return new StageSqlResult
                {
                    Success = false, DocKey = docKey, ErrorCode = "STAGE_SQL_NOT_AUTHORIZED",
                    ErrorMessage = $"Operation blocked by staging authorizer (only SELECT on model.* and INSERT/UPDATE/DELETE on staged_* are permitted): {ex.Message}"
                };
            }
            catch (Exception ex)
            {
                return new StageSqlResult { Success = false, DocKey = docKey, ErrorCode = "STAGE_SQL_ERROR", ErrorMessage = ex.Message };
            }
        }

        public static bool TryBuildPendingChangesPackage(
            ApplyChangesRequest request, string? lastSyncedDocKey,
            Func<string, string> getModelDbPath, Func<string, string> getStagingDbPath, object syncLock,
            out ApplyChangesPluginRequest? pluginRequest, out string? resolvedDocKey,
            out List<StagedChangeOutcome> preRejectedOutcomes, out string? errorCode, out string? errorMessage)
        {
            pluginRequest = null;
            preRejectedOutcomes = new List<StagedChangeOutcome>();
            errorCode = null;
            errorMessage = null;

            resolvedDocKey = !string.IsNullOrWhiteSpace(request.DocKey) ? request.DocKey!.Trim() : lastSyncedDocKey;
            if (string.IsNullOrWhiteSpace(resolvedDocKey))
            {
                errorCode = "DB_NOT_SYNCED";
                errorMessage = "No synced model database found in this session. Call sync_db first.";
                return false;
            }

            string modelDbPath = getModelDbPath(resolvedDocKey);
            if (!File.Exists(modelDbPath))
            {
                errorCode = "DB_NOT_FOUND";
                errorMessage = $"Model database for docKey '{resolvedDocKey}' does not exist. Call sync_db first.";
                return false;
            }

            var pkg = new ApplyChangesPluginRequest
            {
                ActionSummary = request.ActionSummary,
                ExpectedDocKey = resolvedDocKey,
                TransactionName = request.TransactionName,
                ErrorPolicy = string.Equals(request.ErrorPolicy, "atomic", StringComparison.OrdinalIgnoreCase) ? "atomic" : "best_effort",
                DryRun = request.DryRun,
                ChunkSize = request.ChunkSize <= 0 ? 500 : Math.Min(Math.Max(request.ChunkSize, 1), 5000),
                OnlyEmpty = request.OnlyEmpty
            };

            string stagingDbPath = getStagingDbPath(resolvedDocKey);
            if (!File.Exists(stagingDbPath))
            {
                pluginRequest = pkg;
                return true;
            }

            lock (syncLock)
            {
                var connString = new SqliteConnectionStringBuilder
                {
                    DataSource = ModelDbMetaHelpers.ToSqliteFileUri(stagingDbPath, readOnly: false),
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Pooling = false
                }.ToString();

                using var conn = new SqliteConnection(connString);
                conn.Open();
                EnsureStagingSchema(conn);

                string modelUri = ModelDbMetaHelpers.ToSqliteFileUri(modelDbPath, readOnly: true).Replace("'", "''");
                ModelDbMetaHelpers.ExecuteNonQuery(conn, null, $"ATTACH DATABASE '{modelUri}' AS model;");

                var linkedOnlyUniqueIds = ReadLinkedOnlyUniqueIds(conn);
                var deletedTargets = ReadPendingDeletes(conn, linkedOnlyUniqueIds, pkg, preRejectedOutcomes);
                ReadPendingTypeChanges(conn, linkedOnlyUniqueIds, deletedTargets, pkg, preRejectedOutcomes);
                ReadPendingParamUpdates(conn, linkedOnlyUniqueIds, deletedTargets, pkg, preRejectedOutcomes);

                pluginRequest = pkg;
                return true;
            }
        }

        public static StagedQueueCounts ReadPendingCounts(SqliteConnection conn, SqliteTransaction? tx)
        {
            return new StagedQueueCounts
            {
                ParamUpdates = ReadCount(conn, tx, "SELECT COUNT(*) FROM staged_param_updates WHERE status = 'pending';"),
                TypeChanges = ReadCount(conn, tx, "SELECT COUNT(*) FROM staged_type_changes WHERE status = 'pending';"),
                Deletes = ReadCount(conn, tx, "SELECT COUNT(*) FROM staged_deletes WHERE status = 'pending';")
            };
        }

        private static int StageSqlAuthorizer(object userData, int actionCode, string param0, string param1, string dbName, string triggerName)
        {
            switch (actionCode)
            {
                case raw.SQLITE_SELECT:
                case raw.SQLITE_READ:
                case raw.SQLITE_FUNCTION:
                case raw.SQLITE_TRANSACTION:
                    return raw.SQLITE_OK;

                case raw.SQLITE_INSERT:
                case raw.SQLITE_UPDATE:
                case raw.SQLITE_DELETE:
                    return string.Equals(dbName, "main", StringComparison.OrdinalIgnoreCase) &&
                           !string.IsNullOrEmpty(param0) && AllowedStagingTables.Contains(param0)
                        ? raw.SQLITE_OK : raw.SQLITE_DENY;

                default:
                    return raw.SQLITE_DENY;
            }
        }

        private static HashSet<string> ReadLinkedOnlyUniqueIds(SqliteConnection conn)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT DISTINCT e.unique_id FROM model.elements e
                WHERE e.link_row_id > 0
                  AND NOT EXISTS (SELECT 1 FROM model.elements h WHERE h.link_row_id = 0 AND h.unique_id = e.unique_id);";
            using var r = cmd.ExecuteReader();
            while (r.Read()) if (!r.IsDBNull(0)) set.Add(r.GetString(0));
            return set;
        }

        private static HashSet<string> ReadPendingDeletes(
            SqliteConnection conn, HashSet<string> linkedOnly, ApplyChangesPluginRequest pkg, List<StagedChangeOutcome> rejected)
        {
            var deleted = new HashSet<string>(StringComparer.Ordinal);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT change_id, target_unique_id FROM staged_deletes WHERE status = 'pending' ORDER BY change_id;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                long cid = r.GetInt64(0);
                string uid = r.GetString(1);
                if (linkedOnly.Contains(uid))
                {
                    rejected.Add(new StagedChangeOutcome
                    {
                        Queue = "delete", ChangeId = cid, TargetUniqueId = uid, Status = "failed",
                        ErrorCode = "linked_element_readonly",
                        ErrorMessage = "Linked model elements (link_row_id > 0) are strictly read-only and cannot be deleted."
                    });
                    continue;
                }
                deleted.Add(uid);
                pkg.Deletes.Add(new StagedDeleteItem { ChangeId = cid, TargetUniqueId = uid });
            }
            return deleted;
        }

        private static void ReadPendingTypeChanges(
            SqliteConnection conn, HashSet<string> linkedOnly, HashSet<string> deletedTargets,
            ApplyChangesPluginRequest pkg, List<StagedChangeOutcome> rejected)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT change_id, target_unique_id, new_type_unique_id FROM staged_type_changes WHERE status = 'pending' ORDER BY change_id;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                long cid = r.GetInt64(0);
                string uid = r.GetString(1);
                if (linkedOnly.Contains(uid))
                {
                    rejected.Add(new StagedChangeOutcome
                    {
                        Queue = "type", ChangeId = cid, TargetUniqueId = uid, Status = "failed",
                        ErrorCode = "linked_element_readonly",
                        ErrorMessage = "Linked model elements (link_row_id > 0) are strictly read-only."
                    });
                    continue;
                }
                if (deletedTargets.Contains(uid))
                {
                    rejected.Add(new StagedChangeOutcome
                    {
                        Queue = "type", ChangeId = cid, TargetUniqueId = uid, Status = "skipped",
                        ErrorCode = "target_scheduled_for_delete",
                        ErrorMessage = "Skipped type change because target element is queued in staged_deletes."
                    });
                    continue;
                }
                pkg.TypeChanges.Add(new StagedTypeChangeItem { ChangeId = cid, TargetUniqueId = uid, NewTypeUniqueId = r.GetString(2) });
            }
        }

        private static void ReadPendingParamUpdates(
            SqliteConnection conn, HashSet<string> linkedOnly, HashSet<string> deletedTargets,
            ApplyChangesPluginRequest pkg, List<StagedChangeOutcome> rejected)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT s.change_id, s.target_unique_id, s.param_id, d.name, d.guid, d.built_in_param, d.storage_type, d.unit_type_id,
                       s.new_value_text, s.new_value_num, s.new_element_id, s.new_element_unique_id, s.value_mode
                FROM staged_param_updates s
                LEFT JOIN model.param_defs d ON d.param_id = s.param_id
                WHERE s.status = 'pending' ORDER BY s.change_id;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                long cid = r.GetInt64(0);
                string uid = r.GetString(1);
                long pid = r.GetInt64(2);
                if (linkedOnly.Contains(uid))
                {
                    rejected.Add(new StagedChangeOutcome
                    {
                        Queue = "param", ChangeId = cid, TargetUniqueId = uid, ParamId = pid, Status = "failed",
                        ErrorCode = "linked_element_readonly",
                        ErrorMessage = "Linked model elements (link_row_id > 0) are strictly read-only."
                    });
                    continue;
                }
                if (deletedTargets.Contains(uid))
                {
                    rejected.Add(new StagedChangeOutcome
                    {
                        Queue = "param", ChangeId = cid, TargetUniqueId = uid, ParamId = pid, Status = "skipped",
                        ErrorCode = "target_scheduled_for_delete",
                        ErrorMessage = "Skipped parameter update because target element is queued in staged_deletes."
                    });
                    continue;
                }
                pkg.ParamUpdates.Add(new StagedParamUpdateItem
                {
                    ChangeId = cid, TargetUniqueId = uid, ParamId = pid,
                    ParamName = r.IsDBNull(3) ? null : r.GetString(3),
                    ParamGuid = r.IsDBNull(4) ? null : r.GetString(4),
                    BuiltInParam = r.IsDBNull(5) ? null : r.GetString(5),
                    StorageType = r.IsDBNull(6) ? null : r.GetString(6),
                    UnitTypeId = r.IsDBNull(7) ? null : r.GetString(7),
                    NewValueText = r.IsDBNull(8) ? null : r.GetString(8),
                    NewValueNum = r.IsDBNull(9) ? (double?)null : r.GetDouble(9),
                    NewElementId = r.IsDBNull(10) ? (long?)null : r.GetInt64(10),
                    NewElementUniqueId = r.IsDBNull(11) ? null : r.GetString(11),
                    ValueMode = r.IsDBNull(12) ? "auto" : r.GetString(12)
                });
            }
        }

        private static int ReadCount(SqliteConnection conn, SqliteTransaction? tx, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            object? val = cmd.ExecuteScalar();
            return val == null || val == DBNull.Value ? 0 : Convert.ToInt32(val, CultureInfo.InvariantCulture);
        }
    }
}
