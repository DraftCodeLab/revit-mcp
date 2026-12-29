using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.Dimensions;
using RevitMCP.Shared.Units;

namespace RevitMCP.Plugin.Commands.Dimensions
{
    internal static class DimensionInspector
    {
        public static ManageDimensionsResult Execute(
            Document doc,
            View view,
            ManageDimensionsRequest request,
            ManageDimensionsResult result)
        {
            var frame = DimensionReferenceResolver.BuildViewFrame(view);
            var cropUv = DimensionReferenceResolver.TryGetViewCropUvMm(view, frame);
            result.ViewFrame = frame.ToInfo(cropUv);

            result.DimensionsCategoryHidden = SafeGetCategoryHidden(view, BuiltInCategory.OST_Dimensions);
            result.SpotElevationsCategoryHidden = SafeGetCategoryHidden(view, BuiltInCategory.OST_SpotElevations);
            if (view.ViewTemplateId != null && view.ViewTemplateId != ElementId.InvalidElementId &&
                doc.GetElement(view.ViewTemplateId) is View templateView)
            {
                result.ViewTemplateName = templateView.Name;
            }
            if (view is ViewPlan viewPlan)
            {
                result.ViewRangeMm = TryExtractViewRangeMm(doc, viewPlan);
            }

            var typeCache = new Dictionary<long, DimensionTypeInfo>();

            if (request.IncludeDimensionTypes)
            {
                var usageCounts = CountDimensionTypesInProject(doc);
                var allTypes = new FilteredElementCollector(doc)
                    .OfClass(typeof(DimensionType))
                    .Cast<DimensionType>()
                    .Where(dt => dt.StyleType == DimensionStyleType.Linear ||
                                 dt.StyleType == DimensionStyleType.LinearFixed ||
                                 dt.StyleType == DimensionStyleType.SpotElevation)
                    .Select(dt =>
                    {
                        var info = DimensionViewHelpers.BuildDimensionTypeInfo(dt, view.Scale);
                        info.UsedInProjectCount = usageCounts.TryGetValue(info.Id, out int cnt) ? cnt : 0;
                        typeCache[info.Id] = info;
                        return info;
                    })
                    .ToList();

                result.DimensionTypes = DimensionTextMetrics.FilterDimensionTypesForInspect(
                    allTypes, request.IncludeUnusedDimensionTypes);
            }

            if (request.IncludeExistingDimensions)
            {
                int limit = request.MaxExistingDimensions > 0 ? request.MaxExistingDimensions : 100;
                var dims = new FilteredElementCollector(doc, view.Id)
                    .OfClass(typeof(Dimension))
                    .Cast<Dimension>()
                    .Take(limit)
                    .ToList();

                result.ExistingDimensions = dims.Select(d => new ExistingDimensionInfo
                {
                    Id = d.Id.ToLongId(),
                    StyleType = d.DimensionType?.StyleType.ToString() ?? string.Empty,
                    TypeName = d.DimensionType?.Name ?? string.Empty,
                    NumberOfSegments = d.NumberOfSegments,
                    ValueString = DimensionViewHelpers.SafeGetValueString(d),
                    BboxUvMm = DimensionViewHelpers.GetBboxUvMm(d, view, frame),
                    Segments = d is SpotDimension
                        ? new List<DimensionSegmentInfo>()
                        : DimensionViewHelpers.ExtractSegmentsInfo(d, view, frame, typeCache)
                }).ToList();
            }

            if (request.IncludeDatums)
            {
                PopulateViewDatums(doc, view, result);
            }

            if (request.IncludeLinks)
            {
                PopulateLinksInfo(doc, view, result);
            }

            if (request.DetectOverlaps)
            {
                var labelBoxes = DimensionViewHelpers.CollectViewLabelBoxes(doc, view, frame, typeCache);
                var (overlaps, totalOverlapCount) = DimensionTextOverlapDetector.DetectOverlaps(
                    labelBoxes, focusDimensionIds: null, maxOverlaps: request.MaxOverlaps);
                result.TextOverlaps = overlaps;
                result.TotalOverlapCount = totalOverlapCount;
            }

            result.Success = true;
            return result;
        }

        private static bool? SafeGetCategoryHidden(View view, BuiltInCategory bic)
        {
            try
            {
                return view.GetCategoryHidden(new ElementId(bic));
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("DimensionInspector", caughtEx);
                return null;
            }
        }

