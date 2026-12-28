using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Failures;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Scripting;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Commands
{
    public class ManageSheetsHandler
    {
        private const double FeetToMm = 304.8;
        private const double MmToFeet = 1.0 / 304.8;

        public ManageSheetsResult Execute(UIApplication app, ManageSheetsRequest request)
            => Execute(app, request, null);

        public ManageSheetsResult Execute(UIApplication app, ManageSheetsRequest request, Document? docOverride)
        {
            if (app == null) throw new ArgumentNullException(nameof(app));
            if (request == null) throw new ArgumentNullException(nameof(request));

            Document? doc = docOverride ?? app.ActiveUIDocument?.Document;
            if (doc == null)
            {
                return new ManageSheetsResult { Success = false, ErrorMessage = "No active document found in Revit." };
            }

            string action = request.Action?.Trim().ToLowerInvariant() ?? "inspect";
            var result = new ManageSheetsResult { Action = action };

            try
            {
                switch (action)
                {
                    case "inspect":
                        ExecuteInspect(doc, request, result);
                        break;

                    case "create_sheet":
                        ExecuteCreateSheet(doc, request, result);
                        break;

                    case "place_viewport":
                        ExecutePlaceViewport(doc, request, result);
                        break;

                    case "place_schedule":
                        ExecutePlaceSchedule(doc, request, result);
                        break;

                    case "move_viewport":
                        ExecuteMoveViewport(doc, request, result);
                        break;

                    case "align_viewports":
                        ExecuteAlignViewports(doc, request, result);
                        break;

                    case "duplicate_view":
                        ExecuteDuplicateView(doc, request, result);
                        break;

                    case "set_crop":
                        ExecuteSetCrop(doc, request, result);
                        break;

                    case "create_section":
                        ExecuteCreateSection(doc, request, result);
                        break;

                    case "create_callout":
                        ExecuteCreateCallout(doc, request, result);
                        break;

                    case "create_3d_view":
                        ExecuteCreate3DView(doc, request, result);
                        break;

                    case "set_3d_view":
                        ExecuteSet3DView(doc, request, result);
                        break;

                    default:
                        result.Success = false;
                        result.ErrorMessage = $"Unknown action '{request.Action}'. Supported: inspect, create_sheet, place_viewport, place_schedule, move_viewport, align_viewports, duplicate_view, set_crop, create_section, create_callout, create_3d_view, set_3d_view.";
                        break;
                }
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorMessage = $"{ex.GetType().Name}: {ex.Message}";
            }

            return result;
        }

        private static void ExecuteInspect(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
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

        private static void ExecuteCreateSheet(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            FamilySymbol? titleBlock = ResolveTitleBlock(doc, request.TitleBlockTypeId, request.TitleBlockName);
            ElementId tbId = titleBlock?.Id ?? ElementId.InvalidElementId;

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                "Create sheet");

            var warnings = new List<WarningRecord>();
            var affected = new List<long>();
            ViewSheet created;
            string? batchErr = null;

            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

                created = ViewSheet.Create(doc, tbId);
                if (!string.IsNullOrWhiteSpace(request.SheetNumber))
                {
                    created.SheetNumber = request.SheetNumber!.Trim();
                }
                if (!string.IsNullOrWhiteSpace(request.SheetName))
                {
                    created.Name = request.SheetName!.Trim();
                }

                affected.Add(created.Id.ToLongId());

                if (request.Viewports != null && request.Viewports.Count > 0)
                {
                    doc.Regenerate();
                    List<long> placedIds = PlaceViewportsInOpenTransaction(doc, created, request.Viewports, request.WorkAreaMm, request.AutoLayout, out batchErr);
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
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            PopulateSheetInfo(doc, created, result);
            result.AffectedElementIds = affected;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = request.Viewports != null && request.Viewports.Count > 0
                ? $"Created sheet '{created.SheetNumber} - {created.Name}' (ID {created.Id.ToLongId()}) and placed {request.Viewports.Count} viewport(s)."
                : $"Created sheet '{created.SheetNumber} - {created.Name}' (ID {created.Id.ToLongId()}).";
        }

        private static void ExecutePlaceViewport(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            ViewSheet? sheet = ResolveSheet(doc, request.SheetId, request.SheetNumber, out string? sheetErr);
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
                request.TransactionName,
                request.ActionSummary,
                specs.Count > 1 ? "Place viewports on sheet" : "Place viewport on sheet");

            var warnings = new List<WarningRecord>();
            List<long> placedIds;

            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

                placedIds = PlaceViewportsInOpenTransaction(doc, sheet, specs, request.WorkAreaMm, request.AutoLayout, out string? err);
                if (err != null)
                {
                    tx.RollBack();
                    result.Success = false;
                    result.ErrorMessage = err;
                    return;
                }

                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            PopulateSheetInfo(doc, sheet, result);
            if (placedIds.Count > 0)
            {
                result.ViewportId = placedIds[placedIds.Count - 1];
            }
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
            UvBoxMm? tbBox = GetTitleBlockOutlineMm(doc, sheet);

            // Track occupied boxes (existing viewports + existing schedules + newly placed viewports in this batch)
            var occupied = new List<UvBoxMm>();
            foreach (var vp in CollectSheetViewports(doc, sheet))
            {
                if (vp.OutlineMm != null) occupied.Add(vp.OutlineMm);
            }
            foreach (var sch in CollectSheetSchedules(doc, sheet))
            {
                if (sch.OutlineMm != null) occupied.Add(sch.OutlineMm);
            }

            foreach (ViewportPlacementSpec spec in specs)
            {
                if (spec == null || spec.ViewId <= 0)
                {
                    error = "Each viewport placement spec must specify a positive viewId.";
                    return placedIds;
                }

                if (doc.GetElement(ElementIdExtensions.FromLongId(spec.ViewId)) is not View view)
                {
                    error = $"View {spec.ViewId} not found.";
                    return placedIds;
                }

                if (!Viewport.CanAddViewToSheet(doc, sheet.Id, view.Id))
                {
                    error = $"View '{view.Name}' (ID {view.Id.ToLongId()}) cannot be added to sheet '{sheet.SheetNumber}' (it may already be placed on another sheet or is a template/schedule).";
                    return placedIds;
                }

                UvBoxMm workArea = spec.WorkAreaMm
                    ?? defaultWorkArea
                    ?? tbBox
                    ?? new UvBoxMm { MinU = 0, MinV = 0, MaxU = 420, MaxV = 297 };

                XYZ initialPt = spec.PositionMm != null
                    ? new XYZ(spec.PositionMm.U * MmToFeet, spec.PositionMm.V * MmToFeet, 0)
                    : new XYZ(((workArea.MinU + workArea.MaxU) * 0.5) * MmToFeet,
                              ((workArea.MinV + workArea.MaxV) * 0.5) * MmToFeet, 0);

                Viewport vp = Viewport.Create(doc, sheet.Id, view.Id, initialPt);
                ElementType? vpType = ResolveViewportType(doc, spec.ViewportTypeId, spec.ViewportTypeName);
                if (vpType != null && vp.GetTypeId() != vpType.Id)
                {
                    try { vp.ChangeTypeId(vpType.Id); } catch { }
                }

                doc.Regenerate();
                Outline o = vp.GetBoxOutline();
                double wMm = (o.MaximumPoint.X - o.MinimumPoint.X) * FeetToMm;
                double hMm = (o.MaximumPoint.Y - o.MinimumPoint.Y) * FeetToMm;

                if (spec.PositionMm == null)
                {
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

        private static void ExecutePlaceSchedule(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            ViewSheet? sheet = ResolveSheet(doc, request.SheetId, request.SheetNumber, out string? sheetErr);
            if (sheet == null)
            {
                result.Success = false;
                result.ErrorMessage = sheetErr ?? "Target sheet not found.";
                return;
            }

            ViewSchedule? schedule = ResolveSchedule(doc, request.ScheduleId, request.ScheduleName);
            if (schedule == null)
            {
                result.Success = false;
                result.ErrorMessage = "Target ViewSchedule not found.";
                return;
            }

            UvBoxMm? tbBox = GetTitleBlockOutlineMm(doc, sheet);
            XYZ pt = request.PositionMm != null
                ? new XYZ(request.PositionMm.U * MmToFeet, request.PositionMm.V * MmToFeet, 0)
                : (tbBox != null
                    ? new XYZ((tbBox.MinU + 25.0) * MmToFeet, (tbBox.MaxV - 25.0) * MmToFeet, 0)
                    : XYZ.Zero);

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                "Place schedule on sheet");

            var warnings = new List<WarningRecord>();
            ScheduleSheetInstance inst;

            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

                inst = ScheduleSheetInstance.Create(doc, sheet.Id, schedule.Id, pt);

                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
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

        private static void ExecuteMoveViewport(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            List<ViewportMoveSpec> moves;
            if (request.Moves != null && request.Moves.Count > 0)
            {
                moves = request.Moves;
            }
            else
            {
                if (!request.ViewportId.HasValue || request.ViewportId.Value <= 0)
                {
                    result.Success = false;
                    result.ErrorMessage = "viewportId (or moves[]) is required for action 'move_viewport'.";
                    return;
                }
                if (request.PositionMm == null)
                {
                    result.Success = false;
                    result.ErrorMessage = "positionMm (or moves[]) is required for action 'move_viewport'.";
                    return;
                }

                moves = new List<ViewportMoveSpec>
                {
                    new ViewportMoveSpec { ViewportId = request.ViewportId.Value, PositionMm = request.PositionMm }
                };
            }

            var resolved = new List<(Viewport Vp, UvPointMm Pos)>(moves.Count);
            foreach (ViewportMoveSpec m in moves)
            {
                if (m == null || m.ViewportId <= 0 || m.PositionMm == null)
                {
                    result.Success = false;
                    result.ErrorMessage = "Each move item requires viewportId and positionMm.";
                    return;
                }
                if (doc.GetElement(ElementIdExtensions.FromLongId(m.ViewportId)) is not Viewport vp)
                {
                    result.Success = false;
                    result.ErrorMessage = $"Viewport {m.ViewportId} not found.";
                    return;
                }
                resolved.Add((vp, m.PositionMm));
            }

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                resolved.Count > 1 ? "Move viewports" : "Move viewport");

            var warnings = new List<WarningRecord>();
            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

                foreach (var (vp, pos) in resolved)
                {
                    vp.SetBoxCenter(new XYZ(pos.U * MmToFeet, pos.V * MmToFeet, 0));
                }

                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            if (doc.GetElement(resolved[0].Vp.SheetId) is ViewSheet sheet)
            {
                PopulateSheetInfo(doc, sheet, result);
            }
            result.ViewportId = resolved[resolved.Count - 1].Vp.Id.ToLongId();
            result.AffectedElementIds = resolved.Select(r => r.Vp.Id.ToLongId()).ToList();
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = resolved.Count == 1
                ? $"Moved viewport {resolved[0].Vp.Id.ToLongId()} to ({resolved[0].Pos.U:0.#}, {resolved[0].Pos.V:0.#}) mm."
                : $"Moved {resolved.Count} viewport(s) in one transaction.";
        }

        private static void ExecuteAlignViewports(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            if (request.ViewportIds == null || request.ViewportIds.Count < 2)
            {
                result.Success = false;
                result.ErrorMessage = "viewportIds with at least 2 viewport IDs is required for action 'align_viewports'.";
                return;
            }

            var vps = request.ViewportIds
                .Distinct()
                .Select(id => doc.GetElement(ElementIdExtensions.FromLongId(id)) as Viewport)
                .Where(vp => vp != null)
                .Cast<Viewport>()
                .ToList();

            if (vps.Count < 2)
            {
                result.Success = false;
                result.ErrorMessage = "At least 2 valid Viewports are required for 'align_viewports'.";
                return;
            }

            string align = request.AlignMode?.Trim().ToLowerInvariant() ?? "top";
            Outline anchorOutline = vps[0].GetBoxOutline();
            XYZ anchorCenter = vps[0].GetBoxCenter();

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                "Align viewports");

            var warnings = new List<WarningRecord>();
            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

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
                        default: dy = anchorOutline.MaximumPoint.Y - o.MaximumPoint.Y; break; // top
                    }

                    vp.SetBoxCenter(new XYZ(c.X + dx, c.Y + dy, c.Z));
                }

                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            if (doc.GetElement(vps[0].SheetId) is ViewSheet sheet)
            {
                PopulateSheetInfo(doc, sheet, result);
            }
            result.AffectedElementIds = vps.Select(v => v.Id.ToLongId()).ToList();
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Aligned {vps.Count} viewport(s) by '{align}'.";
        }

        private static void ExecuteDuplicateView(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            View? source = ResolveView(doc, request.ViewId, out string? err);
            if (source == null)
            {
                result.Success = false;
                result.ErrorMessage = err ?? "Source view not found.";
                return;
            }

            ViewDuplicateOption dupOpt = ParseDuplicateOption(request.DuplicateOption);
            if (!source.CanViewBeDuplicated(dupOpt))
            {
                result.Success = false;
                result.ErrorMessage = $"View '{source.Name}' cannot be duplicated with option '{dupOpt}'.";
                return;
            }

            View? template = ResolveViewTemplate(doc, request.ViewTemplateId, request.ViewTemplateName);

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                "Duplicate view");

            var warnings = new List<WarningRecord>();
            View? duplicated = null;

            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

                ElementId newId = source.Duplicate(dupOpt);
                duplicated = doc.GetElement(newId) as View;
                if (duplicated != null)
                {
                    if (!string.IsNullOrWhiteSpace(request.NewViewName))
                    {
                        duplicated.Name = request.NewViewName!.Trim();
                    }
                    if (template != null)
                    {
                        duplicated.ViewTemplateId = template.Id;
                    }
                    ApplyCropToView(doc, duplicated, request);
                }

                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            if (duplicated == null)
            {
                result.Success = false;
                result.ErrorMessage = "Failed to duplicate view.";
                return;
            }

            result.ViewId = duplicated.Id.ToLongId();
            result.ViewName = duplicated.Name;
            result.CropBoxMm = GetViewCropBoxMm(duplicated);
            result.AffectedElementIds = new List<long> { duplicated.Id.ToLongId() };
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Duplicated view '{source.Name}' -> '{duplicated.Name}' (ID {duplicated.Id.ToLongId()}).";
        }

        private static void ExecuteSetCrop(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            View? view = ResolveView(doc, request.ViewId, out string? err);
            if (view == null)
            {
                result.Success = false;
                result.ErrorMessage = err ?? "Target view not found.";
                return;
            }

            View? template = ResolveViewTemplate(doc, request.ViewTemplateId, request.ViewTemplateName);

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                "Update view crop");

            var warnings = new List<WarningRecord>();

            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

                if (template != null)
                {
                    view.ViewTemplateId = template.Id;
                }

                ApplyCropToView(doc, view, request);

                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            result.ViewId = view.Id.ToLongId();
            result.ViewName = view.Name;
            result.CropBoxMm = GetViewCropBoxMm(view);
            result.AffectedElementIds = new List<long> { view.Id.ToLongId() };
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Updated crop/template settings on view '{view.Name}' (ID {view.Id.ToLongId()}).";
        }

        private static void ApplyCropToView(Document doc, View view, ManageSheetsRequest request)
        {
            if (request.CropBoxActive.HasValue)
            {
                view.CropBoxActive = request.CropBoxActive.Value;
            }
            if (request.CropBoxVisible.HasValue)
            {
                view.CropBoxVisible = request.CropBoxVisible.Value;
            }

            if (request.CropMinMm != null && request.CropMaxMm != null)
            {
                BoundingBoxXYZ crop = view.CropBox;
                double minU = Math.Min(request.CropMinMm.U, request.CropMaxMm.U) * MmToFeet;
                double maxU = Math.Max(request.CropMinMm.U, request.CropMaxMm.U) * MmToFeet;
                double minV = Math.Min(request.CropMinMm.V, request.CropMaxMm.V) * MmToFeet;
                double maxV = Math.Max(request.CropMinMm.V, request.CropMaxMm.V) * MmToFeet;
                crop.Min = new XYZ(minU, minV, crop.Min.Z);
                crop.Max = new XYZ(maxU, maxV, crop.Max.Z);
                view.CropBoxActive = true;
                view.CropBox = crop;
            }
            else if (request.ElementIds != null && request.ElementIds.Count > 0)
            {
                BoundingBoxXYZ crop = view.CropBox;
                Transform inv = crop.Transform.Inverse;
                double minX = double.MaxValue, minY = double.MaxValue;
                double maxX = double.MinValue, maxY = double.MinValue;
                bool found = false;

                foreach (long rawId in request.ElementIds.Distinct())
                {
                    Element? elem = doc.GetElement(ElementIdExtensions.FromLongId(rawId));
                    BoundingBoxXYZ? bb = elem?.get_BoundingBox(view) ?? elem?.get_BoundingBox(null);
                    if (bb == null) continue;

                    double[] xs = { bb.Min.X, bb.Max.X };
                    double[] ys = { bb.Min.Y, bb.Max.Y };
                    double[] zs = { bb.Min.Z, bb.Max.Z };
                    foreach (double x in xs)
                    foreach (double y in ys)
                    foreach (double z in zs)
                    {
                        XYZ local = inv.OfPoint(new XYZ(x, y, z));
                        if (local.X < minX) minX = local.X;
                        if (local.X > maxX) maxX = local.X;
                        if (local.Y < minY) minY = local.Y;
                        if (local.Y > maxY) maxY = local.Y;
                        found = true;
                    }
                }

                if (found)
                {
                    double marginFt = Math.Max(0, request.MarginMm) * MmToFeet;
                    crop.Min = new XYZ(minX - marginFt, minY - marginFt, crop.Min.Z);
                    crop.Max = new XYZ(maxX + marginFt, maxY + marginFt, crop.Max.Z);
                    view.CropBoxActive = true;
                    view.CropBox = crop;
                }
            }
        }

        private static UvBoxMm? GetViewCropBoxMm(View view)
        {
            try
            {
                BoundingBoxXYZ? crop = view.CropBox;
                if (crop == null) return null;
                return new UvBoxMm
                {
                    MinU = Math.Round(crop.Min.X * FeetToMm, 1),
                    MinV = Math.Round(crop.Min.Y * FeetToMm, 1),
                    MaxU = Math.Round(crop.Max.X * FeetToMm, 1),
                    MaxV = Math.Round(crop.Max.Y * FeetToMm, 1)
                };
            }
            catch
            {
                return null;
            }
        }

        private static void ExecuteCreateSection(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            if (request.StartMm == null || request.EndMm == null)
            {
                result.Success = false;
                result.ErrorMessage = "startMm and endMm are required for action 'create_section'.";
                return;
            }

            ViewFamily targetFamily = request.AsDetail ? ViewFamily.Detail : ViewFamily.Section;
            ViewFamilyType? vft = ResolveViewFamilyType(doc, request.ViewFamilyTypeId, request.ViewFamilyTypeName, targetFamily);
            if (vft == null)
            {
                result.Success = false;
                result.ErrorMessage = $"No ViewFamilyType found for {targetFamily}.";
                return;
            }

            XYZ p0 = new XYZ(request.StartMm.X * MmToFeet, request.StartMm.Y * MmToFeet, request.StartMm.Z * MmToFeet);
            XYZ p1 = new XYZ(request.EndMm.X * MmToFeet, request.EndMm.Y * MmToFeet, request.EndMm.Z * MmToFeet);

            XYZ horiz = new XYZ(p1.X - p0.X, p1.Y - p0.Y, 0);
            double width = horiz.GetLength();
            if (width < 0.1)
            {
                result.Success = false;
                result.ErrorMessage = "Section line between startMm and endMm is too short.";
                return;
            }

            XYZ basisX = horiz.Normalize();
            XYZ basisY = XYZ.BasisZ;
            XYZ basisZ = basisX.CrossProduct(basisY).Normalize();

            if (request.FlipDirection)
            {
                basisX = -basisX;
                basisZ = -basisZ;
            }

            double minZFt = request.MinZMm.HasValue ? request.MinZMm.Value * MmToFeet : Math.Min(p0.Z, p1.Z) - 1000.0 * MmToFeet;
            double maxZFt = request.MaxZMm.HasValue ? request.MaxZMm.Value * MmToFeet : Math.Max(p0.Z, p1.Z) + 4000.0 * MmToFeet;
            if (maxZFt <= minZFt + 0.1)
            {
                maxZFt = minZFt + 4000.0 * MmToFeet;
            }

            double midZ = (minZFt + maxZFt) * 0.5;
            double halfHeight = (maxZFt - minZFt) * 0.5;
            double halfWidth = width * 0.5;
            double depthFt = Math.Max(100.0, request.DepthMm) * MmToFeet;

            XYZ origin = new XYZ((p0.X + p1.X) * 0.5, (p0.Y + p1.Y) * 0.5, midZ);
            Transform t = Transform.Identity;
            t.Origin = origin;
            t.BasisX = basisX;
            t.BasisY = basisY;
            t.BasisZ = basisZ;

            var sectionBox = new BoundingBoxXYZ
            {
                Transform = t,
                Min = new XYZ(-halfWidth, -halfHeight, 0),
                Max = new XYZ(halfWidth, halfHeight, depthFt)
            };

            View? template = ResolveViewTemplate(doc, request.ViewTemplateId, request.ViewTemplateName);

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                request.AsDetail ? "Create detail view" : "Create section view");

            var warnings = new List<WarningRecord>();
            ViewSection created;

            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

                created = request.AsDetail
                    ? ViewSection.CreateDetail(doc, vft.Id, sectionBox)
                    : ViewSection.CreateSection(doc, vft.Id, sectionBox);

                if (!string.IsNullOrWhiteSpace(request.NewViewName))
                {
                    created.Name = request.NewViewName!.Trim();
                }
                if (template != null)
                {
                    created.ViewTemplateId = template.Id;
                }

                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            result.ViewId = created.Id.ToLongId();
            result.ViewName = created.Name;
            result.AffectedElementIds = new List<long> { created.Id.ToLongId() };
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Created {(request.AsDetail ? "detail" : "section")} view '{created.Name}' (ID {created.Id.ToLongId()}).";
        }

        private static void ExecuteCreateCallout(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            View? parentView = ResolveView(doc, request.ViewId, out string? err);
            if (parentView == null)
            {
                result.Success = false;
                result.ErrorMessage = err ?? "Parent view not found.";
                return;
            }

            ViewFamily defaultFamily = parentView is ViewPlan ? ViewFamily.FloorPlan : ViewFamily.Detail;
            ViewFamilyType? vft = ResolveViewFamilyType(doc, request.ViewFamilyTypeId, request.ViewFamilyTypeName, defaultFamily)
                ?? ResolveViewFamilyType(doc, null, null, ViewFamily.Detail);
            if (vft == null)
            {
                result.Success = false;
                result.ErrorMessage = "No compatible ViewFamilyType found for callout.";
                return;
            }

            XYZ? pt1 = null;
            XYZ? pt2 = null;

            if (request.CropMinMm != null && request.CropMaxMm != null)
            {
                pt1 = new XYZ(request.CropMinMm.U * MmToFeet, request.CropMinMm.V * MmToFeet, parentView.Origin.Z);
                pt2 = new XYZ(request.CropMaxMm.U * MmToFeet, request.CropMaxMm.V * MmToFeet, parentView.Origin.Z);
            }
            else if (request.StartMm != null && request.EndMm != null)
            {
                pt1 = new XYZ(request.StartMm.X * MmToFeet, request.StartMm.Y * MmToFeet, request.StartMm.Z * MmToFeet);
                pt2 = new XYZ(request.EndMm.X * MmToFeet, request.EndMm.Y * MmToFeet, request.EndMm.Z * MmToFeet);
            }
            else if (request.ElementIds != null && request.ElementIds.Count > 0)
            {
                double minX = double.MaxValue, minY = double.MaxValue;
                double maxX = double.MinValue, maxY = double.MinValue;
                bool found = false;

                foreach (long rawId in request.ElementIds.Distinct())
                {
                    Element? elem = doc.GetElement(ElementIdExtensions.FromLongId(rawId));
                    BoundingBoxXYZ? bb = elem?.get_BoundingBox(parentView) ?? elem?.get_BoundingBox(null);
                    if (bb == null) continue;
                    if (bb.Min.X < minX) minX = bb.Min.X;
                    if (bb.Min.Y < minY) minY = bb.Min.Y;
                    if (bb.Max.X > maxX) maxX = bb.Max.X;
                    if (bb.Max.Y > maxY) maxY = bb.Max.Y;
                    found = true;
                }

                if (found)
                {
                    double marginFt = Math.Max(0, request.MarginMm) * MmToFeet;
                    pt1 = new XYZ(minX - marginFt, minY - marginFt, parentView.Origin.Z);
                    pt2 = new XYZ(maxX + marginFt, maxY + marginFt, parentView.Origin.Z);
                }
            }

            if (pt1 == null || pt2 == null)
            {
                result.Success = false;
                result.ErrorMessage = "Provide cropMinMm + cropMaxMm, startMm + endMm, or elementIds for action 'create_callout'.";
                return;
            }

            View? template = ResolveViewTemplate(doc, request.ViewTemplateId, request.ViewTemplateName);

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                "Create callout view");

            var warnings = new List<WarningRecord>();
            View created;

            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

                created = ViewSection.CreateCallout(doc, parentView.Id, vft.Id, pt1, pt2);
                if (!string.IsNullOrWhiteSpace(request.NewViewName))
                {
                    created.Name = request.NewViewName!.Trim();
                }
                if (template != null)
                {
                    created.ViewTemplateId = template.Id;
                }

                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            result.ViewId = created.Id.ToLongId();
            result.ViewName = created.Name;
            result.CropBoxMm = GetViewCropBoxMm(created);
            result.AffectedElementIds = new List<long> { created.Id.ToLongId() };
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Created callout view '{created.Name}' (ID {created.Id.ToLongId()}) on '{parentView.Name}'.";
        }

        private static void PopulateSheetInfo(Document doc, ViewSheet sheet, ManageSheetsResult result)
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

        private static UvBoxMm? GetTitleBlockOutlineMm(Document doc, ViewSheet sheet)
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

        private static List<SheetViewportInfo> CollectSheetViewports(Document doc, ViewSheet sheet)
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

        private static List<SheetScheduleInfo> CollectSheetSchedules(Document doc, ViewSheet sheet)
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

        private static List<string>? CheckSheetLayoutWarnings(
            UvBoxMm? tbBox,
            List<SheetViewportInfo> viewports,
            List<SheetScheduleInfo>? schedules = null)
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
                    double du = Math.Min(a.MaxU, b.MaxU) - Math.Max(a.MinU, b.MinU);
                    double dv = Math.Min(a.MaxV, b.MaxV) - Math.Max(a.MinV, b.MinV);
                    if (du > 1.0 && dv > 1.0)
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
                        double du = Math.Min(a.MaxU, sb.MaxU) - Math.Max(a.MinU, sb.MinU);
                        double dv = Math.Min(a.MaxV, sb.MaxV) - Math.Max(a.MinV, sb.MinV);
                        if (du > 1.0 && dv > 1.0)
                        {
                            warnings.Add($"Viewport {viewports[i].ViewportId} ('{viewports[i].ViewName}') overlaps schedule '{sch.ScheduleName}' ({sch.ScheduleInstanceId}).");
                        }
                    }
                }
            }

            return warnings.Count > 0 ? warnings : null;
        }

        private static ViewSheet? ResolveSheet(Document doc, long? sheetId, string? sheetNumber, out string? error)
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

        private static View? ResolveView(Document doc, long? viewId, out string? error)
        {
            error = null;
            if (viewId.HasValue && viewId.Value > 0)
            {
                if (doc.GetElement(ElementIdExtensions.FromLongId(viewId.Value)) is View v) return v;
                error = $"View {viewId.Value} not found.";
                return null;
            }

            if (doc.ActiveView != null) return doc.ActiveView;
            error = "No active view found.";
            return null;
        }

        private static void ExecuteCreate3DView(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            ViewFamilyType? vft = ResolveViewFamilyType(doc, request.ViewFamilyTypeId, request.ViewFamilyTypeName, ViewFamily.ThreeDimensional);
            if (vft == null)
            {
                result.Success = false;
                result.ErrorMessage = "No ViewFamilyType for ThreeDimensional found in document.";
                return;
            }

            View? template = ResolveViewTemplate(doc, request.ViewTemplateId, request.ViewTemplateName);

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                "Create 3D view");

            var warnings = new List<WarningRecord>();
            View3D? created = null;

            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

                created = request.IsPerspective
                    ? View3D.CreatePerspective(doc, vft.Id)
                    : View3D.CreateIsometric(doc, vft.Id);

                if (created == null)
                {
                    tx.RollBack();
                    result.Success = false;
                    result.ErrorMessage = "Revit returned null from View3D.Create.";
                    return;
                }

                if (!string.IsNullOrWhiteSpace(request.NewViewName))
                {
                    AssignUniqueViewName(doc, created, request.NewViewName!.Trim());
                }

                if (template != null)
                {
                    created.ViewTemplateId = template.Id;
                }

                Configure3DViewInTransaction(doc, created, request, isNewView: true);

                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            Populate3DViewResult(created, result, warnings, $"Created 3D view '{created.Name}' (ID {created.Id.ToLongId()}).");
        }

        private static void ExecuteSet3DView(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            View3D? view3d = null;
            if (request.ViewId.HasValue && request.ViewId.Value > 0)
            {
                view3d = doc.GetElement(ElementIdExtensions.FromLongId(request.ViewId.Value)) as View3D;
            }
            else if (doc.ActiveView is View3D active3d)
            {
                view3d = active3d;
            }

            if (view3d == null || view3d.IsTemplate)
            {
                result.Success = false;
                result.ErrorMessage = "Target view is not a valid non-template 3D view. Pass a 3D viewId or activate a 3D view.";
                return;
            }

            View? template = ResolveViewTemplate(doc, request.ViewTemplateId, request.ViewTemplateName);

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                "Configure 3D view");

            var warnings = new List<WarningRecord>();

            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

                if (!string.IsNullOrWhiteSpace(request.NewViewName))
                {
                    AssignUniqueViewName(doc, view3d, request.NewViewName!.Trim());
                }

                if (template != null)
                {
                    view3d.ViewTemplateId = template.Id;
                }

                Configure3DViewInTransaction(doc, view3d, request, isNewView: false);

                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            Populate3DViewResult(view3d, result, warnings, $"Configured 3D view '{view3d.Name}' (ID {view3d.Id.ToLongId()}).");
        }

        private static void Configure3DViewInTransaction(Document doc, View3D view3d, ManageSheetsRequest request, bool isNewView)
        {
            // 1. SectionBox
            BoundingBoxXYZ? computedBox = null;
            if (request.SectionBoxMinMm != null && request.SectionBoxMaxMm != null)
            {
                double minX = Math.Min(request.SectionBoxMinMm.X, request.SectionBoxMaxMm.X) * MmToFeet;
                double minY = Math.Min(request.SectionBoxMinMm.Y, request.SectionBoxMaxMm.Y) * MmToFeet;
                double minZ = Math.Min(request.SectionBoxMinMm.Z, request.SectionBoxMaxMm.Z) * MmToFeet;
                double maxX = Math.Max(request.SectionBoxMinMm.X, request.SectionBoxMaxMm.X) * MmToFeet;
                double maxY = Math.Max(request.SectionBoxMinMm.Y, request.SectionBoxMaxMm.Y) * MmToFeet;
                double maxZ = Math.Max(request.SectionBoxMinMm.Z, request.SectionBoxMaxMm.Z) * MmToFeet;
                computedBox = new BoundingBoxXYZ
                {
                    Transform = Transform.Identity,
                    Min = new XYZ(minX, minY, minZ),
                    Max = new XYZ(maxX, maxY, maxZ)
                };
            }
            else if (request.ElementIds != null && request.ElementIds.Count > 0)
            {
                computedBox = ComputeElementsBoundingBox3D(doc, request.ElementIds, request.MarginMm);
            }

            if (computedBox != null)
            {
                view3d.IsSectionBoxActive = request.SectionBoxActive ?? true;
                view3d.SetSectionBox(computedBox);
            }
            else if (request.SectionBoxActive.HasValue)
            {
                view3d.IsSectionBoxActive = request.SectionBoxActive.Value;
            }

            // 2. Camera orientation (avoid unlocking if orientation is unchanged, and guard existing 3D tags)
            bool wantsCameraChange = (request.EyeMm != null && request.TargetMm != null) ||
                                     !string.IsNullOrWhiteSpace(request.CameraPreset);
            bool wasLocked = view3d.IsLocked;
            bool cameraActuallyChanged = false;

            if (wantsCameraChange)
            {
                View3DMath.CameraOrientation cam;
                if (request.EyeMm != null && request.TargetMm != null)
                {
                    cam = View3DMath.BuildFromEyeAndTarget(
                        request.EyeMm.X, request.EyeMm.Y, request.EyeMm.Z,
                        request.TargetMm.X, request.TargetMm.Y, request.TargetMm.Z,
                        request.UpDirection?.X, request.UpDirection?.Y, request.UpDirection?.Z);
                }
                else
                {
                    Get3DFramingCenterAndSpanMm(doc, view3d, computedBox, out double cx, out double cy, out double cz, out double spanMm);
                    cam = View3DMath.BuildFromPreset(request.CameraPreset!, cx, cy, cz, spanMm);
                }

                var targetOrient = new ViewOrientation3D(
                    new XYZ(cam.EyeX * MmToFeet, cam.EyeY * MmToFeet, cam.EyeZ * MmToFeet),
                    new XYZ(cam.UpX, cam.UpY, cam.UpZ),
                    new XYZ(cam.ForwardX, cam.ForwardY, cam.ForwardZ));

                bool isSameOrientation = !isNewView && AreOrientationsEquivalent(view3d.GetOrientation(), targetOrient);
                if (!isSameOrientation)
                {
                    if (wasLocked)
                    {
                        EnsureSafeToUnlock3DView(doc, view3d, request.AllowUnlockWithTags);
                        view3d.Unlock();
                    }

                    view3d.SetOrientation(targetOrient);
                    cameraActuallyChanged = true;
                }
            }

            // 3. WorkPlane (SketchPlane) for 3D dimensions
            if (request.WorkPlaneElevationMm.HasValue)
            {
                double zFt = request.WorkPlaneElevationMm.Value * MmToFeet;
                var plane = Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, zFt));
                view3d.SketchPlane = SketchPlane.Create(doc, plane);
            }
            else if (isNewView && view3d.SketchPlane == null)
            {
                double defaultZFt = computedBox != null ? computedBox.Min.Z : 0.0;
                try
                {
                    var plane = Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, defaultZFt));
                    view3d.SketchPlane = SketchPlane.Create(doc, plane);
                }
                catch { }
            }

            // 4. Orientation lock (required in Revit to place tags on 3D views)
            if (request.LockOrientation.HasValue)
            {
                if (request.LockOrientation.Value)
                {
                    if (!view3d.IsLocked && view3d.CanSaveOrientation())
                    {
                        view3d.SaveOrientationAndLock();
                    }
                }
                else if (view3d.IsLocked)
                {
                    EnsureSafeToUnlock3DView(doc, view3d, request.AllowUnlockWithTags);
                    view3d.Unlock();
                }
            }
            else if (cameraActuallyChanged && wasLocked && view3d.CanSaveOrientation())
            {
                view3d.SaveOrientationAndLock();
            }
        }

        private static bool AreOrientationsEquivalent(ViewOrientation3D current, ViewOrientation3D target)
        {
            if (current == null || target == null) return false;
            const double eyeToleranceFt = 1e-3; // ~0.3 mm
            const double dirDotTolerance = 0.999999;

            if (current.EyePosition.DistanceTo(target.EyePosition) > eyeToleranceFt) return false;
            if (current.ForwardDirection.Normalize().DotProduct(target.ForwardDirection.Normalize()) < dirDotTolerance) return false;
            if (current.UpDirection.Normalize().DotProduct(target.UpDirection.Normalize()) < dirDotTolerance) return false;
            return true;
        }

        private static void EnsureSafeToUnlock3DView(Document doc, View3D view3d, bool allowUnlockWithTags)
        {
            if (allowUnlockWithTags) return;

            int tagCount = new FilteredElementCollector(doc, view3d.Id)
                .OfClass(typeof(IndependentTag))
                .GetElementCount();

            if (tagCount > 0)
            {
                throw new InvalidOperationException(
                    $"Cannot unlock 3D view [{view3d.Id.ToLongId()}] '{view3d.Name}' because it contains {tagCount} tag(s) and Revit deletes all 3D tags on unlock. " +
                    "To update only workPlaneElevationMm or sectionBox without unlocking, omit cameraPreset/eyeMm/targetMm and lockOrientation: false. " +
                    "If you intentionally want to re-orient the camera and delete existing tags, pass allowUnlockWithTags: true.");
            }
        }

        private static BoundingBoxXYZ? ComputeElementsBoundingBox3D(Document doc, List<long> elementIds, double marginMm)
        {
            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            bool any = false;

            foreach (long rawId in elementIds)
            {
                Element? el = doc.GetElement(ElementIdExtensions.FromLongId(rawId));
                BoundingBoxXYZ? bb = el?.get_BoundingBox(null);
                if (bb == null) continue;

                minX = Math.Min(minX, bb.Min.X);
                minY = Math.Min(minY, bb.Min.Y);
                minZ = Math.Min(minZ, bb.Min.Z);
                maxX = Math.Max(maxX, bb.Max.X);
                maxY = Math.Max(maxY, bb.Max.Y);
                maxZ = Math.Max(maxZ, bb.Max.Z);
                any = true;
            }

            if (!any) return null;

            double padFt = Math.Max(0.0, marginMm) * MmToFeet;
            return new BoundingBoxXYZ
            {
                Transform = Transform.Identity,
                Min = new XYZ(minX - padFt, minY - padFt, minZ - padFt),
                Max = new XYZ(maxX + padFt, maxY + padFt, maxZ + padFt)
            };
        }

        private static void Get3DFramingCenterAndSpanMm(
            Document doc,
            View3D view3d,
            BoundingBoxXYZ? explicitBox,
            out double cx,
            out double cy,
            out double cz,
            out double spanMm)
        {
            BoundingBoxXYZ? box = explicitBox;
            if (box == null && view3d.IsSectionBoxActive)
            {
                try { box = view3d.GetSectionBox(); } catch { }
            }

            if (box != null)
            {
                Transform t = box.Transform ?? Transform.Identity;
                XYZ wMin = t.OfPoint(box.Min);
                XYZ wMax = t.OfPoint(box.Max);
                cx = (wMin.X + wMax.X) * 0.5 * FeetToMm;
                cy = (wMin.Y + wMax.Y) * 0.5 * FeetToMm;
                cz = (wMin.Z + wMax.Z) * 0.5 * FeetToMm;
                double dx = Math.Abs(wMax.X - wMin.X) * FeetToMm;
                double dy = Math.Abs(wMax.Y - wMin.Y) * FeetToMm;
                double dz = Math.Abs(wMax.Z - wMin.Z) * FeetToMm;
                spanMm = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                return;
            }

            // Fallback: scan model elements in document
            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            bool any = false;
            try
            {
                foreach (Element el in new FilteredElementCollector(doc)
                    .WhereElementIsNotElementType()
                    .WhereElementIsViewIndependent())
                {
                    if (el.Category == null || el.Category.CategoryType != CategoryType.Model) continue;
                    BoundingBoxXYZ? bb = el.get_BoundingBox(null);
                    if (bb == null) continue;
                    minX = Math.Min(minX, bb.Min.X);
                    minY = Math.Min(minY, bb.Min.Y);
                    minZ = Math.Min(minZ, bb.Min.Z);
                    maxX = Math.Max(maxX, bb.Max.X);
                    maxY = Math.Max(maxY, bb.Max.Y);
                    maxZ = Math.Max(maxZ, bb.Max.Z);
                    any = true;
                }
            }
            catch { }

            if (any)
            {
                cx = (minX + maxX) * 0.5 * FeetToMm;
                cy = (minY + maxY) * 0.5 * FeetToMm;
                cz = (minZ + maxZ) * 0.5 * FeetToMm;
                double dx = Math.Abs(maxX - minX) * FeetToMm;
                double dy = Math.Abs(maxY - minY) * FeetToMm;
                double dz = Math.Abs(maxZ - minZ) * FeetToMm;
                spanMm = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            }
            else
            {
                cx = 0; cy = 0; cz = 1500; spanMm = 10000;
            }
        }

        private static void AssignUniqueViewName(Document doc, View view, string desiredName)
        {
            if (string.Equals(view.Name, desiredName, StringComparison.OrdinalIgnoreCase)) return;

            var existing = new HashSet<string>(
                new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Select(v => v.Name),
                StringComparer.OrdinalIgnoreCase);

            string candidate = desiredName;
            int suffix = 1;
            while (existing.Contains(candidate))
            {
                candidate = $"{desiredName} ({suffix++})";
            }

            view.Name = candidate;
        }

        private static void Populate3DViewResult(View3D view3d, ManageSheetsResult result, List<WarningRecord> warnings, string message)
        {
            long vid = view3d.Id.ToLongId();
            result.Success = true;
            result.ViewId = vid;
            result.ViewName = view3d.Name;
            result.IsLocked = view3d.IsLocked;
            result.IsPerspective = view3d.IsPerspective;
            result.AffectedElementIds = new List<long> { vid };
            result.Warnings = warnings.Count > 0 ? warnings : null;

            if (view3d.IsSectionBoxActive)
            {
                try
                {
                    BoundingBoxXYZ sb = view3d.GetSectionBox();
                    Transform t = sb.Transform ?? Transform.Identity;
                    XYZ wMin = t.OfPoint(sb.Min);
                    XYZ wMax = t.OfPoint(sb.Max);
                    double x0 = Math.Round(Math.Min(wMin.X, wMax.X) * FeetToMm, 1);
                    double y0 = Math.Round(Math.Min(wMin.Y, wMax.Y) * FeetToMm, 1);
                    double z0 = Math.Round(Math.Min(wMin.Z, wMax.Z) * FeetToMm, 1);
                    double x1 = Math.Round(Math.Max(wMin.X, wMax.X) * FeetToMm, 1);
                    double y1 = Math.Round(Math.Max(wMin.Y, wMax.Y) * FeetToMm, 1);
                    double z1 = Math.Round(Math.Max(wMin.Z, wMax.Z) * FeetToMm, 1);
                    result.SectionBoxMm = new Box3DMm
                    {
                        MinMm = new TransformPoint3D { X = x0, Y = y0, Z = z0 },
                        MaxMm = new TransformPoint3D { X = x1, Y = y1, Z = z1 },
                        SizeXMm = Math.Round(x1 - x0, 1),
                        SizeYMm = Math.Round(y1 - y0, 1),
                        SizeZMm = Math.Round(z1 - z0, 1)
                    };
                }
                catch { }
            }

            result.Message = message;
        }

        private static FamilySymbol? ResolveTitleBlock(Document doc, long? typeId, string? typeName)
        {
            if (typeId.HasValue && typeId.Value > 0)
            {
                return doc.GetElement(ElementIdExtensions.FromLongId(typeId.Value)) as FamilySymbol;
            }

            var tbs = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_TitleBlocks)
                .WhereElementIsElementType()
                .OfType<FamilySymbol>()
                .ToList();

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

        private static ElementType? ResolveViewportType(Document doc, long? typeId, string? typeName)
        {
            if (typeId.HasValue && typeId.Value > 0)
            {
                return doc.GetElement(ElementIdExtensions.FromLongId(typeId.Value)) as ElementType;
            }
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

        private static ViewSchedule? ResolveSchedule(Document doc, long? scheduleId, string? scheduleName)
        {
            if (scheduleId.HasValue && scheduleId.Value > 0)
            {
                return doc.GetElement(ElementIdExtensions.FromLongId(scheduleId.Value)) as ViewSchedule;
            }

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

        private static View? ResolveViewTemplate(Document doc, long? templateId, string? templateName)
        {
            if (templateId.HasValue && templateId.Value > 0)
            {
                return doc.GetElement(ElementIdExtensions.FromLongId(templateId.Value)) as View;
            }
            if (string.IsNullOrWhiteSpace(templateName)) return null;

            string query = templateName!.Trim();
            var templates = new FilteredElementCollector(doc)
                .OfClass(typeof(View))
                .Cast<View>()
                .Where(v => v.IsTemplate)
                .ToList();

            return templates.FirstOrDefault(v => string.Equals(v.Name, query, StringComparison.OrdinalIgnoreCase))
                   ?? templates.FirstOrDefault(v => (v.Name?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0);
        }

        private static ViewFamilyType? ResolveViewFamilyType(Document doc, long? typeId, string? typeName, ViewFamily viewFamily)
        {
            if (typeId.HasValue && typeId.Value > 0)
            {
                return doc.GetElement(ElementIdExtensions.FromLongId(typeId.Value)) as ViewFamilyType;
            }

            var types = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewFamilyType))
                .Cast<ViewFamilyType>()
                .Where(t => t.ViewFamily == viewFamily)
                .ToList();

            if (types.Count == 0) return null;
            if (string.IsNullOrWhiteSpace(typeName)) return types[0];

            string query = typeName!.Trim();
            return types.FirstOrDefault(t => string.Equals(t.Name, query, StringComparison.OrdinalIgnoreCase))
                   ?? types.FirstOrDefault(t => (t.Name?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0)
                   ?? types[0];
        }

        private static ViewDuplicateOption ParseDuplicateOption(string? value)
        {
            switch (value?.Trim().ToLowerInvariant())
            {
                case "with_detailing": return ViewDuplicateOption.WithDetailing;
                case "as_dependent": return ViewDuplicateOption.AsDependent;
                default: return ViewDuplicateOption.Duplicate;
            }
        }
    }
}
