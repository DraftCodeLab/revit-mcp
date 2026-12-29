using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.Units;

namespace RevitMCP.Plugin.Commands
{
    internal static class SyncDbElementExporter
    {
        public const double FeetToMm = RevitUnitConverter.FeetToMmRatio;

        public static readonly HashSet<long> ExcludedDefaultCategoryIds = new HashSet<long>
        {
            (long)BuiltInCategory.OST_Lines,
            (long)BuiltInCategory.OST_SketchLines,
            (long)BuiltInCategory.OST_Cameras,
            (long)BuiltInCategory.OST_Constraints,
            (long)BuiltInCategory.OST_CLines,
            (long)BuiltInCategory.OST_RoomSeparationLines,
            (long)BuiltInCategory.OST_MEPSpaceSeparationLines,
            (long)BuiltInCategory.OST_AreaSchemeLines,
            (long)BuiltInCategory.OST_InvisibleLines,
            (long)BuiltInCategory.OST_AxisOfRotation,
            (long)BuiltInCategory.OST_WeakDims
        };

        private static readonly BuiltInParameter[] LevelFallbackParams =
        {
            BuiltInParameter.SCHEDULE_LEVEL_PARAM,
            BuiltInParameter.FAMILY_LEVEL_PARAM,
            BuiltInParameter.WALL_BASE_CONSTRAINT,
            BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM,
            BuiltInParameter.RBS_START_LEVEL_PARAM,
            BuiltInParameter.STAIRS_BASE_LEVEL_PARAM,
            BuiltInParameter.LEVEL_PARAM
        };

        public static void EmitLookups(
            Document doc,
            List<(string UniqueId, long Id, string Name)> worksetLookups,
            StreamWriter writer,
            JsonSerializerOptions jsonOptions,
            ref int lookupCount)
        {
            foreach (Material mat in new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>())
            {
                var rec = new ModelDbDumpRecord
                {
                    Kind = "lkp",
                    UniqueId = mat.UniqueId,
                    ElementId = mat.Id.ToLongId(),
                    LookupKind = "material",
                    Name = mat.Name ?? string.Empty
                };
                writer.WriteLine(JsonSerializer.Serialize(rec, jsonOptions));
                lookupCount++;
            }

            if (doc.Phases != null)
            {
                foreach (Phase phase in doc.Phases)
                {
                    if (phase == null) continue;
                    var rec = new ModelDbDumpRecord
                    {
                        Kind = "lkp",
                        UniqueId = phase.UniqueId,
                        ElementId = phase.Id.ToLongId(),
                        LookupKind = "phase",
                        Name = phase.Name ?? string.Empty
                    };
                    writer.WriteLine(JsonSerializer.Serialize(rec, jsonOptions));
                    lookupCount++;
                }
            }

            foreach (var ws in worksetLookups)
            {
                var rec = new ModelDbDumpRecord
                {
                    Kind = "lkp",
                    UniqueId = ws.UniqueId,
                    ElementId = ws.Id,
                    LookupKind = "workset",
                    Name = ws.Name
                };
                writer.WriteLine(JsonSerializer.Serialize(rec, jsonOptions));
                lookupCount++;
            }
        }

        public static void EmitLevels(
            IEnumerable<Level> levels,
            string? linkUniqueId,
            StreamWriter writer,
            JsonSerializerOptions jsonOptions,
            ref int levelCount)
        {
            foreach (Level lvl in levels)
            {
                var rec = new ModelDbDumpRecord
                {
                    Kind = "lvl",
                    LinkUniqueId = linkUniqueId,
                    UniqueId = lvl.UniqueId,
                    ElementId = lvl.Id.ToLongId(),
                    Name = lvl.Name ?? string.Empty,
                    ElevMm = Math.Round(lvl.Elevation * FeetToMm, 3)
                };
                writer.WriteLine(JsonSerializer.Serialize(rec, jsonOptions));
                levelCount++;
            }
        }

