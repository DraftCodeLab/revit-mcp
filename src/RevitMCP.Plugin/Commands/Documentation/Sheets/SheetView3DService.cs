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
    internal static class SheetView3DService
    {
        private const double FeetToMm = SheetInspectionService.FeetToMm;
        private const double MmToFeet = SheetInspectionService.MmToFeet;

        public static void ExecuteCreate3DView(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            ViewFamilyType? vft = SheetInspectionService.ResolveViewFamilyType(doc, request.ViewFamilyTypeId, request.ViewFamilyTypeName, ViewFamily.ThreeDimensional);
            if (vft == null) { result.Success = false; result.ErrorMessage = "No ViewFamilyType for ThreeDimensional found in document."; return; }

            View? template = RevitElementResolvers.ResolveViewTemplate(doc, request.ViewTemplateId, request.ViewTemplateName);
            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, "Create 3D view");
            var warnings = new List<WarningRecord>();
            View3D? created;

            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                created = request.IsPerspective ? View3D.CreatePerspective(doc, vft.Id) : View3D.CreateIsometric(doc, vft.Id);
                if (created == null)
                {
                    tx.RollBack();
                    result.Success = false;
                    result.ErrorMessage = "Revit returned null from View3D.Create.";
                    return;
                }

                if (!string.IsNullOrWhiteSpace(request.NewViewName)) AssignUniqueViewName(doc, created, request.NewViewName!.Trim());
                if (template != null) created.ViewTemplateId = template.Id;
                Configure3DViewInTransaction(doc, created, request, isNewView: true);

                tx.Commit();
                warnings.AddRange(tx.CapturedWarnings);
            }

            Populate3DViewResult(created, result, warnings, $"Created 3D view '{created.Name}' (ID {created.Id.ToLongId()}).");
        }

        public static void ExecuteSet3DView(Document doc, ManageSheetsRequest request, ManageSheetsResult result)
        {
            View3D? view3d = (request.ViewId.HasValue && request.ViewId.Value > 0)
                ? doc.GetElement(ElementIdExtensions.FromLongId(request.ViewId.Value)) as View3D
                : doc.ActiveView as View3D;

            if (view3d == null || view3d.IsTemplate)
            {
                result.Success = false;
                result.ErrorMessage = "Target view is not a valid non-template 3D view. Pass a 3D viewId or activate a 3D view.";
                return;
            }

            View? template = RevitElementResolvers.ResolveViewTemplate(doc, request.ViewTemplateId, request.ViewTemplateName);
            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, "Configure 3D view");
            var warnings = new List<WarningRecord>();

            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                if (!string.IsNullOrWhiteSpace(request.NewViewName)) AssignUniqueViewName(doc, view3d, request.NewViewName!.Trim());
                if (template != null) view3d.ViewTemplateId = template.Id;
                Configure3DViewInTransaction(doc, view3d, request, isNewView: false);

                tx.Commit();
                warnings.AddRange(tx.CapturedWarnings);
            }

            Populate3DViewResult(view3d, result, warnings, $"Configured 3D view '{view3d.Name}' (ID {view3d.Id.ToLongId()}).");
        }

        private static void Configure3DViewInTransaction(Document doc, View3D view3d, ManageSheetsRequest request, bool isNewView)
        {
            BoundingBoxXYZ? computedBox = null;
            if (request.SectionBoxMinMm != null && request.SectionBoxMaxMm != null)
            {
                computedBox = new BoundingBoxXYZ
                {
                    Transform = Transform.Identity,
                    Min = new XYZ(Math.Min(request.SectionBoxMinMm.X, request.SectionBoxMaxMm.X) * MmToFeet, Math.Min(request.SectionBoxMinMm.Y, request.SectionBoxMaxMm.Y) * MmToFeet, Math.Min(request.SectionBoxMinMm.Z, request.SectionBoxMaxMm.Z) * MmToFeet),
                    Max = new XYZ(Math.Max(request.SectionBoxMinMm.X, request.SectionBoxMaxMm.X) * MmToFeet, Math.Max(request.SectionBoxMinMm.Y, request.SectionBoxMaxMm.Y) * MmToFeet, Math.Max(request.SectionBoxMinMm.Z, request.SectionBoxMaxMm.Z) * MmToFeet)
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

            bool wantsCameraChange = (request.EyeMm != null && request.TargetMm != null) || !string.IsNullOrWhiteSpace(request.CameraPreset);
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

            if (request.WorkPlaneElevationMm.HasValue)
            {
                var plane = Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, request.WorkPlaneElevationMm.Value * MmToFeet));
                view3d.SketchPlane = SketchPlane.Create(doc, plane);
            }
            else if (isNewView && view3d.SketchPlane == null)
            {
                double defaultZFt = computedBox != null ? computedBox.Min.Z : 0.0;
                try { view3d.SketchPlane = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, defaultZFt))); }
                catch (Exception caughtEx) { ExceptionTrace.Log(nameof(SheetView3DService), caughtEx); }
            }

            if (request.LockOrientation.HasValue)
            {
                if (request.LockOrientation.Value)
                {
                    if (!view3d.IsLocked && view3d.CanSaveOrientation()) view3d.SaveOrientationAndLock();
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
            return current.EyePosition.DistanceTo(target.EyePosition) <= 1e-3 &&
                   current.ForwardDirection.Normalize().DotProduct(target.ForwardDirection.Normalize()) >= 0.999999 &&
                   current.UpDirection.Normalize().DotProduct(target.UpDirection.Normalize()) >= 0.999999;
        }

        private static void EnsureSafeToUnlock3DView(Document doc, View3D view3d, bool allowUnlockWithTags)
        {
            if (allowUnlockWithTags) return;
            int tagCount = new FilteredElementCollector(doc, view3d.Id).OfClass(typeof(IndependentTag)).GetElementCount();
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
                BoundingBoxXYZ? bb = doc.GetElement(ElementIdExtensions.FromLongId(rawId))?.get_BoundingBox(null);
                if (bb == null) continue;
                minX = Math.Min(minX, bb.Min.X); minY = Math.Min(minY, bb.Min.Y); minZ = Math.Min(minZ, bb.Min.Z);
                maxX = Math.Max(maxX, bb.Max.X); maxY = Math.Max(maxY, bb.Max.Y); maxZ = Math.Max(maxZ, bb.Max.Z);
                any = true;
            }

            if (!any) return null;
            double padFt = Math.Max(0.0, marginMm) * MmToFeet;
            return new BoundingBoxXYZ { Transform = Transform.Identity, Min = new XYZ(minX - padFt, minY - padFt, minZ - padFt), Max = new XYZ(maxX + padFt, maxY + padFt, maxZ + padFt) };
        }

        private static void Get3DFramingCenterAndSpanMm(Document doc, View3D view3d, BoundingBoxXYZ? explicitBox, out double cx, out double cy, out double cz, out double spanMm)
        {
            BoundingBoxXYZ? box = explicitBox;
            if (box == null && view3d.IsSectionBoxActive)
            {
                try { box = view3d.GetSectionBox(); } catch (Exception caughtEx) { ExceptionTrace.Log(nameof(SheetView3DService), caughtEx); }
            }

            if (box != null)
            {
                Transform t = box.Transform ?? Transform.Identity;
                XYZ wMin = t.OfPoint(box.Min);
                XYZ wMax = t.OfPoint(box.Max);
                cx = (wMin.X + wMax.X) * 0.5 * FeetToMm; cy = (wMin.Y + wMax.Y) * 0.5 * FeetToMm; cz = (wMin.Z + wMax.Z) * 0.5 * FeetToMm;
                double dx = Math.Abs(wMax.X - wMin.X) * FeetToMm, dy = Math.Abs(wMax.Y - wMin.Y) * FeetToMm, dz = Math.Abs(wMax.Z - wMin.Z) * FeetToMm;
                spanMm = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                return;
            }

            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            bool any = false;
            try
            {
                foreach (Element el in new FilteredElementCollector(doc).WhereElementIsNotElementType().WhereElementIsViewIndependent())
                {
                    if (el.Category == null || el.Category.CategoryType != CategoryType.Model) continue;
                    BoundingBoxXYZ? bb = el.get_BoundingBox(null);
                    if (bb == null) continue;
                    minX = Math.Min(minX, bb.Min.X); minY = Math.Min(minY, bb.Min.Y); minZ = Math.Min(minZ, bb.Min.Z);
                    maxX = Math.Max(maxX, bb.Max.X); maxY = Math.Max(maxY, bb.Max.Y); maxZ = Math.Max(maxZ, bb.Max.Z);
                    any = true;
                }
            }
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(SheetView3DService), caughtEx); }

            if (any)
            {
                cx = (minX + maxX) * 0.5 * FeetToMm; cy = (minY + maxY) * 0.5 * FeetToMm; cz = (minZ + maxZ) * 0.5 * FeetToMm;
                double dx = Math.Abs(maxX - minX) * FeetToMm, dy = Math.Abs(maxY - minY) * FeetToMm, dz = Math.Abs(maxZ - minZ) * FeetToMm;
                spanMm = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            }
            else { cx = 0; cy = 0; cz = 1500; spanMm = 10000; }
        }

        private static void AssignUniqueViewName(Document doc, View view, string desiredName)
        {
            if (string.Equals(view.Name, desiredName, StringComparison.OrdinalIgnoreCase)) return;
            var existing = new HashSet<string>(new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Select(v => v.Name), StringComparer.OrdinalIgnoreCase);
            string candidate = desiredName;
            int suffix = 1;
            while (existing.Contains(candidate)) candidate = $"{desiredName} ({suffix++})";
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
                    double x0 = Math.Round(Math.Min(wMin.X, wMax.X) * FeetToMm, 1), y0 = Math.Round(Math.Min(wMin.Y, wMax.Y) * FeetToMm, 1), z0 = Math.Round(Math.Min(wMin.Z, wMax.Z) * FeetToMm, 1);
                    double x1 = Math.Round(Math.Max(wMin.X, wMax.X) * FeetToMm, 1), y1 = Math.Round(Math.Max(wMin.Y, wMax.Y) * FeetToMm, 1), z1 = Math.Round(Math.Max(wMin.Z, wMax.Z) * FeetToMm, 1);
                    result.SectionBoxMm = new Box3DMm
                    {
                        MinMm = new TransformPoint3D { X = x0, Y = y0, Z = z0 },
                        MaxMm = new TransformPoint3D { X = x1, Y = y1, Z = z1 },
                        SizeXMm = Math.Round(x1 - x0, 1),
                        SizeYMm = Math.Round(y1 - y0, 1),
                        SizeZMm = Math.Round(z1 - z0, 1)
                    };
                }
                catch (Exception caughtEx) { ExceptionTrace.Log(nameof(SheetView3DService), caughtEx); }
            }

            result.Message = message;
        }
    }
}
