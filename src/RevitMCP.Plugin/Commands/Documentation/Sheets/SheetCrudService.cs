using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.Scripting;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Commands
{
    internal static class SheetCrudService
    {
        private const double FeetToMm = SheetInspectionService.FeetToMm;
        private const double MmToFeet = SheetInspectionService.MmToFeet;

        public static void ExecuteCreateSheet(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            FamilySymbol? titleBlock = SheetInspectionService.ResolveTitleBlock(doc, request.TitleBlockTypeId, request.TitleBlockName);
            ElementId tbId = titleBlock?.Id ?? ElementId.InvalidElementId;
            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, "Create sheet");

            var warnings = new List<WarningRecord>();
            var affected = new List<long>();
            ViewSheet created;

            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                created = ViewSheet.Create(doc, tbId);
                if (!string.IsNullOrWhiteSpace(request.SheetNumber)) created.SheetNumber = request.SheetNumber!.Trim();
                if (!string.IsNullOrWhiteSpace(request.SheetName)) created.Name = request.SheetName!.Trim();
                affected.Add(created.Id.ToLongId());

                if (request.Viewports != null && request.Viewports.Count > 0)
                {
                    doc.Regenerate();
                    List<long> placedIds = PlaceViewportsInOpenTransaction(doc, created, request.Viewports, request.WorkAreaMm, request.AutoLayout, out string? batchErr);
                    if (batchErr != null)
                    {
                        tx.RollBack();
                        result.Success = false;
                        result.ErrorMessage = batchErr;
                        return;
                    }
                    affected.AddRange(placedIds);
                    if (placedIds.Count > 0) result.ViewportId = placedIds[placedIds.Count - 1];
                }

                tx.Commit();
                warnings.AddRange(tx.CapturedWarnings);
            }

            SheetInspectionService.PopulateSheetInfo(doc, created, result);
            result.AffectedElementIds = affected;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = request.Viewports != null && request.Viewports.Count > 0
                ? $"Created sheet '{created.SheetNumber} - {created.Name}' (ID {created.Id.ToLongId()}) and placed {request.Viewports.Count} viewport(s)."
                : $"Created sheet '{created.SheetNumber} - {created.Name}' (ID {created.Id.ToLongId()}).";
        }

        public static void ExecutePlaceViewport(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            ViewSheet? sheet = SheetInspectionService.ResolveSheet(doc, request.SheetId, request.SheetNumber, out string? sheetErr);
            if (sheet == null)
            {
                result.Success = false;
                result.ErrorMessage = sheetErr ?? "Target sheet not found.";
                return;
            }

            List<ViewportPlacementSpec> specs;
            if (request.Viewports != null && request.Viewports.Count > 0)
            {
                specs = request.Viewports;
            }
            else
            {
                if (!request.ViewId.HasValue || request.ViewId.Value <= 0)
                {
                    result.Success = false;
                    result.ErrorMessage = "viewId (or viewports[]) is required for action 'place_viewport'.";
                    return;
                }

                specs = new List<ViewportPlacementSpec>
                {
                    new ViewportPlacementSpec
                    {
                        ViewId = request.ViewId.Value,
                        PositionMm = request.PositionMm,
                        AutoLayout = request.AutoLayout,
                        WorkAreaMm = request.WorkAreaMm,
                        ViewportTypeId = request.ViewportTypeId,
                        ViewportTypeName = request.ViewportTypeName
                    }
                };
            }

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName, request.ActionSummary, specs.Count > 1 ? "Place viewports on sheet" : "Place viewport on sheet");

            var warnings = new List<WarningRecord>();
            List<long> placedIds;

            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                placedIds = PlaceViewportsInOpenTransaction(doc, sheet, specs, request.WorkAreaMm, request.AutoLayout, out string? err);
                if (err != null)
                {
                    tx.RollBack();
                    result.Success = false;
                    result.ErrorMessage = err;
                    return;
                }

                tx.Commit();
                warnings.AddRange(tx.CapturedWarnings);
            }

            SheetInspectionService.PopulateSheetInfo(doc, sheet, result);
            if (placedIds.Count > 0) result.ViewportId = placedIds[placedIds.Count - 1];
            if (specs.Count == 1)
            {
                View? v = doc.GetElement(ElementIdExtensions.FromLongId(specs[0].ViewId)) as View;
                result.ViewId = specs[0].ViewId;
                result.ViewName = v?.Name;
                result.Message = $"Placed view '{v?.Name}' on sheet '{sheet.SheetNumber}' as viewport {result.ViewportId}.";
            }
            else
            {
                result.Message = $"Placed {placedIds.Count} viewport(s) on sheet '{sheet.SheetNumber}'.";
            }

            result.AffectedElementIds = placedIds;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
        }

        public static void ExecutePlaceSchedule(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            ViewSheet? sheet = SheetInspectionService.ResolveSheet(doc, request.SheetId, request.SheetNumber, out string? sheetErr);
            if (sheet == null) { result.Success = false; result.ErrorMessage = sheetErr ?? "Target sheet not found."; return; }

            ViewSchedule? schedule = SheetInspectionService.ResolveSchedule(doc, request.ScheduleId, request.ScheduleName);
            if (schedule == null) { result.Success = false; result.ErrorMessage = "Target ViewSchedule not found."; return; }

            UvBoxMm? tbBox = SheetInspectionService.GetTitleBlockOutlineMm(doc, sheet);
            XYZ pt = request.PositionMm != null
                ? new XYZ(request.PositionMm.U * MmToFeet, request.PositionMm.V * MmToFeet, 0)
                : (tbBox != null ? new XYZ((tbBox.MinU + 25.0) * MmToFeet, (tbBox.MaxV - 25.0) * MmToFeet, 0) : XYZ.Zero);

            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, "Place schedule on sheet");
            var warnings = new List<WarningRecord>();
            ScheduleSheetInstance inst;

            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                inst = ScheduleSheetInstance.Create(doc, sheet.Id, schedule.Id, pt);
                tx.Commit();
                warnings.AddRange(tx.CapturedWarnings);
            }

            result.SheetId = sheet.Id.ToLongId();
            result.SheetNumber = sheet.SheetNumber;
            result.SheetName = sheet.Name;
            result.ViewId = schedule.Id.ToLongId();
            result.ViewName = schedule.Name;
            result.ScheduleInstanceId = inst.Id.ToLongId();
            result.AffectedElementIds = new List<long> { inst.Id.ToLongId() };
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Placed schedule '{schedule.Name}' on sheet '{sheet.SheetNumber}' (instance ID {inst.Id.ToLongId()}).";
        }

        public static void ExecuteMoveViewport(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            List<ViewportMoveSpec> moves;
            if (request.Moves != null && request.Moves.Count > 0)
            {
                moves = request.Moves;
            }
            else
            {
                if (!request.ViewportId.HasValue || request.ViewportId.Value <= 0)
                { result.Success = false; result.ErrorMessage = "viewportId (or moves[]) is required for action 'move_viewport'."; return; }
                if (request.PositionMm == null)
                { result.Success = false; result.ErrorMessage = "positionMm (or moves[]) is required for action 'move_viewport'."; return; }

                moves = new List<ViewportMoveSpec> { new ViewportMoveSpec { ViewportId = request.ViewportId.Value, PositionMm = request.PositionMm } };
            }

            var resolved = new List<(Viewport Vp, UvPointMm Pos)>(moves.Count);
            foreach (ViewportMoveSpec m in moves)
            {
                if (m == null || m.ViewportId <= 0 || m.PositionMm == null)
                { result.Success = false; result.ErrorMessage = "Each move item requires viewportId and positionMm."; return; }
                if (doc.GetElement(ElementIdExtensions.FromLongId(m.ViewportId)) is not Viewport vp)
                { result.Success = false; result.ErrorMessage = $"Viewport {m.ViewportId} not found."; return; }
                resolved.Add((vp, m.PositionMm));
            }

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName, request.ActionSummary, resolved.Count > 1 ? "Move viewports" : "Move viewport");

            var warnings = new List<WarningRecord>();
            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                foreach (var (vp, pos) in resolved) vp.SetBoxCenter(new XYZ(pos.U * MmToFeet, pos.V * MmToFeet, 0));
                tx.Commit();
                warnings.AddRange(tx.CapturedWarnings);
            }

            if (doc.GetElement(resolved[0].Vp.SheetId) is ViewSheet sheet) SheetInspectionService.PopulateSheetInfo(doc, sheet, result);
            result.ViewportId = resolved[resolved.Count - 1].Vp.Id.ToLongId();
            result.AffectedElementIds = resolved.Select(r => r.Vp.Id.ToLongId()).ToList();
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = resolved.Count == 1
                ? $"Moved viewport {resolved[0].Vp.Id.ToLongId()} to ({resolved[0].Pos.U:0.#}, {resolved[0].Pos.V:0.#}) mm."
                : $"Moved {resolved.Count} viewport(s) in one transaction.";
        }

        public static void ExecuteAlignViewports(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            if (request.ViewportIds == null || request.ViewportIds.Count < 2)
            { result.Success = false; result.ErrorMessage = "viewportIds with at least 2 viewport IDs is required for action 'align_viewports'."; return; }

            var vps = request.ViewportIds.Distinct().Select(id => doc.GetElement(ElementIdExtensions.FromLongId(id)) as Viewport).Where(vp => vp != null).Cast<Viewport>().ToList();
            if (vps.Count < 2) { result.Success = false; result.ErrorMessage = "At least 2 valid Viewports are required for 'align_viewports'."; return; }

            string align = request.AlignMode?.Trim().ToLowerInvariant() ?? "top";
            Outline anchorOutline = vps[0].GetBoxOutline();
            XYZ anchorCenter = vps[0].GetBoxCenter();

            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, "Align viewports");
            var warnings = new List<WarningRecord>();
            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                for (int i = 1; i < vps.Count; i++)
                {
                    Viewport vp = vps[i];
                    Outline o = vp.GetBoxOutline();
                    XYZ c = vp.GetBoxCenter();
                    double dx = 0, dy = 0;

                    switch (align)
                    {
                        case "left": dx = anchorOutline.MinimumPoint.X - o.MinimumPoint.X; break;
                        case "right": dx = anchorOutline.MaximumPoint.X - o.MaximumPoint.X; break;
                        case "bottom": dy = anchorOutline.MinimumPoint.Y - o.MinimumPoint.Y; break;
                        case "center_x": dx = anchorCenter.X - c.X; break;
                        case "center_y": dy = anchorCenter.Y - c.Y; break;
                        default: dy = anchorOutline.MaximumPoint.Y - o.MaximumPoint.Y; break;
                    }

                    vp.SetBoxCenter(new XYZ(c.X + dx, c.Y + dy, c.Z));
                }

                tx.Commit();
                warnings.AddRange(tx.CapturedWarnings);
            }

            if (doc.GetElement(vps[0].SheetId) is ViewSheet sheet) SheetInspectionService.PopulateSheetInfo(doc, sheet, result);
            result.AffectedElementIds = vps.Select(v => v.Id.ToLongId()).ToList();
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Aligned {vps.Count} viewport(s) by '{align}'.";
        }

        private static List<long> PlaceViewportsInOpenTransaction(
            Document doc,
            ViewSheet sheet,
            List<ViewportPlacementSpec> specs,
            UvBoxMm? defaultWorkArea,
            string? defaultAutoLayout,
            out string? error)
        {
            error = null;
            var placedIds = new List<long>(specs.Count);
            UvBoxMm? tbBox = SheetInspectionService.GetTitleBlockOutlineMm(doc, sheet);

            var occupied = new List<UvBoxMm>();
            foreach (var vp in SheetInspectionService.CollectSheetViewports(doc, sheet))
                if (vp.OutlineMm != null) occupied.Add(vp.OutlineMm);
            foreach (var sch in SheetInspectionService.CollectSheetSchedules(doc, sheet))
                if (sch.OutlineMm != null) occupied.Add(sch.OutlineMm);

            foreach (ViewportPlacementSpec spec in specs)
            {
                if (spec == null || spec.ViewId <= 0) { error = "Each viewport placement spec must specify a positive viewId."; return placedIds; }
                if (doc.GetElement(ElementIdExtensions.FromLongId(spec.ViewId)) is not View view) { error = $"View {spec.ViewId} not found."; return placedIds; }
                if (!Viewport.CanAddViewToSheet(doc, sheet.Id, view.Id))
                {
                    error = $"View '{view.Name}' (ID {view.Id.ToLongId()}) cannot be added to sheet '{sheet.SheetNumber}' (it may already be placed on another sheet or is a template/schedule).";
                    return placedIds;
                }

                UvBoxMm workArea = spec.WorkAreaMm ?? defaultWorkArea ?? tbBox ?? new UvBoxMm { MinU = 0, MinV = 0, MaxU = 420, MaxV = 297 };
                XYZ initialPt = spec.PositionMm != null
                    ? new XYZ(spec.PositionMm.U * MmToFeet, spec.PositionMm.V * MmToFeet, 0)
                    : new XYZ(((workArea.MinU + workArea.MaxU) * 0.5) * MmToFeet, ((workArea.MinV + workArea.MaxV) * 0.5) * MmToFeet, 0);

                Viewport vp = Viewport.Create(doc, sheet.Id, view.Id, initialPt);
                ElementType? vpType = SheetInspectionService.ResolveViewportType(doc, spec.ViewportTypeId, spec.ViewportTypeName);
                if (vpType != null && vp.GetTypeId() != vpType.Id)
                {
                    try { vp.ChangeTypeId(vpType.Id); }
                    catch (Exception caughtEx) { ExceptionTrace.Log(nameof(SheetCrudService), caughtEx); }
                }

                doc.Regenerate();
                Outline o = vp.GetBoxOutline();
                if (spec.PositionMm == null)
                {
                    double wMm = (o.MaximumPoint.X - o.MinimumPoint.X) * FeetToMm;
                    double hMm = (o.MaximumPoint.Y - o.MinimumPoint.Y) * FeetToMm;
                    string? mode = !string.IsNullOrWhiteSpace(spec.AutoLayout) ? spec.AutoLayout : defaultAutoLayout;
                    UvPointMm centerMm = SheetLayoutMath.FindViewportCenter(workArea, occupied, wMm, hMm, mode);
                    vp.SetBoxCenter(new XYZ(centerMm.U * MmToFeet, centerMm.V * MmToFeet, 0));
                    doc.Regenerate();
                    o = vp.GetBoxOutline();
                }

                occupied.Add(new UvBoxMm
                {
                    MinU = Math.Round(o.MinimumPoint.X * FeetToMm, 1),
                    MinV = Math.Round(o.MinimumPoint.Y * FeetToMm, 1),
                    MaxU = Math.Round(o.MaximumPoint.X * FeetToMm, 1),
                    MaxV = Math.Round(o.MaximumPoint.Y * FeetToMm, 1)
                });
                placedIds.Add(vp.Id.ToLongId());
            }

            return placedIds;
        }
    }
}
