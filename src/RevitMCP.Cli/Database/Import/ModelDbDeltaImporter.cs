using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;

namespace RevitMCP.Cli.Database
{
    internal static class ModelDbDeltaImporter
    {
        public static SyncDbKnownState? TryReadKnownState(string rootDirectory, string? targetDocKey, Func<string, string> getModelDbPath, object syncLock)
        {
            string? dbPath = !string.IsNullOrWhiteSpace(targetDocKey)
                ? getModelDbPath(targetDocKey!)
                : FindMostRecentModelDbPath(rootDirectory);

            if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
            {
                return null;
            }

            try
            {
                lock (syncLock)
                {
                    if (!File.Exists(dbPath)) return null;

                    var connString = new SqliteConnectionStringBuilder
                    {
                        DataSource = dbPath,
                        Mode = SqliteOpenMode.ReadOnly,
                        Pooling = false
                    }.ToString();

                    using var conn = new SqliteConnection(connString);
                    conn.Open();

                    var meta = ModelDbMetaHelpers.ReadAllMeta(conn);
                    if (!meta.TryGetValue("doc_key", out string? storedDocKey) || string.IsNullOrWhiteSpace(storedDocKey))
                    {
                        return null;
                    }

                    meta.TryGetValue("doc_version_guid", out string? docVerGuid);
                    meta.TryGetValue("plugin_session_id", out string? sessionId);
                    meta.TryGetValue("scope_hash", out string? scopeHash);
                    meta.TryGetValue("units_hash", out string? unitsHash);

                    int? saves = meta.TryGetValue("doc_number_of_saves", out string? savesStr) &&
                                 int.TryParse(savesStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedSaves)
                        ? parsedSaves : (int?)null;
                    long changeSeq = meta.TryGetValue("plugin_change_seq", out string? seqStr) &&
                                     long.TryParse(seqStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedSeq)
                        ? parsedSeq : 0;
                    bool isModified = meta.TryGetValue("doc_is_modified", out string? modStr) && modStr == "1";

                    return new SyncDbKnownState
                    {
                        DocKey = storedDocKey,
                        DocVersionGuid = docVerGuid,
                        DocNumberOfSaves = saves,
                        DocIsModified = isModified,
                        PluginSessionId = sessionId,
                        PluginChangeSeq = changeSeq,
                        ScopeHash = scopeHash,
                        UnitsHash = unitsHash
                    };
                }
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("ModelDbDeltaImporter", caughtEx);
                return null;
            }
        }

        public static SyncDbResult BuildUpToDateResult(string dbPath, SyncDbPluginResult pluginResult, object syncLock, Action<string> onSynced)
        {
            var sw = Stopwatch.StartNew();

            lock (syncLock)
            {
                if (!File.Exists(dbPath))
                {
                    return new SyncDbResult
                    {
                        Success = false,
                        ErrorCode = "MODEL_DB_NOT_FOUND",
                        ErrorMessage = $"Local model database not found at {dbPath}. Re-run sync_db with forceFull=true."
                    };
                }

                var connString = new SqliteConnectionStringBuilder
                {
                    DataSource = dbPath,
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false
                }.ToString();

                using var conn = new SqliteConnection(connString);
                conn.Open();

                var meta = ModelDbMetaHelpers.ReadAllMeta(conn);
                bool metaNeedsRefresh =
                    (!string.IsNullOrEmpty(pluginResult.DocVersionGuid) &&
                     (!meta.TryGetValue("doc_version_guid", out string? oldVer) || !string.Equals(oldVer, pluginResult.DocVersionGuid, StringComparison.Ordinal))) ||
                    (pluginResult.DocNumberOfSaves.HasValue &&
                     (!meta.TryGetValue("doc_number_of_saves", out string? oldSaves) || oldSaves != pluginResult.DocNumberOfSaves.Value.ToString(CultureInfo.InvariantCulture))) ||
                    (!meta.TryGetValue("doc_is_modified", out string? oldMod) || oldMod != (pluginResult.DocIsModified ? "1" : "0"));

                if (metaNeedsRefresh)
                {
                    using var tx = conn.BeginTransaction();
                    ModelDbMetaHelpers.WriteFreshnessMeta(conn, tx, pluginResult);
                    tx.Commit();
                }

                long dbRevision = meta.TryGetValue("db_revision", out string? revStr) &&
                                  long.TryParse(revStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long rev)
                    ? rev : 0;
                string syncedAtUtc = meta.TryGetValue("synced_at_utc", out string? ts) ? ts : string.Empty;

                var counts = ModelDbMetaHelpers.ReadTableCounts(conn);
                onSynced(pluginResult.DocKey);
                sw.Stop();

                return BuildResult(pluginResult, "up_to_date", dbPath, dbRevision, syncedAtUtc, counts, sw.ElapsedMilliseconds, 0, 0);
            }
        }

