using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Units;

namespace RevitMCP.Plugin.Commands
{
    internal static class SheetInspectionService
    {
        public const double FeetToMm = RevitUnitConverter.FeetToMmRatio;
        public const double MmToFeet = RevitUnitConverter.MmToFeetRatio;

        public static void ExecuteInspect(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            ViewSheet? sheet = ResolveSheet(doc, request.SheetId, request.SheetNumber, out string? error);
            if (sheet == null)
            {
                result.Success = false;
                result.ErrorMessage = error ?? "No sheet found or active view is not a sheet.";
                return;
            }

            PopulateSheetInfo(doc, sheet, result);
            result.Success = true;
            result.Message = $"Sheet '{sheet.SheetNumber} - {sheet.Name}' has {result.Viewports?.Count ?? 0} viewport(s).";
        }

        public static void PopulateSheetInfo(Document doc, ViewSheet sheet, ManageSheetsResult result)
        {
            result.SheetId = sheet.Id.ToLongId();
            result.SheetNumber = sheet.SheetNumber;
            result.SheetName = sheet.Name;
            result.TitleBlockOutlineMm = GetTitleBlockOutlineMm(doc, sheet);
            result.Viewports = CollectSheetViewports(doc, sheet);
            var schedules = CollectSheetSchedules(doc, sheet);
            result.Schedules = schedules.Count > 0 ? schedules : null;
            result.LayoutWarnings = CheckSheetLayoutWarnings(result.TitleBlockOutlineMm, result.Viewports, schedules);
        }

        public static UvBoxMm? GetTitleBlockOutlineMm(Document doc, ViewSheet sheet)
        {
            Element? tb = new FilteredElementCollector(doc, sheet.Id)
                .OfCategory(BuiltInCategory.OST_TitleBlocks)
                .WhereElementIsNotElementType()
                .FirstOrDefault();

            BoundingBoxXYZ? bb = tb?.get_BoundingBox(sheet);
            if (bb == null) return null;

            return new UvBoxMm
            {
                MinU = Math.Round(bb.Min.X * FeetToMm, 1),
                MinV = Math.Round(bb.Min.Y * FeetToMm, 1),
                MaxU = Math.Round(bb.Max.X * FeetToMm, 1),
                MaxV = Math.Round(bb.Max.Y * FeetToMm, 1)
            };
        }

        public static List<SheetViewportInfo> CollectSheetViewports(Document doc, ViewSheet sheet)
        {
            var list = new List<SheetViewportInfo>();
            foreach (ElementId vpId in sheet.GetAllViewports())
            {
                if (doc.GetElement(vpId) is not Viewport vp) continue;
                Outline o = vp.GetBoxOutline();
                XYZ c = vp.GetBoxCenter();
                View? v = doc.GetElement(vp.ViewId) as View;
                string? detailNum = vp.get_Parameter(BuiltInParameter.VIEWPORT_DETAIL_NUMBER)?.AsString();

                list.Add(new SheetViewportInfo
                {
                    ViewportId = vp.Id.ToLongId(),
                    ViewId = vp.ViewId.ToLongId(),
                    ViewName = v?.Name,
                    DetailNumber = detailNum,
                    CenterMm = new UvPointMm(Math.Round(c.X * FeetToMm, 1), Math.Round(c.Y * FeetToMm, 1)),
                    OutlineMm = new UvBoxMm
                    {
                        MinU = Math.Round(o.MinimumPoint.X * FeetToMm, 1),
                        MinV = Math.Round(o.MinimumPoint.Y * FeetToMm, 1),
                        MaxU = Math.Round(o.MaximumPoint.X * FeetToMm, 1),
                        MaxV = Math.Round(o.MaximumPoint.Y * FeetToMm, 1)
                    }
                });
            }
            return list;
        }

