using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Core;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;

namespace RevitMCP.Plugin.Commands
{
    internal static class SyncDbDeltaExporter
    {
        public static SyncDbPluginResult? TryExecuteDelta(
            Document doc,
            SyncDbRequest request,
            string docKey,
            string dumpFilePath,
            long? activeViewId,
            string? activeViewName,
            List<string>? scopeParamNames,
            DocumentChangeTracker.DocChangeSnapshot changeSnap,
            string? docVersionGuid,
            int? docNumberOfSaves,
            bool docIsModified,
            string pluginSessionId,
            string scopeHash,
            string unitsHash,
            JsonSerializerOptions jsonOptions,
            Stopwatch sw)
        {
            var scopeCategories = new List<string>();
            var requestedCategoryIdSet = new HashSet<long>();
            if (request.Categories != null && request.Categories.Count > 0)
            {
                foreach (string rawCat in request.Categories)
                {
                    if (string.IsNullOrWhiteSpace(rawCat)) continue;
                    ElementId? catId = CategoryResolver.ResolveCategoryId(doc, rawCat.Trim());
                    if (catId != null)
                    {
                        requestedCategoryIdSet.Add(catId.ToLongId());
                        scopeCategories.Add(rawCat.Trim());
                    }
                }
                if (requestedCategoryIdSet.Count == 0)
                {
                    return null;
                }
            }

            try
            {
                var levelIdToUniqueId = new Dictionary<long, string>();
                var levels = new FilteredElementCollector(doc)
                    .OfClass(typeof(Level))
                    .Cast<Level>()
                    .ToList();
                foreach (var lvl in levels)
                {
                    levelIdToUniqueId[lvl.Id.ToLongId()] = lvl.UniqueId;
                }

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
                    catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbDeltaExporter", caughtEx); }
                }

                var deltaTypes = new Dictionary<long, ElementType>();
                var deltaInstances = new List<Element>();
                var deletedIds = new HashSet<long>(changeSnap.DeletedIds);

                foreach (long idLong in changeSnap.DirtyIds)
                {
                    Element? elem = null;
                    try { elem = doc.GetElement(ElementIdExtensions.FromLongId(idLong)); } catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbDeltaExporter", caughtEx); }
                    if (elem == null)
                    {
                        deletedIds.Add(idLong);
                        continue;
                    }

                    if (elem is Level) continue;

                    Category? cat = elem.Category;
                    if (cat == null) continue;

                    long catIdLong = cat.Id.ToLongId();
                    if (requestedCategoryIdSet.Count > 0)
                    {
                        if (!requestedCategoryIdSet.Contains(catIdLong)) continue;
                    }
                    else
                    {
                        if (cat.CategoryType != CategoryType.Model) continue;
                        if (string.IsNullOrWhiteSpace(cat.Name)) continue;
                        if (SyncDbElementExporter.ExcludedDefaultCategoryIds.Contains(catIdLong)) continue;
                    }

                    if (elem is ElementType et)
                    {
                        deltaTypes[idLong] = et;
                    }
                    else
                    {
                        deltaInstances.Add(elem);
                        ElementId typeId = elem.GetTypeId();
                        if (typeId != null && typeId != ElementId.InvalidElementId)
                        {
                            long typeIdLong = typeId.ToLongId();
                            if (!deltaTypes.ContainsKey(typeIdLong) && doc.GetElement(typeId) is ElementType instType)
                            {
                                deltaTypes[typeIdLong] = instType;
                            }
                        }
                    }
                }

                ParamExportContext? paramCtx = request.IncludeParams
                    ? new ParamExportContext(scopeParamNames)
                    : null;

                Units hostUnits = doc.GetUnits();
                Phase? hostLastPhase = SyncDbElementExporter.GetLastPhase(doc);

                int levelCount = 0;
                int lookupCount = 0;
                int typeCount = 0;
                int elementCount = 0;
                int geometryCount = 0;
                int spatialElementCount = 0;
                int relationCount = 0;
                int warningCount = 0;

                using (var fs = new FileStream(dumpFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 65536))
                {
                    SyncDbElementExporter.EmitLevels(levels, linkUniqueId: null, writer, jsonOptions, ref levelCount);
                    SyncDbElementExporter.EmitLookups(doc, worksetLookups, writer, jsonOptions, ref lookupCount);

                    foreach (var kvp in deltaTypes)
                    {
                        ElementType et = kvp.Value;
                        var rec = new ModelDbDumpRecord
                        {
                            Kind = "el",
                            UniqueId = et.UniqueId,
                            ElementId = kvp.Key,
                            IsType = true,
                            Category = et.Category?.Name ?? string.Empty,
                            CategoryId = et.Category?.Id.ToLongId() ?? 0,
                            FamilyName = SyncDbElementExporter.SafeGetFamilyName(et),
                            TypeName = et.Name
                        };
                        writer.WriteLine(JsonSerializer.Serialize(rec, jsonOptions));
                        typeCount++;

                        if (paramCtx != null)
                        {
                            SyncDbParameterExporter.ExportElementParameters(et, hostUnits, linkOrdinal: 0, writer, jsonOptions, paramCtx);
                        }
                    }

                    foreach (Element elem in deltaInstances)
                    {
                        SyncDbElementExporter.EmitInstanceRecord(
                            doc,
                            elem,
                            linkUniqueId: null,
                            linkOrdinal: 0,
                            docUnits: hostUnits,
                            lastPhase: hostLastPhase,
                            exportedTypes: deltaTypes,
                            levelIdToUniqueId: levelIdToUniqueId,
                            worksetNames: worksetNames,
                            paramCtx: paramCtx,
                            includeGeometry: request.IncludeGeometry,
                            includeRelations: request.IncludeRelations,
                            writer: writer,
                            jsonOptions: jsonOptions,
                            ref elementCount,
                            ref geometryCount,
                            ref spatialElementCount,
                            ref relationCount);
                    }

                    if (request.IncludeWarnings)
                    {
                        SyncDbDocumentEntitiesExporter.EmitWarnings(doc, writer, jsonOptions, ref warningCount);
                    }

                    AnnotationCatalogExporter.Emit(doc, writer, jsonOptions);
                }

                sw.Stop();
                DocumentChangeTracker.AcknowledgeSynced(docKey, changeSnap.ChangeSeq, docVersionGuid);

                return new SyncDbPluginResult
                {
                    Success = true,
                    SyncMode = "delta",
                    DocKey = docKey,
                    DocTitle = doc.Title ?? string.Empty,
                    DocPath = doc.PathName ?? string.Empty,
                    RevitVersion = doc.Application?.VersionNumber ?? string.Empty,
                    IsWorkshared = doc.IsWorkshared,
                    WorksharingRole = ManageDocumentsHandler.ResolveWorksharingRole(doc),
                    ActiveViewId = activeViewId,
                    ActiveViewName = activeViewName,
                    DumpFilePath = dumpFilePath,
                    LevelCount = levelCount,
                    TypeCount = typeCount,
                    ElementCount = elementCount,
                    LookupCount = lookupCount,
                    ParamDefCount = paramCtx?.ParamDefCount ?? 0,
                    ParameterCount = paramCtx?.ParameterCount ?? 0,
                    GeometryCount = geometryCount,
                    SpatialElementCount = spatialElementCount,
                    RelationCount = relationCount,
                    WarningCount = warningCount,
                    ExportDurationMs = sw.ElapsedMilliseconds,
                    ScopeCategories = scopeCategories.Count > 0 ? scopeCategories : null,
                    ActiveViewOnly = request.ActiveViewOnly,
                    IncludeParams = request.IncludeParams,
                    ScopeParamNames = scopeParamNames,
                    IncludeLinks = false,
                    IncludeViews = request.IncludeViews,
                    IncludeGeometry = request.IncludeGeometry,
                    IncludeRelations = request.IncludeRelations,
                    IncludeWarnings = request.IncludeWarnings,
                    DocVersionGuid = docVersionGuid,
                    DocNumberOfSaves = docNumberOfSaves,
                    DocIsModified = docIsModified,
                    PluginSessionId = pluginSessionId,
                    PluginChangeSeq = changeSnap.ChangeSeq,
                    ScopeHash = scopeHash,
                    UnitsHash = unitsHash,
                    DeletedElementIds = deletedIds.Count > 0 ? deletedIds.ToList() : null
                };
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("SyncDbDeltaExporter", caughtEx);
                try
                {
                    if (File.Exists(dumpFilePath)) File.Delete(dumpFilePath);
                }
                catch (Exception innerCaughtEx) { ExceptionTrace.Log("SyncDbDeltaExporter", innerCaughtEx); }
                return null; // Fallback to full sync
            }
        }