        public static SyncDbResult ImportDeltaDump(string dbPath, SyncDbPluginResult pluginResult, bool deleteDumpFile, object syncLock, Action<string> onSynced)
        {
            var sw = Stopwatch.StartNew();

            try
            {
                lock (syncLock)
                {
                    long dbRevision;
                    int deltaUpdatedElements = 0;
                    int deltaDeletedElements = 0;
                    string syncedAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

                    var connString = new SqliteConnectionStringBuilder
                    {
                        DataSource = dbPath,
                        Mode = SqliteOpenMode.ReadWrite,
                        Pooling = false
                    }.ToString();

                    ModelDbTableCounts counts;
                    using (var conn = new SqliteConnection(connString))
                    {
                        conn.Open();
                        ModelDbSchema.EnsureSchema(conn);

                        using var tx = conn.BeginTransaction();

                        if (pluginResult.DeletedElementIds != null && pluginResult.DeletedElementIds.Count > 0)
                        {
                            using var delCmd = conn.CreateCommand();
                            delCmd.Transaction = tx;
                            delCmd.CommandText = "DELETE FROM elements WHERE link_row_id = 0 AND element_id = $eid;";
                            var pDelEid = delCmd.Parameters.Add("$eid", SqliteType.Integer);
                            delCmd.Prepare();

                            foreach (long eid in pluginResult.DeletedElementIds)
                            {
                                pDelEid.Value = eid;
                                deltaDeletedElements += delCmd.ExecuteNonQuery();
                            }
                        }

                        ModelDbMetaHelpers.ExecuteNonQuery(conn, tx, "CREATE TEMP TABLE IF NOT EXISTS _seen_levels_delta (u TEXT PRIMARY KEY); DELETE FROM _seen_levels_delta;");
                        ModelDbMetaHelpers.ExecuteNonQuery(conn, tx, "DELETE FROM lookup_elements;");

                        var levelUidToRowId = new Dictionary<string, long>(StringComparer.Ordinal);
                        var elementUidToRowId = new Dictionary<string, long>(StringComparer.Ordinal);
                        var deferredTypeLinks = new List<(long RowId, string TypeUid)>();
                        var deferredLevelLinks = new List<(long RowId, string LevelUid)>();
                        var deferredRelations = new List<(long ElementRowId, ModelDbDumpRecord Rec)>();
                        var deferredWarnings = new List<ModelDbDumpRecord>();
                        var deferredAnnotationCatalog = new List<ModelDbDumpRecord>();

                        using var cmds = new PreparedFullImportCommands(conn, tx, trackSeen: false);
                        using var markLvlSeenCmd = conn.CreateCommand();
                        markLvlSeenCmd.Transaction = tx;
                        markLvlSeenCmd.CommandText = "INSERT OR IGNORE INTO _seen_levels_delta (u) VALUES ($u);";
                        var pSeenLvlU = markLvlSeenCmd.Parameters.Add("$u", SqliteType.Text);
                        markLvlSeenCmd.Prepare();

                        using var clearElChildrenCmd = conn.CreateCommand();
                        clearElChildrenCmd.Transaction = tx;
                        clearElChildrenCmd.CommandText = @"
                            DELETE FROM parameters WHERE element_row_id = $erid;
                            DELETE FROM geometry WHERE element_row_id = $erid;
                            DELETE FROM spatial_elements WHERE element_row_id = $erid;
                            DELETE FROM element_relations WHERE element_row_id = $erid;";
                        var pClearErid = clearElChildrenCmd.Parameters.Add("$erid", SqliteType.Integer);
                        clearElChildrenCmd.Prepare();

                        using var lookupElRowCmd = conn.CreateCommand();
                        lookupElRowCmd.Transaction = tx;
                        lookupElRowCmd.CommandText = "SELECT row_id FROM elements WHERE link_row_id = 0 AND unique_id = $u;";
                        var pFindElU = lookupElRowCmd.Parameters.Add("$u", SqliteType.Text);
                        lookupElRowCmd.Prepare();

                        // Also seed cache for host elements referenced inside delta
                        var emptyTypes = new Dictionary<(long LinkRowId, string UniqueId), long>();
                        var hostLevelCache = new Dictionary<(long LinkRowId, string UniqueId), long>();
                        long currentElementRowId = 0;

                        if (!string.IsNullOrWhiteSpace(pluginResult.DumpFilePath) && File.Exists(pluginResult.DumpFilePath))
                        {
                            foreach (ModelDbDumpRecord rec in ModelDbMetaHelpers.StreamRecords(pluginResult.DumpFilePath!))
                            {
                                switch (rec.Kind)
                                {
                                    case "lvl":
                                        if (string.IsNullOrEmpty(rec.UniqueId)) continue;
                                        long lvlRowId = cmds.UpsertLevel(0L, rec);
                                        levelUidToRowId[rec.UniqueId!] = lvlRowId;
                                        hostLevelCache[(0L, rec.UniqueId!)] = lvlRowId;
                                        pSeenLvlU.Value = rec.UniqueId!;
                                        markLvlSeenCmd.ExecuteNonQuery();
                                        break;

                                    case "lkp":
                                        if (string.IsNullOrEmpty(rec.UniqueId)) continue;
                                        cmds.UpsertLookup(rec);
                                        break;

                                    case "el":
                                        if (string.IsNullOrEmpty(rec.UniqueId)) continue;
                                        long rowId = cmds.UpsertElement(0L, rec, emptyTypes, hostLevelCache, out bool deferType, out bool deferLevel);
                                        elementUidToRowId[rec.UniqueId!] = rowId;
                                        if (rec.IsType) emptyTypes[(0L, rec.UniqueId!)] = rowId;
                                        currentElementRowId = rowId;

                                        pClearErid.Value = rowId;
                                        clearElChildrenCmd.ExecuteNonQuery();

                                        if (deferType) deferredTypeLinks.Add((rowId, rec.TypeUniqueId!));
                                        if (deferLevel) deferredLevelLinks.Add((rowId, rec.LevelUniqueId!));
                                        deltaUpdatedElements++;
                                        break;

                                    case "pdef":
                                        if (!rec.ParamId.HasValue) continue;
                                        cmds.UpsertParamDef(rec);
                                        break;

                                    case "p":
                                        if (!rec.ParamId.HasValue) continue;
                                        long pTarget = currentElementRowId;
                                        if (!string.IsNullOrEmpty(rec.UniqueId) && !ModelDbMetaHelpers.TryResolveHostElementRowId(rec.UniqueId!, elementUidToRowId, lookupElRowCmd, pFindElU, out pTarget))
                                            continue;
                                        if (pTarget > 0) cmds.UpsertParam(pTarget, rec);
                                        break;

                                    case "geo":
                                        long gTarget = currentElementRowId;
                                        if (!string.IsNullOrEmpty(rec.UniqueId) && !ModelDbMetaHelpers.TryResolveHostElementRowId(rec.UniqueId!, elementUidToRowId, lookupElRowCmd, pFindElU, out gTarget))
                                            continue;
                                        if (gTarget > 0) cmds.UpsertGeometry(gTarget, rec);
                                        break;

                                    case "sp":
                                        long sTarget = currentElementRowId;
                                        if (!string.IsNullOrEmpty(rec.UniqueId) && !ModelDbMetaHelpers.TryResolveHostElementRowId(rec.UniqueId!, elementUidToRowId, lookupElRowCmd, pFindElU, out sTarget))
                                            continue;
                                        if (sTarget > 0) cmds.UpsertSpatial(sTarget, rec);
                                        break;

                                    case "rel":
                                        long rTarget = currentElementRowId;
                                        if (!string.IsNullOrEmpty(rec.UniqueId) && !ModelDbMetaHelpers.TryResolveHostElementRowId(rec.UniqueId!, elementUidToRowId, lookupElRowCmd, pFindElU, out rTarget))
                                            continue;
                                        if (rTarget > 0) deferredRelations.Add((rTarget, rec));
                                        break;

                                    case "warn":
                                        deferredWarnings.Add(rec);
                                        break;

                                    case "at_tag":
                                    case "at_dim":
                                    case "at_txt":
                                    case "at_fr":
                                    case "at_sym":
                                    case "at_tb":
                                    case "at_rev":
                                    case "at_vft":
                                        deferredAnnotationCatalog.Add(rec);
                                        break;
                                }
                            }
                        }

                        FlushDeferredRelations(conn, tx, deferredRelations, elementUidToRowId, lookupElRowCmd, pFindElU);

                        if (pluginResult.IncludeWarnings)
                        {
                            ModelDbMetaHelpers.ExecuteNonQuery(conn, tx, "DELETE FROM warning_elements;");
                            ModelDbMetaHelpers.ExecuteNonQuery(conn, tx, "DELETE FROM warnings;");
                            if (deferredWarnings.Count > 0)
                                ModelDbWarningsAndCatalogWriter.InsertWarnings(conn, tx, deferredWarnings);
                        }

                        if (deferredAnnotationCatalog.Count > 0)
                            ModelDbWarningsAndCatalogWriter.ReplaceAnnotationCatalog(conn, tx, deferredAnnotationCatalog, clearExisting: true);

                        ResolveDeferredLinks(conn, tx, deferredTypeLinks, deferredLevelLinks, elementUidToRowId, levelUidToRowId, lookupElRowCmd, pFindElU);

                        ModelDbMetaHelpers.ExecuteNonQuery(conn, tx, "DELETE FROM levels WHERE link_row_id = 0 AND unique_id NOT IN (SELECT u FROM _seen_levels_delta);");

                        dbRevision = ModelDbMetaHelpers.ReadMetaLong(conn, tx, "db_revision") + 1;
                        ModelDbMetaHelpers.UpsertMeta(conn, tx, "synced_at_utc", syncedAtUtc);
                        ModelDbMetaHelpers.UpsertMeta(conn, tx, "db_revision", dbRevision.ToString(CultureInfo.InvariantCulture));
                        if (pluginResult.ActiveViewId.HasValue)
                            ModelDbMetaHelpers.UpsertMeta(conn, tx, "active_view_id", pluginResult.ActiveViewId.Value.ToString(CultureInfo.InvariantCulture));
                        if (!string.IsNullOrEmpty(pluginResult.ActiveViewName))
                            ModelDbMetaHelpers.UpsertMeta(conn, tx, "active_view_name", pluginResult.ActiveViewName!);
                        ModelDbMetaHelpers.WriteFreshnessMeta(conn, tx, pluginResult);

                        tx.Commit();
                        counts = ModelDbMetaHelpers.ReadTableCounts(conn);
                    }

                    onSynced(pluginResult.DocKey);
                    sw.Stop();
                    return BuildResult(pluginResult, "delta", dbPath, dbRevision, syncedAtUtc, counts, sw.ElapsedMilliseconds, deltaUpdatedElements, deltaDeletedElements);
                }
            }
            catch (Exception ex)
            {
                return new SyncDbResult { Success = false, ErrorCode = "SYNC_DB_DELTA_IMPORT_FAILED", ErrorMessage = ex.Message };
            }
            finally
            {
                if (deleteDumpFile && !string.IsNullOrWhiteSpace(pluginResult.DumpFilePath))
                    ModelDbMetaHelpers.TryDeleteFile(pluginResult.DumpFilePath!);
            }
        }