        private static ViewRangeInfo? TryExtractViewRangeMm(Document doc, ViewPlan viewPlan)
        {
            try
            {
                var vr = viewPlan.GetViewRange();
                if (vr == null) return null;

                return new ViewRangeInfo
                {
                    TopMm = TryGetPlanPlaneElevationMm(doc, viewPlan, vr, PlanViewPlane.TopClipPlane),
                    CutPlaneMm = TryGetPlanPlaneElevationMm(doc, viewPlan, vr, PlanViewPlane.CutPlane),
                    BottomMm = TryGetPlanPlaneElevationMm(doc, viewPlan, vr, PlanViewPlane.BottomClipPlane),
                    ViewDepthMm = TryGetPlanPlaneElevationMm(doc, viewPlan, vr, PlanViewPlane.ViewDepthPlane)
                };
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("DimensionInspector", caughtEx);
                return null;
            }
        }

        private static double? TryGetPlanPlaneElevationMm(Document doc, ViewPlan viewPlan, PlanViewRange vr, PlanViewPlane plane)
        {
            try
            {
                ElementId lvlId = vr.GetLevelId(plane);
                if (lvlId == null || lvlId == ElementId.InvalidElementId || lvlId == PlanViewRange.Unlimited)
                {
                    return null;
                }

                Level? lvl = lvlId == PlanViewRange.Current
                    ? viewPlan.GenLevel
                    : doc.GetElement(lvlId) as Level;

                if (lvl == null) return null;

                double elevFt = lvl.Elevation + vr.GetOffset(plane);
                return Math.Round(RevitUnitConverter.FeetToMm(elevFt), 2);
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("DimensionInspector", caughtEx);
                return null;
            }
        }

        private static Dictionary<long, int> CountDimensionTypesInProject(Document doc)
        {
            var counts = new Dictionary<long, int>();
            var allDims = new FilteredElementCollector(doc)
                .OfClass(typeof(Dimension))
                .WhereElementIsNotElementType();

            foreach (var elem in allDims)
            {
                ElementId tid = elem.GetTypeId();
                if (tid == null || tid == ElementId.InvalidElementId) continue;
                long key = tid.ToLongId();
                counts[key] = counts.TryGetValue(key, out int existing) ? existing + 1 : 1;
            }

            return counts;
        }

