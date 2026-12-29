using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Core;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;

namespace RevitMCP.Plugin.Commands
{
    public class SyncDbHandler
    {
        private static readonly JsonSerializerOptions DumpJsonOptions = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public SyncDbPluginResult Execute(Document doc, SyncDbRequest request, Action<double?, string?>? reportProgress = null)
        {
            if (doc == null)
            {
                return new SyncDbPluginResult { Success = false, ErrorCode = "NO_ACTIVE_DOCUMENT", ErrorMessage = "No active document open in Revit." };
            }

            request ??= new SyncDbRequest();
            var sw = Stopwatch.StartNew();

            string docKey = DocumentKeyResolver.Resolve(doc);
            string dumpDir = McpStorageContext.DbDumpsDirectory;
            Directory.CreateDirectory(dumpDir);
            string dumpFilePath = Path.Combine(dumpDir, $"sync_{Guid.NewGuid():N}.ndjson");

            View? activeView = doc.ActiveView;
            long? activeViewId = activeView != null ? activeView.Id.ToLongId() : (long?)null;
            string? activeViewName = activeView?.Name;

            var scopeCategories = new List<string>();
            List<string>? scopeParamNames = NormalizeDistinctList(request.ParamNames);
            List<string>? scopeLinkNames = NormalizeDistinctList(request.LinkNames);
            bool exportLinks = request.IncludeLinks || (scopeLinkNames != null && scopeLinkNames.Count > 0);

            string? docVersionGuid = null;
            int? docNumberOfSaves = null;
            bool docIsModified = false;
            try
            {
                DocumentVersion dv = Document.GetDocumentVersion(doc);
                if (dv != null && dv.IsValidObject)
                {
                    docVersionGuid = dv.VersionGUID.ToString("D");
                    docNumberOfSaves = dv.NumberOfSaves;
                }
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbHandler", caughtEx); }
            try { docIsModified = doc.IsModified; } catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbHandler", caughtEx); }

            string scopeHash = SyncDbDeltaExporter.ComputeScopeHash(
                request.Categories,
                request.ActiveViewOnly,
                request.ActiveViewOnly ? activeViewId : null,
                request.IncludeParams,
                scopeParamNames,
                exportLinks,
                scopeLinkNames,
                request.IncludeViews,
                request.IncludeGeometry,
                request.IncludeRelations,
                request.IncludeWarnings);

            Units hostUnits = doc.GetUnits();
            string unitsHash = SyncDbDeltaExporter.ComputeUnitsHash(hostUnits);
            string pluginSessionId = DocumentChangeTracker.PluginSessionId;
            DocumentChangeTracker.DocChangeSnapshot changeSnap = DocumentChangeTracker.GetSnapshot(docKey);

            // Stage 4 Level 1 (up_to_date) & Level 2 (delta) decision
            SyncDbKnownState? known = !request.ForceFull ? request.KnownState : null;
            if (known != null &&
                string.Equals(known.DocKey, docKey, StringComparison.Ordinal) &&
                string.Equals(known.ScopeHash, scopeHash, StringComparison.Ordinal) &&
                string.Equals(known.UnitsHash, unitsHash, StringComparison.Ordinal) &&
                !string.IsNullOrEmpty(docVersionGuid))
            {
                bool sameSession = string.Equals(known.PluginSessionId, pluginSessionId, StringComparison.Ordinal);
                bool versionMatches = string.Equals(known.DocVersionGuid, docVersionGuid, StringComparison.Ordinal) &&
                                      known.DocNumberOfSaves == docNumberOfSaves;
#if REVIT_2019 || REVIT_2020
                bool sameSessionTrusted = sameSession &&
                                          !changeSnap.RequiresFullSync &&
                                          (versionMatches || string.Equals(docVersionGuid, changeSnap.LastLocalSaveVersionGuid, StringComparison.Ordinal));
#else
                bool sameSessionTrusted = sameSession && !changeSnap.RequiresFullSync;
#endif
                if (versionMatches || sameSessionTrusted)
                {
                    bool isUpToDate =
                        (sameSession && known.PluginChangeSeq == changeSnap.ChangeSeq && !changeSnap.RequiresFullSync) ||
                        (!sameSession && versionMatches && !docIsModified && !known.DocIsModified && !changeSnap.RequiresFullSync &&
                         changeSnap.DirtyIds.Count == 0 && changeSnap.DeletedIds.Count == 0);

                    if (isUpToDate)
                    {
                        sw.Stop();
                        DocumentChangeTracker.AcknowledgeSynced(docKey, changeSnap.ChangeSeq, docVersionGuid);
                        return BuildResultMetadata(
                            doc, "up_to_date", docKey, activeViewId, activeViewName, request,
                            request.Categories != null && request.Categories.Count > 0 ? request.Categories : null,
                            scopeParamNames, exportLinks, scopeLinkNames,
                            docVersionGuid, docNumberOfSaves, docIsModified, pluginSessionId, changeSnap.ChangeSeq,
                            scopeHash, unitsHash, sw.ElapsedMilliseconds);
                    }

                    if (sameSession &&
                        !changeSnap.RequiresFullSync &&
                        !exportLinks &&
                        !request.ActiveViewOnly &&
                        !request.IncludeViews &&
                        (changeSnap.DirtyIds.Count > 0 || changeSnap.DeletedIds.Count > 0))
                    {
                        SyncDbPluginResult? deltaResult = SyncDbDeltaExporter.TryExecuteDelta(
                            doc, request, docKey, dumpFilePath, activeViewId, activeViewName,
                            scopeParamNames, changeSnap, docVersionGuid, docNumberOfSaves, docIsModified,
                            pluginSessionId, scopeHash, unitsHash, DumpJsonOptions, sw);
                        if (deltaResult != null) return deltaResult;
                    }
                }
            }

            try
            {
                var levelIdToUniqueId = new Dictionary<long, string>();
                var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
                foreach (var lvl in levels) levelIdToUniqueId[lvl.Id.ToLongId()] = lvl.UniqueId;

                var worksetNames = new Dictionary<int, string>();
                var worksetLookups = new List<(string UniqueId, long Id, string Name)>();
                if (doc.IsWorkshared)
                {
                    try
                    {
                        foreach (Workset ws in new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset))
                        {
                            string wsName = ws.Name ?? string.Empty;
                            worksetNames[ws.Id.IntegerValue] = wsName;
                            worksetLookups.Add((ws.UniqueId.ToString("D"), ws.Id.IntegerValue, wsName));
                        }
                    }
                    catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbHandler", caughtEx); }
                }

                var requestedCategoryIds = SyncDbElementExporter.ResolveCategoryFilter(doc, request.Categories, scopeCategories);
                if (request.Categories != null && request.Categories.Count > 0 && requestedCategoryIds.Count == 0)
                {
                    return new SyncDbPluginResult
                    {
                        Success = false,
                        ErrorCode = "INVALID_CATEGORIES",
                        ErrorMessage = "None of the specified categories matched any category in the active document."
                    };
                }

                reportProgress?.Invoke(0.05, null);

                var (instances, exportedTypes) = SyncDbElementExporter.CollectInstancesAndTypes(doc, activeView, request.ActiveViewOnly, requestedCategoryIds);
                var selectedLinks = SyncDbElementExporter.CollectSelectedLinks(doc, exportLinks, scopeLinkNames);
                ParamExportContext? paramCtx = request.IncludeParams ? new ParamExportContext(scopeParamNames) : null;
                Phase? hostLastPhase = SyncDbElementExporter.GetLastPhase(doc);
                var exportedHostElementIds = new HashSet<long>();

                int levelCount = 0, typeCount = 0, elementCount = 0, lookupCount = 0, linkCount = 0;
                int viewCount = 0, sheetCount = 0, viewportCount = 0, scheduleInstanceCount = 0;
                int geometryCount = 0, spatialElementCount = 0, relationCount = 0, warningCount = 0;

                using (var fs = new FileStream(dumpFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 65536))
                {
                    foreach (var lnk in selectedLinks)
                    {
                        writer.WriteLine(JsonSerializer.Serialize(new ModelDbDumpRecord
                        {
                            Kind = "lnk", UniqueId = lnk.Instance.UniqueId, ElementId = lnk.Instance.Id.ToLongId(),
                            Name = lnk.Instance.Name ?? string.Empty, DocTitle = lnk.DocTitle, DocPath = lnk.DocPath,
                            IsLoaded = lnk.LinkDoc != null
                        }, DumpJsonOptions));
                        linkCount++;
                    }

                    SyncDbElementExporter.EmitLevels(levels, linkUniqueId: null, writer, DumpJsonOptions, ref levelCount);
                    SyncDbElementExporter.EmitLookups(doc, worksetLookups, writer, DumpJsonOptions, ref lookupCount);

                    foreach (var kvp in exportedTypes)
                    {
                        ElementType et = kvp.Value;
                        writer.WriteLine(JsonSerializer.Serialize(new ModelDbDumpRecord
                        {
                            Kind = "el", UniqueId = et.UniqueId, ElementId = kvp.Key, IsType = true,
                            Category = et.Category?.Name ?? string.Empty, CategoryId = et.Category?.Id.ToLongId() ?? 0,
                            FamilyName = SyncDbElementExporter.SafeGetFamilyName(et), TypeName = et.Name
                        }, DumpJsonOptions));
                        typeCount++;

                        if (paramCtx != null)
                        {
                            SyncDbParameterExporter.ExportElementParameters(et, hostUnits, linkOrdinal: 0, writer, DumpJsonOptions, paramCtx);
                        }
                    }

                    int totalInstances = instances.Count;
                    int processedInstances = 0;
                    reportProgress?.Invoke(0.15, totalInstances > 0 ? $"0 / {totalInstances}" : null);
                    foreach (Element elem in instances)
                    {
                        exportedHostElementIds.Add(elem.Id.ToLongId());
                        SyncDbElementExporter.EmitInstanceRecord(
                            doc, elem, linkUniqueId: null, linkOrdinal: 0, docUnits: hostUnits, lastPhase: hostLastPhase,
                            exportedTypes: exportedTypes, levelIdToUniqueId: levelIdToUniqueId, worksetNames: worksetNames,
                            paramCtx: paramCtx, includeGeometry: request.IncludeGeometry, includeRelations: request.IncludeRelations,
                            writer: writer, jsonOptions: DumpJsonOptions,
                            ref elementCount, ref geometryCount, ref spatialElementCount, ref relationCount);
                        processedInstances++;
                        if (reportProgress != null && (processedInstances % 200 == 0 || processedInstances == totalInstances))
                        {
                            double p = totalInstances > 0 ? 0.15 + 0.75 * ((double)processedInstances / totalInstances) : 0.90;
                            reportProgress(p, $"{processedInstances} / {totalInstances}");
                        }
                    }

                    if (request.IncludeViews)
                    {
                        SyncDbDocumentEntitiesExporter.ExportDocumentation(
                            doc, hostUnits, exportedTypes, exportedHostElementIds, levelIdToUniqueId, worksetNames,
                            paramCtx, writer, DumpJsonOptions,
                            ref typeCount, ref elementCount, ref viewCount, ref sheetCount, ref viewportCount, ref scheduleInstanceCount);
                    }

                    int linkOrdinal = 0;
                    foreach (var lnk in selectedLinks)
                    {
                        if (lnk.LinkDoc == null) continue;
                        SyncDbElementExporter.ExportLinkedDocument(
                            lnk.LinkDoc, lnk.Instance.UniqueId, ++linkOrdinal, request.Categories, paramCtx,
                            request.IncludeGeometry, request.IncludeRelations, writer, DumpJsonOptions,
                            ref levelCount, ref typeCount, ref elementCount, ref geometryCount, ref spatialElementCount, ref relationCount);
                    }

                    if (request.IncludeWarnings)
                    {
                        SyncDbDocumentEntitiesExporter.EmitWarnings(doc, writer, DumpJsonOptions, ref warningCount);
                    }

                    AnnotationCatalogExporter.Emit(doc, writer, DumpJsonOptions);
                }

                sw.Stop();
                DocumentChangeTracker.AcknowledgeSynced(docKey, changeSnap.ChangeSeq, docVersionGuid);

                SyncDbPluginResult res = BuildResultMetadata(
                    doc, "full", docKey, activeViewId, activeViewName, request,
                    scopeCategories.Count > 0 ? scopeCategories : null,
                    scopeParamNames, exportLinks, scopeLinkNames,
                    docVersionGuid, docNumberOfSaves, docIsModified, pluginSessionId, changeSnap.ChangeSeq,
                    scopeHash, unitsHash, sw.ElapsedMilliseconds);
                res.DumpFilePath = dumpFilePath;
                res.LevelCount = levelCount;
                res.TypeCount = typeCount;
                res.ElementCount = elementCount;
                res.LookupCount = lookupCount;
                res.ParamDefCount = paramCtx?.ParamDefCount ?? 0;
                res.ParameterCount = paramCtx?.ParameterCount ?? 0;
                res.LinkCount = linkCount;
                res.ViewCount = viewCount;
                res.SheetCount = sheetCount;
                res.ViewportCount = viewportCount;
                res.ScheduleInstanceCount = scheduleInstanceCount;
                res.GeometryCount = geometryCount;
                res.SpatialElementCount = spatialElementCount;
                res.RelationCount = relationCount;
                res.WarningCount = warningCount;
                return res;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(dumpFilePath)) File.Delete(dumpFilePath); }
                catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbHandler", caughtEx); }