        private static void FlushDeferredRelations(
            SqliteConnection conn, SqliteTransaction tx, List<(long ElementRowId, ModelDbDumpRecord Rec)> deferredRelations,
            Dictionary<string, long> cache, SqliteCommand lookupCmd, SqliteParameter pUid)
        {
            if (deferredRelations.Count == 0) return;

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT OR REPLACE INTO element_relations (
                    element_row_id, host_row_id, super_component_row_id,
                    group_row_id, assembly_row_id, room_row_id, from_room_row_id, to_room_row_id)
                VALUES ($erid, $h, $scp, $grp, $asm, $rm, $frm, $trm);";
            var pErid = cmd.Parameters.Add("$erid", SqliteType.Integer);
            var pH = cmd.Parameters.Add("$h", SqliteType.Integer);
            var pScp = cmd.Parameters.Add("$scp", SqliteType.Integer);
            var pGrp = cmd.Parameters.Add("$grp", SqliteType.Integer);
            var pAsm = cmd.Parameters.Add("$asm", SqliteType.Integer);
            var pRm = cmd.Parameters.Add("$rm", SqliteType.Integer);
            var pFrm = cmd.Parameters.Add("$frm", SqliteType.Integer);
            var pTrm = cmd.Parameters.Add("$trm", SqliteType.Integer);
            cmd.Prepare();

            foreach (var (erid, rec) in deferredRelations)
            {
                object hVal = ModelDbMetaHelpers.ResolveOptionalHostRowId(rec.HostUniqueId, cache, lookupCmd, pUid);
                object scpVal = ModelDbMetaHelpers.ResolveOptionalHostRowId(rec.SuperComponentUniqueId, cache, lookupCmd, pUid);
                object grpVal = ModelDbMetaHelpers.ResolveOptionalHostRowId(rec.GroupUniqueId, cache, lookupCmd, pUid);
                object asmVal = ModelDbMetaHelpers.ResolveOptionalHostRowId(rec.AssemblyUniqueId, cache, lookupCmd, pUid);
                object rmVal = ModelDbMetaHelpers.ResolveOptionalHostRowId(rec.RoomUniqueId, cache, lookupCmd, pUid);
                object frmVal = ModelDbMetaHelpers.ResolveOptionalHostRowId(rec.FromRoomUniqueId, cache, lookupCmd, pUid);
                object trmVal = ModelDbMetaHelpers.ResolveOptionalHostRowId(rec.ToRoomUniqueId, cache, lookupCmd, pUid);

                if (hVal == DBNull.Value && scpVal == DBNull.Value && grpVal == DBNull.Value &&
                    asmVal == DBNull.Value && rmVal == DBNull.Value && frmVal == DBNull.Value && trmVal == DBNull.Value)
                    continue;

                pErid.Value = erid; pH.Value = hVal; pScp.Value = scpVal; pGrp.Value = grpVal;
                pAsm.Value = asmVal; pRm.Value = rmVal; pFrm.Value = frmVal; pTrm.Value = trmVal;
                cmd.ExecuteNonQuery();
            }
        }

