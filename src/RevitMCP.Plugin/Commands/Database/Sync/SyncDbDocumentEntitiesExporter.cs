using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;

namespace RevitMCP.Plugin.Commands
{
    internal static class SyncDbDocumentEntitiesExporter
    {
        public static void ExportDocumentation(
            Document doc,
            Units hostUnits,
            Dictionary<long, ElementType> exportedTypes,
            HashSet<long> exportedHostElementIds,
            Dictionary<long, string> levelIdToUniqueId,
            Dictionary<int, string> worksetNames,
            ParamExportContext? paramCtx,
            StreamWriter writer,
            JsonSerializerOptions jsonOptions,
            ref int typeCount,
            ref int elementCount,
            ref int viewCount,
            ref int sheetCount,
            ref int viewportCount,
            ref int scheduleInstanceCount)
        {
            int addedTypes = 0;
            int addedElements = 0;

            void EnsureElementEmitted(Element elem, string fallbackCategory, long fallbackCategoryId)
            {
                long eid = elem.Id.ToLongId();
                if (!exportedHostElementIds.Add(eid)) return;

                ElementId typeId = elem.GetTypeId();
                long typeIdLong = typeId != null ? typeId.ToLongId() : -1;
                string? typeUniqueId = null;
                string? familyName = null;
                string? typeName = null;

                if (typeIdLong > 0)
                {
                    if (!exportedTypes.TryGetValue(typeIdLong, out ElementType? et))
                    {
                        if (doc.GetElement(typeId) is ElementType resolvedEt)
                        {
                            exportedTypes[typeIdLong] = resolvedEt;
                            et = resolvedEt;

                            var typeRec = new ModelDbDumpRecord
                            {
                                Kind = "el",
                                UniqueId = resolvedEt.UniqueId,
                                ElementId = typeIdLong,
                                IsType = true,
                                Category = resolvedEt.Category?.Name ?? fallbackCategory,
                                CategoryId = resolvedEt.Category?.Id.ToLongId() ?? fallbackCategoryId,
                                FamilyName = SyncDbElementExporter.SafeGetFamilyName(resolvedEt),
                                TypeName = resolvedEt.Name
                            };
                            writer.WriteLine(JsonSerializer.Serialize(typeRec, jsonOptions));
                            addedTypes++;

                            if (paramCtx != null)
                            {
                                SyncDbParameterExporter.ExportElementParameters(resolvedEt, hostUnits, linkOrdinal: 0, writer, jsonOptions, paramCtx);
                            }
                        }
                    }

                    if (et != null)
                    {
                        typeUniqueId = et.UniqueId;
                        familyName = SyncDbElementExporter.SafeGetFamilyName(et);
                        typeName = et.Name;
                    }
                }

                string? levelUniqueId = SyncDbElementExporter.ResolveLevelUniqueId(elem, levelIdToUniqueId);
                string? worksetName = null;
                if (worksetNames.Count > 0 && elem.WorksetId != null)
                {
                    worksetNames.TryGetValue(elem.WorksetId.IntegerValue, out worksetName);
                }

                var elRec = new ModelDbDumpRecord
                {
                    Kind = "el",
                    UniqueId = elem.UniqueId,
                    ElementId = eid,
                    IsType = false,
                    Category = elem.Category?.Name ?? fallbackCategory,
                    CategoryId = elem.Category?.Id.ToLongId() ?? fallbackCategoryId,
                    FamilyName = familyName,
                    TypeName = typeName ?? elem.Name,
                    TypeUniqueId = typeUniqueId,
                    LevelUniqueId = levelUniqueId,
                    WorksetName = worksetName
                };
                writer.WriteLine(JsonSerializer.Serialize(elRec, jsonOptions));
                addedElements++;

                if (paramCtx != null)
                {
                    SyncDbParameterExporter.ExportElementParameters(elem, hostUnits, linkOrdinal: 0, writer, jsonOptions, paramCtx);
                }
            }

            // Pre-collect TitleBlock instances on sheets in one pass (instance-driven SHEET_WIDTH / SHEET_HEIGHT)
            var sheetTitleBlocks = new Dictionary<long, (long? TypeId, double? WidthMm, double? HeightMm)>();
            try
            {
                foreach (FamilyInstance tb in new FilteredElementCollector(doc)
                    .OfCategory(BuiltInCategory.OST_TitleBlocks)
                    .WhereElementIsNotElementType()
                    .OfType<FamilyInstance>())
                {
                    if (tb.OwnerViewId == null || tb.OwnerViewId == ElementId.InvalidElementId) continue;
                    long sheetEid = tb.OwnerViewId.ToLongId();
                    if (sheetTitleBlocks.ContainsKey(sheetEid)) continue;

                    long? tbTypeId = tb.Symbol != null ? tb.Symbol.Id.ToLongId() : (long?)null;
                    double? wMm = null;
                    double? hMm = null;
                    try
                    {
                        Parameter? pw = tb.get_Parameter(BuiltInParameter.SHEET_WIDTH);
                        Parameter? ph = tb.get_Parameter(BuiltInParameter.SHEET_HEIGHT);
                        if (pw != null && pw.HasValue) wMm = Math.Round(pw.AsDouble() * 304.8, 1);
                        if (ph != null && ph.HasValue) hMm = Math.Round(ph.AsDouble() * 304.8, 1);
                    }
                    catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbDocumentEntitiesExporter", caughtEx); }

                    if (!wMm.HasValue || !hMm.HasValue)
                    {
                        try
                        {
                            View? ownerView = doc.GetElement(tb.OwnerViewId) as View;
                            BoundingBoxXYZ? bb = ownerView != null ? tb.get_BoundingBox(ownerView) : tb.get_BoundingBox(null);
                            if (bb != null)
                            {
                                wMm ??= Math.Round((bb.Max.X - bb.Min.X) * 304.8, 1);
                                hMm ??= Math.Round((bb.Max.Y - bb.Min.Y) * 304.8, 1);
                            }
                        }
                        catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbDocumentEntitiesExporter", caughtEx); }
                    }

                    sheetTitleBlocks[sheetEid] = (tbTypeId, wMm, hMm);
                }
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbDocumentEntitiesExporter", caughtEx); }

            // 1. Views and Sheets
            foreach (View v in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>())
            {
                if (v == null) continue;
                ViewType vt = v.ViewType;
                if (vt == ViewType.Internal ||
                    vt == ViewType.ProjectBrowser ||
                    vt == ViewType.SystemBrowser ||
                    vt == ViewType.Undefined)
                {
                    continue;
                }

                if (v is ViewSheet sheet)
                {
                    EnsureElementEmitted(sheet, "Sheets", (long)BuiltInCategory.OST_Sheets);

                    sheetTitleBlocks.TryGetValue(sheet.Id.ToLongId(), out var tbInfo);
                    var shRec = new ModelDbDumpRecord
                    {
                        Kind = "sh",
                        UniqueId = sheet.UniqueId,
                        SheetNumber = sheet.SheetNumber ?? string.Empty,
                        SheetName = sheet.Name ?? string.Empty,
                        IsPlaceholder = sheet.IsPlaceholder,
                        TitleBlockTypeId = tbInfo.TypeId,
                        SheetWidthMm = tbInfo.WidthMm,
                        SheetHeightMm = tbInfo.HeightMm
                    };
                    writer.WriteLine(JsonSerializer.Serialize(shRec, jsonOptions));
                    sheetCount++;
                }
                else
                {
                    string fallbackCat = v is ViewSchedule ? "Schedules" : "Views";
                    long fallbackCid = v is ViewSchedule ? (long)BuiltInCategory.OST_Schedules : (long)BuiltInCategory.OST_Views;
                    EnsureElementEmitted(v, fallbackCat, fallbackCid);

                    int? scale = null;
                    if (!(v is ViewSchedule))
                    {
                        try
                        {
                            int s = v.Scale;
                            if (s > 0) scale = s;
                        }
                        catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbDocumentEntitiesExporter", caughtEx); }
                    }

                    string? templateUniqueId = null;
                    if (!v.IsTemplate && v.ViewTemplateId != null && v.ViewTemplateId != ElementId.InvalidElementId)
                    {
                        templateUniqueId = doc.GetElement(v.ViewTemplateId)?.UniqueId;
                    }

                    string? genLevelUniqueId = null;
                    try
                    {
                        Level? genLevel = v.GenLevel;
                        if (genLevel != null)
                        {
                            levelIdToUniqueId.TryGetValue(genLevel.Id.ToLongId(), out genLevelUniqueId);
                        }
                    }
                    catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbDocumentEntitiesExporter", caughtEx); }

                    string? discipline = null;
                    try
                    {
                        discipline = v.Discipline.ToString();
                    }
                    catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbDocumentEntitiesExporter", caughtEx); }

                    var vwRec = new ModelDbDumpRecord
                    {
                        Kind = "vw",
                        UniqueId = v.UniqueId,
                        Name = v.Name ?? string.Empty,
                        ViewType = vt.ToString(),
                        Scale = scale,
                        IsTemplate = v.IsTemplate,
                        TemplateUniqueId = templateUniqueId,
                        LevelUniqueId = genLevelUniqueId,
                        Discipline = discipline
                    };
                    writer.WriteLine(JsonSerializer.Serialize(vwRec, jsonOptions));
                    viewCount++;
                }
            }

            // 2. Viewports
            foreach (Viewport vp in new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>())
            {
                if (vp == null) continue;
                EnsureElementEmitted(vp, "Viewports", (long)BuiltInCategory.OST_Viewports);

                string? sheetUid = vp.SheetId != null && vp.SheetId != ElementId.InvalidElementId
                    ? doc.GetElement(vp.SheetId)?.UniqueId
                    : null;
                string? viewUid = vp.ViewId != null && vp.ViewId != ElementId.InvalidElementId
                    ? doc.GetElement(vp.ViewId)?.UniqueId
                    : null;
                string? detailNumber = null;
                try
                {
                    detailNumber = vp.get_Parameter(BuiltInParameter.VIEWPORT_DETAIL_NUMBER)?.AsString();
                }
                catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbDocumentEntitiesExporter", caughtEx); }

                if (sheetUid != null && viewUid != null)
                {
                    var vpRec = new ModelDbDumpRecord
                    {
                        Kind = "vp",
                        UniqueId = vp.UniqueId,
                        SheetUniqueId = sheetUid,
                        ViewUniqueId = viewUid,
                        DetailNumber = detailNumber
                    };
                    writer.WriteLine(JsonSerializer.Serialize(vpRec, jsonOptions));
                    viewportCount++;
                }
            }

            // 3. ScheduleSheetInstances
            foreach (ScheduleSheetInstance ssi in new FilteredElementCollector(doc).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>())
            {
                if (ssi == null) continue;
                try
                {
                    if (ssi.IsTitleblockRevisionSchedule) continue;
                }
                catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbDocumentEntitiesExporter", caughtEx); }

                EnsureElementEmitted(ssi, "Schedule Graphics", (long)BuiltInCategory.OST_ScheduleGraphics);

                string? sheetUid = ssi.OwnerViewId != null && ssi.OwnerViewId != ElementId.InvalidElementId
                    ? doc.GetElement(ssi.OwnerViewId)?.UniqueId
                    : null;
                string? schedUid = ssi.ScheduleId != null && ssi.ScheduleId != ElementId.InvalidElementId
                    ? doc.GetElement(ssi.ScheduleId)?.UniqueId
                    : null;

                if (sheetUid != null && schedUid != null)
                {
                    var sciRec = new ModelDbDumpRecord
                    {
                        Kind = "sci",
                        UniqueId = ssi.UniqueId,
                        SheetUniqueId = sheetUid,
                        ScheduleUniqueId = schedUid
                    };
                    writer.WriteLine(JsonSerializer.Serialize(sciRec, jsonOptions));
                    scheduleInstanceCount++;
                }
            }

            typeCount += addedTypes;
            elementCount += addedElements;
        }

        public static void EmitWarnings(
            Document doc,
            StreamWriter writer,
            JsonSerializerOptions jsonOptions,
            ref int warningCount)
        {
            IList<FailureMessage>? warnings;
            try
            {
                warnings = doc.GetWarnings();
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("SyncDbDocumentEntitiesExporter", caughtEx);
                return;
            }

            if (warnings == null || warnings.Count == 0)
            {
                return;
            }

            int ordinal = 0;
            foreach (FailureMessage fm in warnings)
            {
                if (fm == null) continue;
                ordinal++;

                string defId = string.Empty;
                try { defId = fm.GetFailureDefinitionId()?.Guid.ToString() ?? string.Empty; } catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbDocumentEntitiesExporter", caughtEx); }

                string severity = "Warning";
                try { severity = fm.GetSeverity().ToString(); } catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbDocumentEntitiesExporter", caughtEx); }

                string description = string.Empty;
                try { description = fm.GetDescriptionText() ?? string.Empty; } catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbDocumentEntitiesExporter", caughtEx); }

                List<long>? failingIds = ReadElementIds(fm.GetFailingElements);
                List<long>? additionalIds = ReadElementIds(fm.GetAdditionalElements);

                var warnRec = new ModelDbDumpRecord
                {
                    Kind = "warn",
                    WarningId = ordinal,
                    WarningDefinitionId = defId,
                    WarningSeverity = severity,
                    WarningDescription = description,
                    WarningFailingElementIds = failingIds,
                    WarningAdditionalElementIds = additionalIds
                };
                writer.WriteLine(JsonSerializer.Serialize(warnRec, jsonOptions));
                warningCount++;
            }
        }

        private static List<long>? ReadElementIds(Func<ICollection<ElementId>?> getter)
        {
            try
            {
                ICollection<ElementId>? ids = getter();
                if (ids == null || ids.Count == 0) return null;

                var result = new List<long>(ids.Count);
                foreach (ElementId eid in ids)
                {
                    if (eid != null && eid != ElementId.InvalidElementId)
                    {
                        result.Add(eid.ToLongId());
                    }
                }
                return result.Count > 0 ? result : null;
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("SyncDbDocumentEntitiesExporter", caughtEx);
                return null;
            }
        }
    }
}