        public static List<SheetScheduleInfo> CollectSheetSchedules(Document doc, ViewSheet sheet)
        {
            var list = new List<SheetScheduleInfo>();
            var instances = new FilteredElementCollector(doc, sheet.Id)
                .OfClass(typeof(ScheduleSheetInstance))
                .Cast<ScheduleSheetInstance>();

            foreach (ScheduleSheetInstance inst in instances)
            {
                if (inst.IsTitleblockRevisionSchedule) continue;
                BoundingBoxXYZ? bb = inst.get_BoundingBox(sheet);
                ViewSchedule? sch = doc.GetElement(inst.ScheduleId) as ViewSchedule;
                list.Add(new SheetScheduleInfo
                {
                    ScheduleInstanceId = inst.Id.ToLongId(),
                    ScheduleId = inst.ScheduleId.ToLongId(),
                    ScheduleName = sch?.Name ?? inst.Name,
                    OutlineMm = bb != null
                        ? new UvBoxMm
                        {
                            MinU = Math.Round(bb.Min.X * FeetToMm, 1),
                            MinV = Math.Round(bb.Min.Y * FeetToMm, 1),
                            MaxU = Math.Round(bb.Max.X * FeetToMm, 1),
                            MaxV = Math.Round(bb.Max.Y * FeetToMm, 1)
                        }
                        : null
                });
            }
            return list;
        }

        public static ViewSheet? ResolveSheet(Document doc, long? sheetId, string? sheetNumber, out string? error)
        {
            error = null;
            if (sheetId.HasValue && sheetId.Value > 0)
            {
                if (doc.GetElement(ElementIdExtensions.FromLongId(sheetId.Value)) is ViewSheet s) return s;
                error = $"Sheet {sheetId.Value} not found.";
                return null;
            }

            if (!string.IsNullOrWhiteSpace(sheetNumber))
            {
                string num = sheetNumber!.Trim();
                ViewSheet? s = new FilteredElementCollector(doc)
                    .OfClass(typeof(ViewSheet))
                    .Cast<ViewSheet>()
                    .FirstOrDefault(x => string.Equals(x.SheetNumber, num, StringComparison.OrdinalIgnoreCase));
                if (s != null) return s;
                error = $"Sheet with number '{num}' not found.";
                return null;
            }

            if (doc.ActiveView is ViewSheet activeSheet) return activeSheet;
            error = "Active view is not a sheet. Specify sheetId or sheetNumber.";
            return null;
        }

