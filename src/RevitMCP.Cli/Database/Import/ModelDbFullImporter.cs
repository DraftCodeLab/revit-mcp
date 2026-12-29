using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;

namespace RevitMCP.Cli.Database
{
    internal static class ModelDbFullImporter
    {
        public static SyncDbResult Import(
            string dbPath,
            SyncDbPluginResult pluginResult,
            bool forceFull,
            bool deleteDumpFile,
            object syncLock,
            Action<string> onSynced)
        {
            var sw = Stopwatch.StartNew();
            string dbDir = Path.GetDirectoryName(dbPath)!;

            try
            {
                lock (syncLock)
                {
                    Directory.CreateDirectory(dbDir);

                    if (forceFull && File.Exists(dbPath))
                    {
                        SqliteConnection.ClearAllPools();
                        ModelDbMetaHelpers.TryDeleteFile(dbPath);
                        ModelDbMetaHelpers.TryDeleteFile(dbPath + "-wal");
                        ModelDbMetaHelpers.TryDeleteFile(dbPath + "-shm");
                    }

                    long dbRevision;
                    int importedLevels = 0, importedTypes = 0, importedElements = 0, importedLookups = 0;
                    int importedParamDefs = 0, importedParameters = 0, importedLinks = 0;
                    int importedViews = 0, importedSheets = 0, importedViewports = 0, importedScheduleInstances = 0;
                    int importedGeometries = 0, importedSpatialElements = 0, importedRelations = 0, importedWarnings = 0;
                    string syncedAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

                    var connString = new SqliteConnectionStringBuilder
                    {
                        DataSource = dbPath,
                        Mode = SqliteOpenMode.ReadWriteCreate,
                        Pooling = false
                    }.ToString();

                    using (var conn = new SqliteConnection(connString))
                    {
                        conn.Open();
                        ModelDbSchema.EnsureSchema(conn);

                        ModelDbMetaHelpers.ExecuteNonQuery(conn, null, "PRAGMA temp_store = MEMORY;");
                        ModelDbMetaHelpers.ExecuteNonQuery(conn, null, "PRAGMA cache_size = -64000;");
                        ModelDbMetaHelpers.ExecuteNonQuery(conn, null, "PRAGMA synchronous = OFF;");

                        try
                        {
                            using var tx = conn.BeginTransaction();
                            ClearAndPrepareTempTables(conn, tx);

                            var linkUidToRowId = new Dictionary<string, long>(StringComparer.Ordinal);
                            var levelKeyToRowId = new Dictionary<(long LinkRowId, string UniqueId), long>();
                            var typeKeyToRowId = new Dictionary<(long LinkRowId, string UniqueId), long>();
                            var elementKeyToRowId = new Dictionary<(long LinkRowId, string UniqueId), long>();
                            var deferredTypeLinks = new List<(long RowId, long LinkRowId, string TypeUid)>();
                            var deferredLevelLinks = new List<(long RowId, long LinkRowId, string LevelUid)>();
                            var deferredViews = new List<(long ElementRowId, long LinkRowId, ModelDbDumpRecord Rec)>();
                            var deferredViewports = new List<(long ElementRowId, long LinkRowId, ModelDbDumpRecord Rec)>();
                            var deferredScheduleInstances = new List<(long ElementRowId, long LinkRowId, ModelDbDumpRecord Rec)>();
                            var deferredRelations = new List<(long ElementRowId, long LinkRowId, ModelDbDumpRecord Rec)>();
                            var deferredWarnings = new List<ModelDbDumpRecord>();
                            var deferredAnnotationCatalog = new List<ModelDbDumpRecord>();

                            using var cmds = new PreparedFullImportCommands(conn, tx);
                            long? currentElementRowId = null;
                            long currentElementLinkRowId = 0L;

                            foreach (ModelDbDumpRecord rec in ModelDbMetaHelpers.StreamRecords(pluginResult.DumpFilePath!))
                            {
                                switch (rec.Kind)
                                {
                                    case "lnk":
                                        currentElementRowId = null;
                                        if (string.IsNullOrWhiteSpace(rec.UniqueId)) continue;
                                        linkUidToRowId[rec.UniqueId] = cmds.UpsertLink(rec);
                                        importedLinks++;
                                        break;

                                    case "lvl":
                                        currentElementRowId = null;
                                        if (string.IsNullOrWhiteSpace(rec.UniqueId)) continue;
                                        long lvlLinkRowId = ModelDbMetaHelpers.ResolveLinkRowId(rec.LinkUniqueId, linkUidToRowId);
                                        levelKeyToRowId[(lvlLinkRowId, rec.UniqueId)] = cmds.UpsertLevel(lvlLinkRowId, rec);
                                        importedLevels++;
                                        break;

                                    case "lkp":
                                        currentElementRowId = null;
                                        if (string.IsNullOrWhiteSpace(rec.UniqueId)) continue;
                                        cmds.UpsertLookup(rec);
                                        importedLookups++;
                                        break;

                                    case "el":
                                        if (string.IsNullOrWhiteSpace(rec.UniqueId)) { currentElementRowId = null; continue; }
                                        long elLinkRowId = ModelDbMetaHelpers.ResolveLinkRowId(rec.LinkUniqueId, linkUidToRowId);
                                        long elRowId = cmds.UpsertElement(
                                            elLinkRowId, rec, typeKeyToRowId, levelKeyToRowId,
                                            out bool deferType, out bool deferLevel);
                                        elementKeyToRowId[(elLinkRowId, rec.UniqueId)] = elRowId;
                                        currentElementRowId = elRowId;
                                        currentElementLinkRowId = elLinkRowId;
                                        if (rec.IsType) { typeKeyToRowId[(elLinkRowId, rec.UniqueId)] = elRowId; importedTypes++; }
                                        else
                                        {
                                            if (deferType) deferredTypeLinks.Add((elRowId, elLinkRowId, rec.TypeUniqueId!));
                                            if (deferLevel) deferredLevelLinks.Add((elRowId, elLinkRowId, rec.LevelUniqueId!));
                                            importedElements++;
                                        }
                                        break;

                                    case "pdef":
                                        if (!rec.ParamId.HasValue) continue;
                                        cmds.UpsertParamDef(rec);
                                        importedParamDefs++;
                                        break;

                                    case "p":
                                        if (!rec.ParamId.HasValue) continue;
                                        if (!ModelDbMetaHelpers.TryResolveTargetElement(rec, currentElementRowId, currentElementLinkRowId, linkUidToRowId, elementKeyToRowId, out long parRowId, out _))
                                            continue;
                                        cmds.UpsertParam(parRowId, rec);
                                        importedParameters++;
                                        break;

                                    case "vw":
                                        if (!ModelDbMetaHelpers.TryResolveTargetElement(rec, currentElementRowId, currentElementLinkRowId, linkUidToRowId, elementKeyToRowId, out long vwRowId, out long vwLid)) continue;
                                        deferredViews.Add((vwRowId, vwLid, rec));
                                        break;

                                    case "sh":
                                        if (!ModelDbMetaHelpers.TryResolveTargetElement(rec, currentElementRowId, currentElementLinkRowId, linkUidToRowId, elementKeyToRowId, out long shRowId, out _)) continue;
                                        cmds.UpsertSheet(shRowId, rec);
                                        importedSheets++;
                                        break;

                                    case "vp":
                                        if (!ModelDbMetaHelpers.TryResolveTargetElement(rec, currentElementRowId, currentElementLinkRowId, linkUidToRowId, elementKeyToRowId, out long vpRowId, out long vpLid)) continue;
                                        deferredViewports.Add((vpRowId, vpLid, rec));
                                        break;

                                    case "sci":
                                        if (!ModelDbMetaHelpers.TryResolveTargetElement(rec, currentElementRowId, currentElementLinkRowId, linkUidToRowId, elementKeyToRowId, out long sciRowId, out long sciLid)) continue;
                                        deferredScheduleInstances.Add((sciRowId, sciLid, rec));
                                        break;

                                    case "geo":
                                        if (!ModelDbMetaHelpers.TryResolveTargetElement(rec, currentElementRowId, currentElementLinkRowId, linkUidToRowId, elementKeyToRowId, out long geoRowId, out _)) continue;
                                        cmds.UpsertGeometry(geoRowId, rec);
                                        importedGeometries++;
                                        break;

                                    case "sp":
                                        if (!ModelDbMetaHelpers.TryResolveTargetElement(rec, currentElementRowId, currentElementLinkRowId, linkUidToRowId, elementKeyToRowId, out long spRowId, out _)) continue;
                                        cmds.UpsertSpatial(spRowId, rec);
                                        importedSpatialElements++;
                                        break;

                                    case "rel":
                                        if (!ModelDbMetaHelpers.TryResolveTargetElement(rec, currentElementRowId, currentElementLinkRowId, linkUidToRowId, elementKeyToRowId, out long relRowId, out long relLid)) continue;
                                        deferredRelations.Add((relRowId, relLid, rec));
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

                            importedViews = ModelDbFullImportDeferredWriter.InsertViews(conn, tx, deferredViews, elementKeyToRowId, levelKeyToRowId);
                            importedViewports = ModelDbFullImportDeferredWriter.InsertViewports(conn, tx, deferredViewports, elementKeyToRowId);
                            importedScheduleInstances = ModelDbFullImportDeferredWriter.InsertScheduleInstances(conn, tx, deferredScheduleInstances, elementKeyToRowId);
                            importedRelations = ModelDbFullImportDeferredWriter.InsertRelations(conn, tx, deferredRelations, elementKeyToRowId);

                            if (deferredWarnings.Count > 0)
                                importedWarnings = ModelDbWarningsAndCatalogWriter.InsertWarnings(conn, tx, deferredWarnings);
                            if (deferredAnnotationCatalog.Count > 0)
                                ModelDbWarningsAndCatalogWriter.ReplaceAnnotationCatalog(conn, tx, deferredAnnotationCatalog, clearExisting: false);

                            ModelDbFullImportDeferredWriter.ResolveDeferredTypeAndLevelLinks(
                                conn, tx, deferredTypeLinks, deferredLevelLinks, typeKeyToRowId, levelKeyToRowId);

                            PruneRemovedRows(conn, tx);

                            dbRevision = ModelDbMetaHelpers.ReadMetaLong(conn, tx, "db_revision") + 1;
                            WriteFullSyncMeta(conn, tx, pluginResult, syncedAtUtc, dbRevision);

                            tx.Commit();
                        }
                        finally
                        {
                            try { ModelDbMetaHelpers.ExecuteNonQuery(conn, null, "PRAGMA synchronous = NORMAL;"); }
                            catch (Exception caughtEx) { ExceptionTrace.Log("ModelDbFullImporter", caughtEx); }
                        }
                    }

                    onSynced(pluginResult.DocKey);
                    sw.Stop();

                    return new SyncDbResult
                    {
                        Success = true, SyncMode = "full", DocKey = pluginResult.DocKey,
                        DocTitle = pluginResult.DocTitle ?? string.Empty, DocPath = pluginResult.DocPath ?? string.Empty,
                        RevitVersion = pluginResult.RevitVersion ?? string.Empty,
                        IsWorkshared = pluginResult.IsWorkshared, WorksharingRole = pluginResult.WorksharingRole ?? "non_workshared",
                        ActiveViewId = pluginResult.ActiveViewId, ActiveViewName = pluginResult.ActiveViewName,
                        DbPath = dbPath, DbRevision = dbRevision, SyncedAtUtc = syncedAtUtc,
                        LevelCount = importedLevels, TypeCount = importedTypes, ElementCount = importedElements,
                        LookupCount = importedLookups, ParamDefCount = importedParamDefs, ParameterCount = importedParameters,
                        LinkCount = importedLinks, ViewCount = importedViews, SheetCount = importedSheets,
                        ViewportCount = importedViewports, ScheduleInstanceCount = importedScheduleInstances,
                        GeometryCount = importedGeometries, SpatialElementCount = importedSpatialElements,
                        RelationCount = importedRelations, WarningCount = importedWarnings,
                        ExportDurationMs = pluginResult.ExportDurationMs, ImportDurationMs = sw.ElapsedMilliseconds,
                        TotalDurationMs = pluginResult.ExportDurationMs + sw.ElapsedMilliseconds,
                        ScopeCategories = pluginResult.ScopeCategories, ActiveViewOnly = pluginResult.ActiveViewOnly,
                        IncludeParams = pluginResult.IncludeParams, ScopeParamNames = pluginResult.ScopeParamNames,
                        IncludeLinks = pluginResult.IncludeLinks, ScopeLinkNames = pluginResult.ScopeLinkNames,
                        IncludeViews = pluginResult.IncludeViews, IncludeGeometry = pluginResult.IncludeGeometry,
                        IncludeRelations = pluginResult.IncludeRelations, IncludeWarnings = pluginResult.IncludeWarnings
                    };
                }
            }
            catch (Exception ex)
            {
                return new SyncDbResult { Success = false, ErrorCode = "SYNC_DB_IMPORT_FAILED", ErrorMessage = ex.Message };
            }
            finally
            {
                if (deleteDumpFile) ModelDbMetaHelpers.TryDeleteFile(pluginResult.DumpFilePath!);
            }
        }

        private static void ClearAndPrepareTempTables(SqliteConnection conn, SqliteTransaction tx)
        {
            ModelDbMetaHelpers.ExecuteNonQuery(conn, tx, "CREATE TEMP TABLE IF NOT EXISTS _seen_links (u TEXT PRIMARY KEY); DELETE FROM _seen_links;");
            ModelDbMetaHelpers.ExecuteNonQuery(conn, tx, "CREATE TEMP TABLE IF NOT EXISTS _seen_levels (lid INTEGER NOT NULL, u TEXT NOT NULL, PRIMARY KEY(lid, u)); DELETE FROM _seen_levels;");
            ModelDbMetaHelpers.ExecuteNonQuery(conn, tx, "CREATE TEMP TABLE IF NOT EXISTS _seen_elements (lid INTEGER NOT NULL, u TEXT NOT NULL, PRIMARY KEY(lid, u)); DELETE FROM _seen_elements;");
            ModelDbMetaHelpers.ExecuteNonQuery(conn, tx, "CREATE TEMP TABLE IF NOT EXISTS _seen_param_defs (pid INTEGER PRIMARY KEY); DELETE FROM _seen_param_defs;");

            string[] clearedTables =
            {
                "parameters", "lookup_elements", "schedule_instances", "viewports", "sheets", "views",
                "geometry", "spatial_elements", "element_relations", "warning_elements", "warnings",
                "tag_types", "dimension_types", "text_note_types", "filled_region_types",
                "annotation_symbol_types", "title_block_types", "revisions", "view_family_types"
            };
            foreach (string table in clearedTables)
            {
                ModelDbMetaHelpers.ExecuteNonQuery(conn, tx, $"DELETE FROM {table};");
            }
        }

        private static void PruneRemovedRows(SqliteConnection conn, SqliteTransaction tx)
        {
            ModelDbMetaHelpers.ExecuteNonQuery(conn, tx, "DELETE FROM elements WHERE NOT EXISTS (SELECT 1 FROM _seen_elements s WHERE s.lid = elements.link_row_id AND s.u = elements.unique_id);");
            ModelDbMetaHelpers.ExecuteNonQuery(conn, tx, "DELETE FROM levels WHERE NOT EXISTS (SELECT 1 FROM _seen_levels s WHERE s.lid = levels.link_row_id AND s.u = levels.unique_id);");
            ModelDbMetaHelpers.ExecuteNonQuery(conn, tx, "DELETE FROM links WHERE unique_id NOT IN (SELECT u FROM _seen_links);");
            ModelDbMetaHelpers.ExecuteNonQuery(conn, tx, "DELETE FROM param_defs WHERE param_id NOT IN (SELECT pid FROM _seen_param_defs);");
        }

        private static void WriteFullSyncMeta(SqliteConnection conn, SqliteTransaction tx, SyncDbPluginResult pluginResult, string syncedAtUtc, long dbRevision)
        {
            ModelDbMetaHelpers.UpsertMeta(conn, tx, "doc_key", pluginResult.DocKey);
            ModelDbMetaHelpers.UpsertMeta(conn, tx, "doc_title", pluginResult.DocTitle ?? string.Empty);
            ModelDbMetaHelpers.UpsertMeta(conn, tx, "doc_path", pluginResult.DocPath ?? string.Empty);
            ModelDbMetaHelpers.UpsertMeta(conn, tx, "revit_version", pluginResult.RevitVersion ?? string.Empty);
            ModelDbMetaHelpers.UpsertMeta(conn, tx, "is_workshared", pluginResult.IsWorkshared ? "1" : "0");
            ModelDbMetaHelpers.UpsertMeta(conn, tx, "worksharing_role", pluginResult.WorksharingRole ?? "non_workshared");
            ModelDbMetaHelpers.UpsertMeta(conn, tx, "synced_at_utc", syncedAtUtc);
            ModelDbMetaHelpers.UpsertMeta(conn, tx, "db_revision", dbRevision.ToString(CultureInfo.InvariantCulture));
            if (pluginResult.ActiveViewId.HasValue)
                ModelDbMetaHelpers.UpsertMeta(conn, tx, "active_view_id", pluginResult.ActiveViewId.Value.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(pluginResult.ActiveViewName))
                ModelDbMetaHelpers.UpsertMeta(conn, tx, "active_view_name", pluginResult.ActiveViewName!);

            ModelDbMetaHelpers.UpsertMeta(conn, tx, "scope_json", JsonSerializer.Serialize(new
            {
                categories = pluginResult.ScopeCategories,
                activeViewOnly = pluginResult.ActiveViewOnly,
                includeParams = pluginResult.IncludeParams,
                paramNames = pluginResult.ScopeParamNames,
                includeLinks = pluginResult.IncludeLinks,
                linkNames = pluginResult.ScopeLinkNames,
                includeViews = pluginResult.IncludeViews,
                includeGeometry = pluginResult.IncludeGeometry,
                includeRelations = pluginResult.IncludeRelations,
                includeWarnings = pluginResult.IncludeWarnings
            }, ModelDbMetaHelpers.MetaJsonOptions));
            ModelDbMetaHelpers.WriteFreshnessMeta(conn, tx, pluginResult);
        }
    }
}