        public static string ComputeScopeHash(
            List<string>? categories,
            bool activeViewOnly,
            long? activeViewId,
            bool includeParams,
            List<string>? paramNames,
            bool includeLinks,
            List<string>? linkNames,
            bool includeViews,
            bool includeGeometry,
            bool includeRelations,
            bool includeWarnings)
        {
            var sb = new StringBuilder();
            sb.Append("cat=");
            if (categories != null && categories.Count > 0)
            {
                sb.Append(string.Join("|", categories
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Select(c => c.Trim().ToLowerInvariant())
                    .Distinct()
                    .OrderBy(c => c, StringComparer.Ordinal)));
            }
            sb.Append(";avo=").Append(activeViewOnly ? "1" : "0");
            if (activeViewOnly && activeViewId.HasValue) sb.Append(':').Append(activeViewId.Value);
            sb.Append(";ip=").Append(includeParams ? "1" : "0");
            sb.Append(";pn=");
            if (paramNames != null && paramNames.Count > 0)
            {
                sb.Append(string.Join("|", paramNames
                    .Select(p => p.Trim().ToLowerInvariant())
                    .Distinct()
                    .OrderBy(p => p, StringComparer.Ordinal)));
            }
            sb.Append(";il=").Append(includeLinks ? "1" : "0");
            sb.Append(";ln=");
            if (linkNames != null && linkNames.Count > 0)
            {
                sb.Append(string.Join("|", linkNames
                    .Select(l => l.Trim().ToLowerInvariant())
                    .Distinct()
                    .OrderBy(l => l, StringComparer.Ordinal)));
            }
            sb.Append(";iv=").Append(includeViews ? "1" : "0");
            sb.Append(";ig=").Append(includeGeometry ? "1" : "0");
            sb.Append(";ir=").Append(includeRelations ? "1" : "0");
            sb.Append(";iw=").Append(includeWarnings ? "1" : "0");

            return ComputeShortSha256(sb.ToString());
        }