        public static void EmitInstanceRecord(
            Document doc,
            Element elem,
            string? linkUniqueId,
            int linkOrdinal,
            Units docUnits,
            Phase? lastPhase,
            Dictionary<long, ElementType> exportedTypes,
            Dictionary<long, string> levelIdToUniqueId,
            Dictionary<int, string> worksetNames,
            ParamExportContext? paramCtx,
            bool includeGeometry,
            bool includeRelations,
            StreamWriter writer,
            JsonSerializerOptions jsonOptions,
            ref int elementCount,
            ref int geometryCount,
            ref int spatialElementCount,
            ref int relationCount)
        {
            ElementId typeId = elem.GetTypeId();
            long typeIdLong = typeId != null ? typeId.ToLongId() : -1;

            string? typeUniqueId = null;
            string? familyName = null;
            string? typeName = null;
            if (typeIdLong > 0 && exportedTypes.TryGetValue(typeIdLong, out ElementType? et))
            {
                typeUniqueId = et.UniqueId;
                familyName = SafeGetFamilyName(et);
                typeName = et.Name;
            }
            else if (elem is FamilyInstance fi)
            {
                familyName = fi.Symbol?.FamilyName;
                typeName = fi.Symbol?.Name;
            }

            string? levelUniqueId = ResolveLevelUniqueId(elem, levelIdToUniqueId);
            string? worksetName = null;
            if (worksetNames.Count > 0 && elem.WorksetId != null)
            {
                worksetNames.TryGetValue(elem.WorksetId.IntegerValue, out worksetName);
            }

            var rec = new ModelDbDumpRecord
            {
                Kind = "el",
                LinkUniqueId = linkUniqueId,
                UniqueId = elem.UniqueId,
                ElementId = elem.Id.ToLongId(),
                IsType = false,
                Category = elem.Category?.Name ?? string.Empty,
                CategoryId = elem.Category?.Id.ToLongId() ?? 0,
                FamilyName = familyName,
                TypeName = typeName,
                TypeUniqueId = typeUniqueId,
                LevelUniqueId = levelUniqueId,
                WorksetName = worksetName
            };
            writer.WriteLine(JsonSerializer.Serialize(rec, jsonOptions));
            elementCount++;

            if (paramCtx != null)
            {
                SyncDbParameterExporter.ExportElementParameters(elem, docUnits, linkOrdinal, writer, jsonOptions, paramCtx);
            }

            if (includeGeometry)
            {
                SyncDbGeometryAndRelationsExporter.EmitGeometryRecord(elem, writer, jsonOptions, ref geometryCount);
                if (elem is SpatialElement se)
                {
                    SyncDbGeometryAndRelationsExporter.EmitSpatialElementRecord(se, writer, jsonOptions, ref spatialElementCount);
                }
            }

            if (includeRelations)
            {
                SyncDbGeometryAndRelationsExporter.EmitRelationRecord(doc, elem, lastPhase, writer, jsonOptions, ref relationCount);
            }
        }