                return new SyncDbPluginResult { Success = false, ErrorCode = "SYNC_DB_EXPORT_FAILED", ErrorMessage = ex.Message };
            }
        }

        private static List<string>? NormalizeDistinctList(List<string>? raw)
        {
            if (raw == null || raw.Count == 0) return null;
            List<string> list = raw.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return list.Count > 0 ? list : null;
        }

        private static SyncDbPluginResult BuildResultMetadata(
            Document doc, string syncMode, string docKey, long? activeViewId, string? activeViewName, SyncDbRequest request,
            List<string>? scopeCategories, List<string>? scopeParamNames, bool exportLinks, List<string>? scopeLinkNames,
            string? docVersionGuid, int? docNumberOfSaves, bool docIsModified, string pluginSessionId, long changeSeq,
            string scopeHash, string unitsHash, long durationMs)
        {
            return new SyncDbPluginResult
            {
                Success = true, SyncMode = syncMode, DocKey = docKey,
                DocTitle = doc.Title ?? string.Empty, DocPath = doc.PathName ?? string.Empty,
                RevitVersion = doc.Application?.VersionNumber ?? string.Empty,
                IsWorkshared = doc.IsWorkshared, WorksharingRole = ManageDocumentsHandler.ResolveWorksharingRole(doc),
                ActiveViewId = activeViewId, ActiveViewName = activeViewName, ExportDurationMs = durationMs,
                ScopeCategories = scopeCategories, ActiveViewOnly = request.ActiveViewOnly,
                IncludeParams = request.IncludeParams, ScopeParamNames = scopeParamNames,
                IncludeLinks = exportLinks, ScopeLinkNames = scopeLinkNames,
                IncludeViews = request.IncludeViews, IncludeGeometry = request.IncludeGeometry,
                IncludeRelations = request.IncludeRelations, IncludeWarnings = request.IncludeWarnings,
                DocVersionGuid = docVersionGuid, DocNumberOfSaves = docNumberOfSaves, DocIsModified = docIsModified,
                PluginSessionId = pluginSessionId, PluginChangeSeq = changeSeq, ScopeHash = scopeHash, UnitsHash = unitsHash
            };
        }
    }
}