        public static string ComputeUnitsHash(Units units)
        {
            try
            {
                var sb = new StringBuilder();
#if REVIT_2019 || REVIT_2020
                UnitType[] types = { UnitType.UT_Length, UnitType.UT_Area, UnitType.UT_Volume, UnitType.UT_Angle };
                foreach (UnitType ut in types)
                {
                    FormatOptions fo = units.GetFormatOptions(ut);
                    sb.Append((int)ut).Append('=').Append((int)fo.DisplayUnits).Append(';');
                }
#else
                ForgeTypeId[] specs = { SpecTypeId.Length, SpecTypeId.Area, SpecTypeId.Volume, SpecTypeId.Angle };
                foreach (ForgeTypeId spec in specs)
                {
                    FormatOptions fo = units.GetFormatOptions(spec);
                    sb.Append(spec.TypeId).Append('=').Append(fo.GetUnitTypeId()?.TypeId ?? string.Empty).Append(';');
                }
#endif
                return ComputeShortSha256(sb.ToString());
            }
            catch (Exception ex)
            {
                ExceptionTrace.Log("SyncDbDeltaExporter.ComputeUnitsHash", ex);
                return "units_unknown";
            }
        }

        private static string ComputeShortSha256(string input)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
                var sb = new StringBuilder(32);
                for (int i = 0; i < 16; i++)
                {
                    sb.Append(hash[i].ToString("x2"));
                }
                return sb.ToString();
            }
        }
    }
}