        public static void ExportLinkedDocument(
            Document linkDoc,
            string linkUniqueId,
            int linkOrdinal,
            List<string>? requestedCategories,
            ParamExportContext? paramCtx,
            bool includeGeometry,
            bool includeRelations,
            StreamWriter writer,
            JsonSerializerOptions jsonOptions,
            ref int levelCount,
            ref int typeCount,
            ref int elementCount,
            ref int geometryCount,
            ref int spatialElementCount,
            ref int relationCount)
        {
            var levelIdToUniqueId = new Dictionary<long, string>();
            var levels = new FilteredElementCollector(linkDoc)
                .OfClass(typeof(Level))
                .Cast<Level>()
                .ToList();

            foreach (Level lvl in levels)
            {
                levelIdToUniqueId[lvl.Id.ToLongId()] = lvl.UniqueId;
            }
            EmitLevels(levels, linkUniqueId, writer, jsonOptions, ref levelCount);

            var linkCategoryIds = new List<ElementId>();
            if (requestedCategories != null && requestedCategories.Count > 0)
            {
                foreach (string rawCat in requestedCategories)
                {
                    if (string.IsNullOrWhiteSpace(rawCat)) continue;
                    ElementId? catId = CategoryResolver.ResolveCategoryId(linkDoc, rawCat.Trim());
                    if (catId != null) linkCategoryIds.Add(catId);
                }

                if (linkCategoryIds.Count == 0) return;
            }

            var instanceCollector = new FilteredElementCollector(linkDoc).WhereElementIsNotElementType();
            if (linkCategoryIds.Count > 0)
            {
                instanceCollector.WherePasses(new ElementMulticategoryFilter(linkCategoryIds));
            }

            var exportedTypes = new Dictionary<long, ElementType>();
            var instances = new List<Element>();

            foreach (Element elem in instanceCollector)
            {
                Category? cat = elem.Category;
                if (cat == null) continue;

                long catIdLong = cat.Id.ToLongId();
                if (linkCategoryIds.Count == 0)
                {
                    if (cat.CategoryType != CategoryType.Model) continue;
                    if (string.IsNullOrWhiteSpace(cat.Name)) continue;
                    if (ExcludedDefaultCategoryIds.Contains(catIdLong)) continue;
                }

                instances.Add(elem);

                ElementId typeId = elem.GetTypeId();
                if (typeId != null && typeId != ElementId.InvalidElementId)
                {
                    long typeIdLong = typeId.ToLongId();
                    if (!exportedTypes.ContainsKey(typeIdLong) && linkDoc.GetElement(typeId) is ElementType et)
                    {
                        exportedTypes[typeIdLong] = et;
                    }
                }
            }

            Units linkUnits = linkDoc.GetUnits();
            Phase? linkLastPhase = GetLastPhase(linkDoc);
            var emptyWorksets = new Dictionary<int, string>();

            foreach (var kvp in exportedTypes)
            {
                ElementType et = kvp.Value;
                var rec = new ModelDbDumpRecord
                {
                    Kind = "el",
                    LinkUniqueId = linkUniqueId,
                    UniqueId = et.UniqueId,
                    ElementId = kvp.Key,
                    IsType = true,
                    Category = et.Category?.Name ?? string.Empty,
                    CategoryId = et.Category?.Id.ToLongId() ?? 0,
                    FamilyName = SafeGetFamilyName(et),
                    TypeName = et.Name
                };
                writer.WriteLine(JsonSerializer.Serialize(rec, jsonOptions));
                typeCount++;

                if (paramCtx != null)
                {
                    SyncDbParameterExporter.ExportElementParameters(et, linkUnits, linkOrdinal, writer, jsonOptions, paramCtx);
                }
            }

            foreach (Element elem in instances)
            {
                EmitInstanceRecord(
                    linkDoc,
                    elem,
                    linkUniqueId: linkUniqueId,
                    linkOrdinal: linkOrdinal,
                    docUnits: linkUnits,
                    lastPhase: linkLastPhase,
                    exportedTypes: exportedTypes,
                    levelIdToUniqueId: levelIdToUniqueId,
                    worksetNames: emptyWorksets,
                    paramCtx: paramCtx,
                    includeGeometry: includeGeometry,
                    includeRelations: includeRelations,
                    writer: writer,
                    jsonOptions: jsonOptions,
                    ref elementCount,
                    ref geometryCount,
                    ref spatialElementCount,
                    ref relationCount);
            }
        }

        public static Phase? GetLastPhase(Document doc)
        {
            try
            {
                PhaseArray? phases = doc.Phases;
                if (phases == null || phases.Size == 0) return null;
                return phases.get_Item(phases.Size - 1);
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("SyncDbElementExporter", caughtEx);
                return null;
            }
        }

        public static string? SafeGetFamilyName(ElementType et)
        {
            try
            {
                return et.FamilyName;
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("SyncDbElementExporter", caughtEx);
                return null;
            }
        }

        public static string? ResolveLevelUniqueId(Element elem, Dictionary<long, string> levelIdToUniqueId)
        {
            if (levelIdToUniqueId.Count == 0) return null;

            ElementId lvlId = elem.LevelId;
            if (lvlId != null && lvlId != ElementId.InvalidElementId)
            {
                if (levelIdToUniqueId.TryGetValue(lvlId.ToLongId(), out string? uid))
                {
                    return uid;
                }
            }

            foreach (BuiltInParameter bip in LevelFallbackParams)
            {
                Parameter? p = elem.get_Parameter(bip);
                if (p != null && p.StorageType == StorageType.ElementId)
                {
                    ElementId id = p.AsElementId();
                    if (id != null && id != ElementId.InvalidElementId &&
                        levelIdToUniqueId.TryGetValue(id.ToLongId(), out string? uid))
                    {
                        return uid;
                    }
                }
            }

            return null;
        }

