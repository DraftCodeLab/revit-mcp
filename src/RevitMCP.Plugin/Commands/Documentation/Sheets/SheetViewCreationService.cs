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
    internal static class SheetViewCreationService
    {
        private const double FeetToMm = SheetInspectionService.FeetToMm;
        private const double MmToFeet = SheetInspectionService.MmToFeet;

        public static void ExecuteDuplicateView(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            View? source = RevitElementResolvers.ResolveView(doc, request.ViewId, out string? err);
            if (source == null) { result.Success = false; result.ErrorMessage = err ?? "Source view not found."; return; }

            ViewDuplicateOption dupOpt = ParseDuplicateOption(request.DuplicateOption);
            if (!source.CanViewBeDuplicated(dupOpt))
            { result.Success = false; result.ErrorMessage = $"View '{source.Name}' cannot be duplicated with option '{dupOpt}'."; return; }

            View? template = RevitElementResolvers.ResolveViewTemplate(doc, request.ViewTemplateId, request.ViewTemplateName);
            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, "Duplicate view");
            var warnings = new List<WarningRecord>();
            View? duplicated;

            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                duplicated = doc.GetElement(source.Duplicate(dupOpt)) as View;
                if (duplicated != null)
                {
                    if (!string.IsNullOrWhiteSpace(request.NewViewName)) duplicated.Name = request.NewViewName!.Trim();
                    if (template != null) duplicated.ViewTemplateId = template.Id;
                    ApplyCropToView(doc, duplicated, request);
                }

                tx.Commit();
                warnings.AddRange(tx.CapturedWarnings);
            }

            if (duplicated == null) { result.Success = false; result.ErrorMessage = "Failed to duplicate view."; return; }

            result.ViewId = duplicated.Id.ToLongId();
            result.ViewName = duplicated.Name;
            result.CropBoxMm = GetViewCropBoxMm(duplicated);
            result.AffectedElementIds = new List<long> { duplicated.Id.ToLongId() };
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Duplicated view '{source.Name}' -> '{duplicated.Name}' (ID {duplicated.Id.ToLongId()}).";
        }

        public static void ExecuteSetCrop(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            View? view = RevitElementResolvers.ResolveView(doc, request.ViewId, out string? err);
            if (view == null) { result.Success = false; result.ErrorMessage = err ?? "Target view not found."; return; }

            View? template = RevitElementResolvers.ResolveViewTemplate(doc, request.ViewTemplateId, request.ViewTemplateName);
            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, "Update view crop");
            var warnings = new List<WarningRecord>();

            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                if (template != null) view.ViewTemplateId = template.Id;
                ApplyCropToView(doc, view, request);
                tx.Commit();
                warnings.AddRange(tx.CapturedWarnings);
            }

            result.ViewId = view.Id.ToLongId();
            result.ViewName = view.Name;
            result.CropBoxMm = GetViewCropBoxMm(view);
            result.AffectedElementIds = new List<long> { view.Id.ToLongId() };
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Updated crop/template settings on view '{view.Name}' (ID {view.Id.ToLongId()}).";
        }

        public static void ExecuteCreateSection(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            if (request.StartMm == null || request.EndMm == null)
            { result.Success = false; result.ErrorMessage = "startMm and endMm are required for action 'create_section'."; return; }

            ViewFamily targetFamily = request.AsDetail ? ViewFamily.Detail : ViewFamily.Section;
            ViewFamilyType? vft = SheetInspectionService.ResolveViewFamilyType(doc, request.ViewFamilyTypeId, request.ViewFamilyTypeName, targetFamily);
            if (vft == null) { result.Success = false; result.ErrorMessage = $"No ViewFamilyType found for {targetFamily}."; return; }

            XYZ p0 = new XYZ(request.StartMm.X * MmToFeet, request.StartMm.Y * MmToFeet, request.StartMm.Z * MmToFeet);
            XYZ p1 = new XYZ(request.EndMm.X * MmToFeet, request.EndMm.Y * MmToFeet, request.EndMm.Z * MmToFeet);
            XYZ horiz = new XYZ(p1.X - p0.X, p1.Y - p0.Y, 0);
            double width = horiz.GetLength();
            if (width < 0.1) { result.Success = false; result.ErrorMessage = "Section line between startMm and endMm is too short."; return; }

            XYZ basisX = horiz.Normalize();
            XYZ basisY = XYZ.BasisZ;
            XYZ basisZ = basisX.CrossProduct(basisY).Normalize();
            if (request.FlipDirection) { basisX = -basisX; basisZ = -basisZ; }

            double minZFt = request.MinZMm.HasValue ? request.MinZMm.Value * MmToFeet : Math.Min(p0.Z, p1.Z) - 1000.0 * MmToFeet;
            double maxZFt = request.MaxZMm.HasValue ? request.MaxZMm.Value * MmToFeet : Math.Max(p0.Z, p1.Z) + 4000.0 * MmToFeet;
            if (maxZFt <= minZFt + 0.1) maxZFt = minZFt + 4000.0 * MmToFeet;

            Transform t = Transform.Identity;
            t.Origin = new XYZ((p0.X + p1.X) * 0.5, (p0.Y + p1.Y) * 0.5, (minZFt + maxZFt) * 0.5);
            t.BasisX = basisX;
            t.BasisY = basisY;
            t.BasisZ = basisZ;

            var sectionBox = new BoundingBoxXYZ
            {
                Transform = t,
                Min = new XYZ(-width * 0.5, -(maxZFt - minZFt) * 0.5, 0),
                Max = new XYZ(width * 0.5, (maxZFt - minZFt) * 0.5, Math.Max(100.0, request.DepthMm) * MmToFeet)
            };

            View? template = RevitElementResolvers.ResolveViewTemplate(doc, request.ViewTemplateId, request.ViewTemplateName);
            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, request.AsDetail ? "Create detail view" : "Create section view");
            var warnings = new List<WarningRecord>();
            ViewSection created;

            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                created = request.AsDetail
                    ? ViewSection.CreateDetail(doc, vft.Id, sectionBox)
                    : ViewSection.CreateSection(doc, vft.Id, sectionBox);
                if (!string.IsNullOrWhiteSpace(request.NewViewName)) created.Name = request.NewViewName!.Trim();
                if (template != null) created.ViewTemplateId = template.Id;
                tx.Commit();
                warnings.AddRange(tx.CapturedWarnings);
            }

            result.ViewId = created.Id.ToLongId();
            result.ViewName = created.Name;
            result.AffectedElementIds = new List<long> { created.Id.ToLongId() };
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Created {(request.AsDetail ? "detail" : "section")} view '{created.Name}' (ID {created.Id.ToLongId()}).";
        }

        public static void ExecuteCreateCallout(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            View? parentView = RevitElementResolvers.ResolveView(doc, request.ViewId, out string? err);
            if (parentView == null) { result.Success = false; result.ErrorMessage = err ?? "Parent view not found."; return; }

            ViewFamily defaultFamily = parentView is ViewPlan ? ViewFamily.FloorPlan : ViewFamily.Detail;
            ViewFamilyType? vft = SheetInspectionService.ResolveViewFamilyType(doc, request.ViewFamilyTypeId, request.ViewFamilyTypeName, defaultFamily)
                ?? SheetInspectionService.ResolveViewFamilyType(doc, null, null, ViewFamily.Detail);
            if (vft == null) { result.Success = false; result.ErrorMessage = "No compatible ViewFamilyType found for callout."; return; }

            XYZ? pt1 = null, pt2 = null;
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
                double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                bool found = false;
                foreach (long rawId in request.ElementIds.Distinct())
                {
                    Element? elem = doc.GetElement(ElementIdExtensions.FromLongId(rawId));
                    BoundingBoxXYZ? bb = elem?.get_BoundingBox(parentView) ?? elem?.get_BoundingBox(null);
                    if (bb == null) continue;
                    minX = Math.Min(minX, bb.Min.X); minY = Math.Min(minY, bb.Min.Y);
                    maxX = Math.Max(maxX, bb.Max.X); maxY = Math.Max(maxY, bb.Max.Y);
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
            { result.Success = false; result.ErrorMessage = "Provide cropMinMm + cropMaxMm, startMm + endMm, or elementIds for action 'create_callout'."; return; }

            View? template = RevitElementResolvers.ResolveViewTemplate(doc, request.ViewTemplateId, request.ViewTemplateName);
            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, "Create callout view");
            var warnings = new List<WarningRecord>();
            View created;

            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                created = ViewSection.CreateCallout(doc, parentView.Id, vft.Id, pt1, pt2);
                if (!string.IsNullOrWhiteSpace(request.NewViewName)) created.Name = request.NewViewName!.Trim();
                if (template != null) created.ViewTemplateId = template.Id;
                tx.Commit();
                warnings.AddRange(tx.CapturedWarnings);
            }

            result.ViewId = created.Id.ToLongId();
            result.ViewName = created.Name;
            result.CropBoxMm = GetViewCropBoxMm(created);
            result.AffectedElementIds = new List<long> { created.Id.ToLongId() };
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Created callout view '{created.Name}' (ID {created.Id.ToLongId()}) on '{parentView.Name}'.";
        }

        private static void ApplyCropToView(Document doc, View view, ManageSheetsRequest request)
        {
            if (request.CropBoxActive.HasValue) view.CropBoxActive = request.CropBoxActive.Value;
            if (request.CropBoxVisible.HasValue) view.CropBoxVisible = request.CropBoxVisible.Value;

            if (request.CropMinMm != null && request.CropMaxMm != null)
            {
                BoundingBoxXYZ crop = view.CropBox;
                crop.Min = new XYZ(Math.Min(request.CropMinMm.U, request.CropMaxMm.U) * MmToFeet, Math.Min(request.CropMinMm.V, request.CropMaxMm.V) * MmToFeet, crop.Min.Z);
                crop.Max = new XYZ(Math.Max(request.CropMinMm.U, request.CropMaxMm.U) * MmToFeet, Math.Max(request.CropMinMm.V, request.CropMaxMm.V) * MmToFeet, crop.Max.Z);
                view.CropBoxActive = true;
                view.CropBox = crop;
            }
            else if (request.ElementIds != null && request.ElementIds.Count > 0)
            {
                BoundingBoxXYZ crop = view.CropBox;
                Transform inv = crop.Transform.Inverse;
                double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                bool found = false;

                foreach (long rawId in request.ElementIds.Distinct())
                {
                    Element? elem = doc.GetElement(ElementIdExtensions.FromLongId(rawId));
                    BoundingBoxXYZ? bb = elem?.get_BoundingBox(view) ?? elem?.get_BoundingBox(null);
                    if (bb == null) continue;
                    foreach (double x in new[] { bb.Min.X, bb.Max.X })
                    foreach (double y in new[] { bb.Min.Y, bb.Max.Y })
                    foreach (double z in new[] { bb.Min.Z, bb.Max.Z })
                    {
                        XYZ local = inv.OfPoint(new XYZ(x, y, z));
                        minX = Math.Min(minX, local.X); maxX = Math.Max(maxX, local.X);
                        minY = Math.Min(minY, local.Y); maxY = Math.Max(maxY, local.Y);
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
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(SheetViewCreationService), caughtEx); return null; }
        }

        private static ViewDuplicateOption ParseDuplicateOption(string? value) => value?.Trim().ToLowerInvariant() switch
        {
            "with_detailing" => ViewDuplicateOption.WithDetailing,
            "as_dependent" => ViewDuplicateOption.AsDependent,
            _ => ViewDuplicateOption.Duplicate
        };
    }
}
