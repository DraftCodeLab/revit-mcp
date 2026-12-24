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

                    default:
                        result.Success = false;
                        result.ErrorMessage = $"Unknown action '{request.Action}'. Supported: inspect, create_sheet, place_viewport, place_schedule, move_viewport, align_viewports, duplicate_view, set_crop, create_section, create_callout.";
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
            ViewSheet created;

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

                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            PopulateSheetInfo(doc, created, result);
            result.AffectedElementIds = new List<long> { created.Id.ToLongId() };
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Created sheet '{created.SheetNumber} - {created.Name}' (ID {created.Id.ToLongId()}).";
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

            if (!request.ViewId.HasValue || request.ViewId.Value <= 0)
            {
                result.Success = false;
                result.ErrorMessage = "viewId is required for action 'place_viewport'.";
                return;
            }

            if (doc.GetElement(ElementIdExtensions.FromLongId(request.ViewId.Value)) is not View view)
            {
                result.Success = false;
                result.ErrorMessage = $"View {request.ViewId.Value} not found.";
                return;
            }

            if (!Viewport.CanAddViewToSheet(doc, sheet.Id, view.Id))
            {
                result.Success = false;
                result.ErrorMessage = $"View '{view.Name}' (ID {view.Id.ToLongId()}) cannot be added to sheet '{sheet.SheetNumber}' (it may already be placed on another sheet or is a template/schedule).";
                return;
            }

            UvBoxMm? tbBox = GetTitleBlockOutlineMm(doc, sheet);
            List<SheetViewportInfo> existingVps = CollectSheetViewports(doc, sheet);

            XYZ placePt;
            if (request.PositionMm != null)
            {
                placePt = new XYZ(request.PositionMm.U * MmToFeet, request.PositionMm.V * MmToFeet, 0);
            }
            else
            {
                placePt = ComputeAutoViewportCenter(tbBox, existingVps, request.AutoLayout);
            }

            ElementType? vpType = ResolveViewportType(doc, request.ViewportTypeId, request.ViewportTypeName);

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                "Place viewport on sheet");

            var warnings = new List<WarningRecord>();
            Viewport vp;

            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

                vp = Viewport.Create(doc, sheet.Id, view.Id, placePt);
                if (vpType != null && vp.GetTypeId() != vpType.Id)
                {
                    try { vp.ChangeTypeId(vpType.Id); } catch { }
                }

                // If autoLayout='next_free' and newly created viewport overlaps existing ones, nudge it cleanly
                if (request.PositionMm == null &&
                    string.Equals(request.AutoLayout?.Trim(), "next_free", StringComparison.OrdinalIgnoreCase) &&
                    existingVps.Count > 0)
                {
                    doc.Regenerate();
                    TryNudgeViewportToFreeSpace(vp, tbBox, existingVps);
                }

                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            PopulateSheetInfo(doc, sheet, result);
            result.ViewportId = vp.Id.ToLongId();
            result.ViewId = view.Id.ToLongId();
            result.ViewName = view.Name;
            result.AffectedElementIds = new List<long> { vp.Id.ToLongId() };
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Placed view '{view.Name}' on sheet '{sheet.SheetNumber}' as viewport {vp.Id.ToLongId()}.";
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
            if (!request.ViewportId.HasValue || request.ViewportId.Value <= 0)
            {
                result.Success = false;
                result.ErrorMessage = "viewportId is required for action 'move_viewport'.";
                return;
            }
            if (request.PositionMm == null)
            {
                result.Success = false;
                result.ErrorMessage = "positionMm is required for action 'move_viewport'.";
                return;
            }

            if (doc.GetElement(ElementIdExtensions.FromLongId(request.ViewportId.Value)) is not Viewport vp)
            {
                result.Success = false;
                result.ErrorMessage = $"Viewport {request.ViewportId.Value} not found.";
                return;
            }

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                "Move viewport");

            var warnings = new List<WarningRecord>();
            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

                vp.SetBoxCenter(new XYZ(request.PositionMm.U * MmToFeet, request.PositionMm.V * MmToFeet, 0));

                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            if (doc.GetElement(vp.SheetId) is ViewSheet sheet)
            {
                PopulateSheetInfo(doc, sheet, result);
            }
            result.ViewportId = vp.Id.ToLongId();
            result.AffectedElementIds = new List<long> { vp.Id.ToLongId() };
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Moved viewport {vp.Id.ToLongId()} to ({request.PositionMm.U:0.#}, {request.PositionMm.V:0.#}) mm.";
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

                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            result.ViewId = view.Id.ToLongId();
            result.ViewName = view.Name;
            result.AffectedElementIds = new List<long> { view.Id.ToLongId() };
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Updated crop/template settings on view '{view.Name}' (ID {view.Id.ToLongId()}).";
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
            result.LayoutWarnings = CheckSheetLayoutWarnings(result.TitleBlockOutlineMm, result.Viewports);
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

        private static List<string>? CheckSheetLayoutWarnings(UvBoxMm? tbBox, List<SheetViewportInfo> viewports)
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
            }

            return warnings.Count > 0 ? warnings : null;
        }

        private static XYZ ComputeAutoViewportCenter(UvBoxMm? tbBox, List<SheetViewportInfo> existingVps, string? autoLayout)
        {
            if (tbBox == null)
            {
                return new XYZ(200.0 * MmToFeet, 150.0 * MmToFeet, 0);
            }

            // Leave standard GOST/ISO margins (20 mm left, 10 mm right/top, 60 mm bottom for stamp)
            double usableMinU = tbBox.MinU + 25.0;
            double usableMaxU = tbBox.MaxU - 15.0;
            double usableMinV = tbBox.MinV + 60.0;
            double usableMaxV = tbBox.MaxV - 15.0;

            double cx = (usableMinU + usableMaxU) * 0.5;
            double cy = (usableMinV + usableMaxV) * 0.5;

            if (existingVps.Count > 0 && string.Equals(autoLayout?.Trim(), "next_free", StringComparison.OrdinalIgnoreCase))
            {
                double rightMost = existingVps.Where(v => v.OutlineMm != null).Select(v => v.OutlineMm!.MaxU).DefaultIfEmpty(usableMinU).Max();
                if (rightMost + 50.0 < usableMaxU)
                {
                    cx = (rightMost + usableMaxU) * 0.5;
                }
            }

            return new XYZ(cx * MmToFeet, cy * MmToFeet, 0);
        }

        private static void TryNudgeViewportToFreeSpace(Viewport vp, UvBoxMm? tbBox, List<SheetViewportInfo> existingVps)
        {
            Outline o = vp.GetBoxOutline();
            double wMm = (o.MaximumPoint.X - o.MinimumPoint.X) * FeetToMm;
            double hMm = (o.MaximumPoint.Y - o.MinimumPoint.Y) * FeetToMm;

            double minU = (tbBox?.MinU ?? 0) + 25.0;
            double maxU = (tbBox?.MaxU ?? 841.0) - 15.0;
            double minV = (tbBox?.MinV ?? 0) + 60.0;
            double maxV = (tbBox?.MaxV ?? 594.0) - 15.0;

            double step = 20.0;
            for (double y = maxV - hMm * 0.5; y >= minV + hMm * 0.5; y -= step)
            {
                for (double x = minU + wMm * 0.5; x <= maxU - wMm * 0.5; x += step)
                {
                    var cand = new UvBoxMm
                    {
                        MinU = x - wMm * 0.5,
                        MaxU = x + wMm * 0.5,
                        MinV = y - hMm * 0.5,
                        MaxV = y + hMm * 0.5
                    };

                    bool collides = false;
                    foreach (var ex in existingVps)
                    {
                        if (ex.OutlineMm == null) continue;
                        double du = Math.Min(cand.MaxU, ex.OutlineMm.MaxU) - Math.Max(cand.MinU, ex.OutlineMm.MinU);
                        double dv = Math.Min(cand.MaxV, ex.OutlineMm.MaxV) - Math.Max(cand.MinV, ex.OutlineMm.MinV);
                        if (du > -5.0 && dv > -5.0)
                        {
                            collides = true;
                            break;
                        }
                    }

                    if (!collides)
                    {
                        vp.SetBoxCenter(new XYZ(x * MmToFeet, y * MmToFeet, 0));
                        return;
                    }
                }
            }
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