        private static void ResolveDeferredLinks(
            SqliteConnection conn, SqliteTransaction tx,
            List<(long RowId, string TypeUid)> deferredTypeLinks, List<(long RowId, string LevelUid)> deferredLevelLinks,
            Dictionary<string, long> elementCache, Dictionary<string, long> levelUidToRowId,
            SqliteCommand lookupCmd, SqliteParameter pUid)
        {
            if (deferredTypeLinks.Count > 0)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE elements SET type_row_id = $tr WHERE row_id = $rid;";
                var pTr = cmd.Parameters.Add("$tr", SqliteType.Integer);
                var pRid = cmd.Parameters.Add("$rid", SqliteType.Integer);
                cmd.Prepare();
                foreach (var (rowId, typeUid) in deferredTypeLinks)
                {
                    if (ModelDbMetaHelpers.TryResolveHostElementRowId(typeUid, elementCache, lookupCmd, pUid, out long tr))
                    {
                        pTr.Value = tr; pRid.Value = rowId; cmd.ExecuteNonQuery();
                    }
                }
            }

            if (deferredLevelLinks.Count > 0)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE elements SET level_row_id = $lr WHERE row_id = $rid;";
                var pLr = cmd.Parameters.Add("$lr", SqliteType.Integer);
                var pRid = cmd.Parameters.Add("$rid", SqliteType.Integer);
                cmd.Prepare();
                foreach (var (rowId, levelUid) in deferredLevelLinks)
                {
                    if (levelUidToRowId.TryGetValue(levelUid, out long lr))
                    {
                        pLr.Value = lr; pRid.Value = rowId; cmd.ExecuteNonQuery();
                    }
                }
            }
        }

        private static string? FindMostRecentModelDbPath(string rootDirectory)
        {
            try
            {
                if (!Directory.Exists(rootDirectory)) return null;
                string? newest = null;
                DateTime newestUtc = DateTime.MinValue;
                foreach (string dir in Directory.GetDirectories(rootDirectory))
                {
                    string candidate = Path.Combine(dir, "model.db");
                    if (!File.Exists(candidate)) continue;
                    DateTime mtime = File.GetLastWriteTimeUtc(candidate);
                    if (mtime > newestUtc) { newestUtc = mtime; newest = candidate; }
                }
                return newest;
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("ModelDbDeltaImporter", caughtEx);
                return null;
            }
        }

        private static SyncDbResult BuildResult(
            SyncDbPluginResult pluginResult, string syncMode, string dbPath, long dbRevision, string syncedAtUtc,
            ModelDbTableCounts counts, long importMs, int deltaUpdated, int deltaDeleted)
        {
            return new SyncDbResult
            {
                Success = true, SyncMode = syncMode, DeltaUpdatedElements = deltaUpdated, DeltaDeletedElements = deltaDeleted,
                DocKey = pluginResult.DocKey, DocTitle = pluginResult.DocTitle ?? string.Empty, DocPath = pluginResult.DocPath ?? string.Empty,
                RevitVersion = pluginResult.RevitVersion ?? string.Empty, IsWorkshared = pluginResult.IsWorkshared,
                WorksharingRole = pluginResult.WorksharingRole ?? "non_workshared",
                ActiveViewId = pluginResult.ActiveViewId, ActiveViewName = pluginResult.ActiveViewName,
                DbPath = dbPath, DbRevision = dbRevision, SyncedAtUtc = syncedAtUtc,
                LevelCount = counts.Levels, TypeCount = counts.Types, ElementCount = counts.Elements,
                LookupCount = counts.Lookups, ParamDefCount = counts.ParamDefs, ParameterCount = counts.Parameters,
                LinkCount = counts.Links, ViewCount = counts.Views, SheetCount = counts.Sheets,
                ViewportCount = counts.Viewports, ScheduleInstanceCount = counts.ScheduleInstances,
                GeometryCount = counts.Geometries, SpatialElementCount = counts.SpatialElements,
                RelationCount = counts.Relations, WarningCount = counts.Warnings,
                ExportDurationMs = pluginResult.ExportDurationMs, ImportDurationMs = importMs,
                TotalDurationMs = pluginResult.ExportDurationMs + importMs,
                ScopeCategories = pluginResult.ScopeCategories, ActiveViewOnly = pluginResult.ActiveViewOnly,
                IncludeParams = pluginResult.IncludeParams, ScopeParamNames = pluginResult.ScopeParamNames,
                IncludeLinks = pluginResult.IncludeLinks, ScopeLinkNames = pluginResult.ScopeLinkNames,
                IncludeViews = pluginResult.IncludeViews, IncludeGeometry = pluginResult.IncludeGeometry,
                IncludeRelations = pluginResult.IncludeRelations, IncludeWarnings = pluginResult.IncludeWarnings
            };
        }
    }
}