        public static FamilySymbol? ResolveTitleBlock(Document doc, long? typeId, string? typeName)
        {
            if (typeId.HasValue && typeId.Value > 0) return doc.GetElement(ElementIdExtensions.FromLongId(typeId.Value)) as FamilySymbol;

            var tbs = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsElementType().OfType<FamilySymbol>().ToList();
            if (tbs.Count == 0) return null;
            if (string.IsNullOrWhiteSpace(typeName)) return tbs[0];

            string query = typeName!.Trim();
            return tbs.FirstOrDefault(t =>
                       string.Equals(t.Name, query, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals($"{t.FamilyName}: {t.Name}", query, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(t.FamilyName, query, StringComparison.OrdinalIgnoreCase))
                   ?? tbs.FirstOrDefault(t =>
                       (t.Name?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0 ||
                       (t.FamilyName?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0)
                   ?? tbs[0];
        }

        public static ElementType? ResolveViewportType(Document doc, long? typeId, string? typeName)
        {
            if (typeId.HasValue && typeId.Value > 0) return doc.GetElement(ElementIdExtensions.FromLongId(typeId.Value)) as ElementType;
            if (string.IsNullOrWhiteSpace(typeName)) return null;

            string query = typeName!.Trim();
            var types = new FilteredElementCollector(doc)
                .OfClass(typeof(ElementType))
                .Cast<ElementType>()
                .Where(t => string.Equals(t.FamilyName, "Viewport", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(t.FamilyName, "Видовой экран", StringComparison.OrdinalIgnoreCase))
                .ToList();

            return types.FirstOrDefault(t => string.Equals(t.Name, query, StringComparison.OrdinalIgnoreCase))
                   ?? types.FirstOrDefault(t => (t.Name?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0);
        }

        public static ViewSchedule? ResolveSchedule(Document doc, long? scheduleId, string? scheduleName)
        {
            if (scheduleId.HasValue && scheduleId.Value > 0) return doc.GetElement(ElementIdExtensions.FromLongId(scheduleId.Value)) as ViewSchedule;
            if (string.IsNullOrWhiteSpace(scheduleName)) return null;

            string query = scheduleName!.Trim();
            var schedules = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewSchedule))
                .Cast<ViewSchedule>()
                .Where(s => !s.IsTitleblockRevisionSchedule && !s.IsInternalKeynoteSchedule)
                .ToList();

            return schedules.FirstOrDefault(s => string.Equals(s.Name, query, StringComparison.OrdinalIgnoreCase))
                   ?? schedules.FirstOrDefault(s => (s.Name?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0);
        }

        public static ViewFamilyType? ResolveViewFamilyType(Document doc, long? typeId, string? typeName, ViewFamily viewFamily)
        {
            if (typeId.HasValue && typeId.Value > 0) return doc.GetElement(ElementIdExtensions.FromLongId(typeId.Value)) as ViewFamilyType;

            var types = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().Where(t => t.ViewFamily == viewFamily).ToList();
            if (types.Count == 0) return null;
            if (string.IsNullOrWhiteSpace(typeName)) return types[0];

            string query = typeName!.Trim();
            return types.FirstOrDefault(t => string.Equals(t.Name, query, StringComparison.OrdinalIgnoreCase))
                   ?? types.FirstOrDefault(t => (t.Name?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0)
                   ?? types[0];
        }

        private static List<string>? CheckSheetLayoutWarnings(UvBoxMm? tbBox, List<SheetViewportInfo> viewports, List<SheetScheduleInfo>? schedules)
        {
            var warnings = new List<string>();
            if (tbBox != null)
            {
                foreach (var vp in viewports)
                {
                    if (vp.OutlineMm == null) continue;
                    if (vp.OutlineMm.MinU < tbBox.MinU - 1.0 || vp.OutlineMm.MaxU > tbBox.MaxU + 1.0 ||
                        vp.OutlineMm.MinV < tbBox.MinV - 1.0 || vp.OutlineMm.MaxV > tbBox.MaxV + 1.0)
                    {
                        warnings.Add($"Viewport {vp.ViewportId} ('{vp.ViewName}') extends outside the title block boundary.");
                    }
                }
            }

            for (int i = 0; i < viewports.Count; i++)
            {
                UvBoxMm? a = viewports[i].OutlineMm;
                if (a == null) continue;
                for (int j = i + 1; j < viewports.Count; j++)
                {
                    UvBoxMm? b = viewports[j].OutlineMm;
                    if (b == null) continue;
                    if (Math.Min(a.MaxU, b.MaxU) - Math.Max(a.MinU, b.MinU) > 1.0 &&
                        Math.Min(a.MaxV, b.MaxV) - Math.Max(a.MinV, b.MinV) > 1.0)
                    {
                        warnings.Add($"Viewport {viewports[i].ViewportId} ('{viewports[i].ViewName}') overlaps viewport {viewports[j].ViewportId} ('{viewports[j].ViewName}').");
                    }
                }

                if (schedules != null)
                {
                    foreach (var sch in schedules)
                    {
                        UvBoxMm? sb = sch.OutlineMm;
                        if (sb == null) continue;
                        if (Math.Min(a.MaxU, sb.MaxU) - Math.Max(a.MinU, sb.MinU) > 1.0 &&
                            Math.Min(a.MaxV, sb.MaxV) - Math.Max(a.MinV, sb.MinV) > 1.0)
                        {
                            warnings.Add($"Viewport {viewports[i].ViewportId} ('{viewports[i].ViewName}') overlaps schedule '{sch.ScheduleName}' ({sch.ScheduleInstanceId}).");
                        }
                    }
                }
            }

            return warnings.Count > 0 ? warnings : null;
        }
    }
}