        private static void PopulateViewDatums(Document doc, View view, ManageDimensionsResult result)
        {
            XYZ viewOrigin = view.Origin;
            XYZ rightDir = view.RightDirection.Normalize();
            XYZ upDir = view.UpDirection.Normalize();
            XYZ viewDir = view.ViewDirection.Normalize();

            var grids = new FilteredElementCollector(doc, view.Id)
                .OfClass(typeof(Grid))
                .Cast<Grid>()
                .Select(g =>
                {
                    string orientation = "curved";
                    string? coordAxis = null;
                    double? coordUvMm = null;

                    if (g.Curve is Line gl)
                    {
                        XYZ normal = gl.Direction.CrossProduct(XYZ.BasisZ);
                        if (normal.GetLength() > 1e-6)
                        {
                            normal = normal.Normalize();
                            (orientation, coordAxis) = ViewCoordinateFrame.ClassifyPlaneOrientation(
                                normal.DotProduct(rightDir), normal.DotProduct(upDir));

                            if (coordAxis != null)
                            {
                                XYZ axisVec = coordAxis == "U" ? rightDir : upDir;
                                double coordFt = (gl.GetEndPoint(0) - viewOrigin).DotProduct(axisVec);
                                coordUvMm = Math.Round(RevitUnitConverter.FeetToMm(coordFt), 2);
                            }
                        }
                    }

                    return new ViewDatumInfo
                    {
                        Id = g.Id.ToLongId(),
                        Name = g.Name ?? string.Empty,
                        Orientation = orientation,
                        CoordAxis = coordAxis,
                        CoordUvMm = coordUvMm
                    };
                })
                .OrderBy(d => d.Orientation)
                .ThenBy(d => d.CoordUvMm ?? double.MaxValue)
                .ThenBy(d => d.Name)
                .ToList();

            if (grids.Count > 0)
            {
                result.Grids = grids;
            }

            bool hasVerticalZAxis = view.ViewType == ViewType.Section ||
                                    view.ViewType == ViewType.Elevation ||
                                    (view.ViewType == ViewType.Detail && Math.Abs(XYZ.BasisZ.DotProduct(upDir)) > 0.98);
            if (hasVerticalZAxis)
            {
                var levels = new FilteredElementCollector(doc, view.Id)
                    .OfClass(typeof(Level))
                    .Cast<Level>()
                    .Select(lvl =>
                    {
                        double elevMm = Math.Round(RevitUnitConverter.FeetToMm(lvl.Elevation), 2);
                        XYZ pt = new XYZ(viewOrigin.X, viewOrigin.Y, lvl.Elevation);
                        double coordV = Math.Round(RevitUnitConverter.FeetToMm((pt - viewOrigin).DotProduct(upDir)), 2);
                        return new ViewDatumInfo
                        {
                            Id = lvl.Id.ToLongId(),
                            Name = lvl.Name ?? string.Empty,
                            Orientation = "horizontal",
                            CoordAxis = "V",
                            CoordUvMm = coordV,
                            ElevationMm = elevMm
                        };
                    })
                    .OrderBy(l => l.ElevationMm ?? 0)
                    .ToList();

                if (levels.Count > 0)
                {
                    result.Levels = levels;
                }
            }

            var refPlanes = new FilteredElementCollector(doc, view.Id)
                .OfClass(typeof(ReferencePlane))
                .Cast<ReferencePlane>()
                .Select(rp =>
                {
                    XYZ normal = rp.Normal;
                    if (normal.GetLength() < 1e-6) return null;
                    normal = normal.Normalize();

                    if (Math.Abs(normal.DotProduct(viewDir)) > 0.98)
                    {
                        return null;
                    }

                    var (orientation, coordAxis) = ViewCoordinateFrame.ClassifyPlaneOrientation(
                        normal.DotProduct(rightDir), normal.DotProduct(upDir));

                    double? coordUvMm = null;
                    if (coordAxis != null)
                    {
                        XYZ mid = 0.5 * (rp.BubbleEnd + rp.FreeEnd);
                        XYZ axisVec = coordAxis == "U" ? rightDir : upDir;
                        coordUvMm = Math.Round(RevitUnitConverter.FeetToMm((mid - viewOrigin).DotProduct(axisVec)), 2);
                    }

                    return new ViewDatumInfo
                    {
                        Id = rp.Id.ToLongId(),
                        Name = rp.Name ?? string.Empty,
                        Orientation = orientation,
                        CoordAxis = coordAxis,
                        CoordUvMm = coordUvMm
                    };
                })
                .Where(x => x != null)
                .Cast<ViewDatumInfo>()
                .OrderByDescending(r => !string.IsNullOrWhiteSpace(r.Name))
                .ThenBy(r => r.Orientation)
                .ThenBy(r => r.CoordUvMm ?? double.MaxValue)
                .ThenBy(r => r.Name)
                .Take(50)
                .ToList();

            if (refPlanes.Count > 0)
            {
                result.ReferencePlanes = refPlanes;
            }
        }

        private static void PopulateLinksInfo(Document doc, View view, ManageDimensionsResult result)
        {
            var allLinks = new FilteredElementCollector(doc)
                .OfClass(typeof(RevitLinkInstance))
                .Cast<RevitLinkInstance>()
                .ToList();

            if (allLinks.Count == 0)
            {
                return;
            }

            var visibleIds = new HashSet<long>(
                new FilteredElementCollector(doc, view.Id)
                    .OfClass(typeof(RevitLinkInstance))
                    .ToElementIds()
                    .Select(id => id.ToLongId()));

            result.Links = allLinks
                .Select(link =>
                {
                    long id = link.Id.ToLongId();
                    TransformPoint3D? originMm = null;
                    try
                    {
                        originMm = DimensionReferenceResolver.ToPointMm(link.GetTotalTransform().Origin);
                        originMm = new TransformPoint3D(
                            Math.Round(originMm.X, 2),
                            Math.Round(originMm.Y, 2),
                            Math.Round(originMm.Z, 2));
                    }
                    catch (Exception caughtEx)
                    {
                        ExceptionTrace.Log("DimensionInspector", caughtEx);
                        // ignore unloadable transform
                    }

                    return new ViewLinkInfo
                    {
                        LinkInstanceId = id,
                        Name = link.Name ?? string.Empty,
                        IsLoaded = link.GetLinkDocument() != null,
                        VisibleInView = visibleIds.Contains(id),
                        OriginMm = originMm
                    };
                })
                .OrderByDescending(l => l.VisibleInView)
                .ThenByDescending(l => l.IsLoaded)
                .ThenBy(l => l.Name)
                .ToList();
        }
    }
}