        public static List<ElementId> ResolveCategoryFilter(Document doc, List<string>? requested, List<string> scopeCategories)
        {
            var ids = new List<ElementId>();
            if (requested == null || requested.Count == 0) return ids;
            foreach (string rawCat in requested)
            {
                if (string.IsNullOrWhiteSpace(rawCat)) continue;
                ElementId? catId = CategoryResolver.ResolveCategoryId(doc, rawCat.Trim());
                if (catId != null) { ids.Add(catId); scopeCategories.Add(rawCat.Trim()); }
            }
            return ids;
        }

        public static (List<Element> Instances, Dictionary<long, ElementType> Types) CollectInstancesAndTypes(
            Document doc, View? activeView, bool activeViewOnly, List<ElementId> requestedCategoryIds)
        {
            FilteredElementCollector instanceCollector = (activeViewOnly && activeView != null)
                ? new FilteredElementCollector(doc, activeView.Id)
                : new FilteredElementCollector(doc);
            instanceCollector.WhereElementIsNotElementType();
            if (requestedCategoryIds.Count > 0) instanceCollector.WherePasses(new ElementMulticategoryFilter(requestedCategoryIds));

            var exportedTypes = new Dictionary<long, ElementType>();
            var instances = new List<Element>();

            foreach (Element elem in instanceCollector)
            {
                if (!PassesCategoryFilter(elem.Category, requestedCategoryIds.Count > 0)) continue;
                instances.Add(elem);
                ElementId typeId = elem.GetTypeId();
                if (typeId != null && typeId != ElementId.InvalidElementId)
                {
                    long typeIdLong = typeId.ToLongId();
                    if (!exportedTypes.ContainsKey(typeIdLong) && doc.GetElement(typeId) is ElementType et) exportedTypes[typeIdLong] = et;
                }
            }

            if (!activeViewOnly)
            {
                var typeCollector = new FilteredElementCollector(doc).WhereElementIsElementType();
                if (requestedCategoryIds.Count > 0) typeCollector.WherePasses(new ElementMulticategoryFilter(requestedCategoryIds));
                foreach (Element elem in typeCollector)
                {
                    if (!(elem is ElementType et) || !PassesCategoryFilter(et.Category, requestedCategoryIds.Count > 0)) continue;
                    long typeIdLong = et.Id.ToLongId();
                    if (!exportedTypes.ContainsKey(typeIdLong)) exportedTypes[typeIdLong] = et;
                }
            }

            return (instances, exportedTypes);
        }

        public static bool PassesCategoryFilter(Category? cat, bool hasExplicitCategories)
        {
            if (cat == null) return false;
            if (hasExplicitCategories) return true;
            return cat.CategoryType == CategoryType.Model &&
                   !string.IsNullOrWhiteSpace(cat.Name) &&
                   !ExcludedDefaultCategoryIds.Contains(cat.Id.ToLongId());
        }

        public static List<(RevitLinkInstance Instance, Document? LinkDoc, string DocTitle, string DocPath)> CollectSelectedLinks(
            Document doc, bool exportLinks, List<string>? scopeLinkNames)
        {
            var result = new List<(RevitLinkInstance, Document?, string, string)>();
            if (!exportLinks) return result;
            var linkMatchers = SyncDbParameterExporter.BuildWildcardMatchers(scopeLinkNames);
            foreach (RevitLinkInstance linkInst in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
            {
                Document? linkDoc = null;
                try { linkDoc = linkInst.GetLinkDocument(); } catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbElementExporter", caughtEx); }
                string linkTitle = linkDoc?.Title ?? string.Empty;
                string linkPath = linkDoc?.PathName ?? string.Empty;
                string linkFileName = !string.IsNullOrEmpty(linkPath) ? Path.GetFileName(linkPath) : string.Empty;
                if (linkMatchers != null)
                {
                    bool match = SyncDbParameterExporter.MatchesAny(linkMatchers, linkInst.Name) ||
                                 SyncDbParameterExporter.MatchesAny(linkMatchers, linkTitle) ||
                                 SyncDbParameterExporter.MatchesAny(linkMatchers, linkFileName) ||
                                 (!string.IsNullOrEmpty(linkTitle) && SyncDbParameterExporter.MatchesAny(linkMatchers, linkTitle + ".rvt"));
                    if (!match) continue;
                }
                result.Add((linkInst, linkDoc, linkTitle, linkPath));
            }
            return result;
        }
    }
}
