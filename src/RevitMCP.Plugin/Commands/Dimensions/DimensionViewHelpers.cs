using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.Dimensions;
using RevitMCP.Shared.Scripting;
using RevitMCP.Shared.Units;

namespace RevitMCP.Plugin.Commands.Dimensions
{
    internal static class DimensionViewHelpers
    {
        public static View ResolveTargetView(Document doc, ManageDimensionsRequest request)
        {
            if (request.ViewId.HasValue && request.ViewId.Value > 0)
            {
                var v = doc.GetElement(ElementIdExtensions.FromLongId(request.ViewId.Value)) as View
                    ?? throw new InvalidOperationException($"View {request.ViewId.Value} not found.");
                return v;
            }

            if (string.Equals(request.Action, "adjust_text", StringComparison.OrdinalIgnoreCase) &&
                request.DimensionId.HasValue && request.DimensionId.Value > 0)
            {
                var dim = doc.GetElement(ElementIdExtensions.FromLongId(request.DimensionId.Value)) as Dimension;
                if (dim != null && dim.OwnerViewId != ElementId.InvalidElementId)
                {
                    if (doc.GetElement(dim.OwnerViewId) is View ownerView)
                    {
                        return ownerView;
                    }
                }
            }

            if (string.Equals(request.Action, "adjust_text_batch", StringComparison.OrdinalIgnoreCase) &&
                request.AdjustItems != null)
            {
                foreach (var item in request.AdjustItems)
                {
                    if (item != null && item.DimensionId > 0)
                    {
                        var dim = doc.GetElement(ElementIdExtensions.FromLongId(item.DimensionId)) as Dimension;
                        if (dim != null && dim.OwnerViewId != ElementId.InvalidElementId &&
                            doc.GetElement(dim.OwnerViewId) is View ownerView)
                        {
                            return ownerView;
                        }
                    }
                }
            }

            return doc.ActiveView ?? throw new InvalidOperationException("No active view found in Revit document.");
        }

        public static (View View, ViewCoordinateFrame Frame) ResolveOwnerViewAndFrame(
            Document doc,
            Dimension dim,
            View fallbackView,
            ViewCoordinateFrame fallbackFrame,
            Dictionary<long, (View View, ViewCoordinateFrame Frame)> viewCache)
        {
            if (dim.OwnerViewId != ElementId.InvalidElementId)
            {
                long vid = dim.OwnerViewId.ToLongId();
                if (viewCache.TryGetValue(vid, out var cached))
                {
                    return cached;
                }

                if (doc.GetElement(dim.OwnerViewId) is View ownerView)
                {
                    var entry = (ownerView, DimensionReferenceResolver.BuildViewFrame(ownerView));
                    viewCache[vid] = entry;
                    return entry;
                }
            }

            return (fallbackView, fallbackFrame);
        }

        public static DimensionBatchItemResult BuildCompactBatchItemResult(
            int index,
            string? label,
            Dimension dim,
            bool autoStaggered)
        {
            List<string>? segVals = null;
            if (dim.NumberOfSegments > 0)
            {
                segVals = new List<string>(dim.NumberOfSegments);
                foreach (DimensionSegment seg in dim.Segments)
                {
                    segVals.Add(SafeGetSegmentValueString(seg) ?? string.Empty);
                }
            }

            return new DimensionBatchItemResult
            {
                Index = index,
                Label = label,
                Success = true,
                DimensionId = dim.Id.ToLongId(),
                NumberOfSegments = dim.NumberOfSegments,
                ValueString = SafeGetValueString(dim),
                SegmentValues = segVals,
                AutoStaggered = autoStaggered
            };
        }

        public static void FinalizeBatchSummary(ManageDimensionsResult result, DimensionBatchItemResult?[] batchResults)
        {
            var list = new List<DimensionBatchItemResult>(batchResults.Length);
            int succeeded = 0;
            int failed = 0;

            for (int i = 0; i < batchResults.Length; i++)
            {
                var item = batchResults[i] ?? new DimensionBatchItemResult
                {
                    Index = i,
                    Success = false,
                    ErrorMessage = "Unknown batch processing error."
                };
                list.Add(item);
                if (item.Success) succeeded++;
                else failed++;
            }

            result.TotalRequested = list.Count;
            result.SucceededCount = succeeded;
            result.FailedCount = failed;
            result.BatchResults = list;

            if (list.Count > 0 && succeeded == 0)
            {
                result.Success = false;
                result.ErrorMessage = "All batch items failed. See batchResults for details.";
            }
        }

        public static XYZ ResolveLineEndpoint(UvPointMm? uvMm, TransformPoint3D? worldMm, ViewCoordinateFrame frame)
        {
            if (uvMm != null)
            {
                return DimensionReferenceResolver.ToXyzFeet(frame.UvToWorldMm(uvMm));
            }
            if (worldMm != null)
            {
                return DimensionReferenceResolver.ToXyzFeet(frame.ProjectToViewPlaneMm(worldMm));
            }
            throw new InvalidOperationException("Missing line endpoint coordinates.");
        }

        public static DimensionType? ResolveDimensionType(
            Document doc,
            long? typeId,
            string? typeName,
            bool isSpot)
        {
            if (typeId.HasValue && typeId.Value > 0)
            {
                var dt = doc.GetElement(ElementIdExtensions.FromLongId(typeId.Value)) as DimensionType
                    ?? throw new InvalidOperationException($"DimensionType {typeId.Value} not found.");
                return dt;
            }

            if (!string.IsNullOrWhiteSpace(typeName))
            {
                string trimmed = typeName!.Trim();
                var candidates = new FilteredElementCollector(doc)
                    .OfClass(typeof(DimensionType))
                    .Cast<DimensionType>()
                    .Where(dt => isSpot
                        ? dt.StyleType == DimensionStyleType.SpotElevation
                        : (dt.StyleType == DimensionStyleType.Linear || dt.StyleType == DimensionStyleType.LinearFixed))
                    .ToList();

                var exact = candidates.FirstOrDefault(dt => string.Equals(dt.Name, trimmed, StringComparison.OrdinalIgnoreCase));
                if (exact != null) return exact;

                var partial = candidates.FirstOrDefault(dt => dt.Name.IndexOf(trimmed, StringComparison.OrdinalIgnoreCase) >= 0);
                if (partial != null) return partial;

                throw new InvalidOperationException($"DimensionType '{trimmed}' not found.");
            }

            return null;
        }

        public static DimensionTypeInfo BuildDimensionTypeInfo(DimensionType dt, int viewScale)
        {
            double textSizeFt = dt.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() ?? 0;
            double textSizePaperMm = textSizeFt > 0 ? Math.Round(RevitUnitConverter.FeetToMm(textSizeFt), 2) : 2.5;
            double widthScale = dt.get_Parameter(BuiltInParameter.TEXT_WIDTH_SCALE)?.AsDouble() ?? 1.0;
            string? fontName = dt.get_Parameter(BuiltInParameter.TEXT_FONT)?.AsString();

            return new DimensionTypeInfo
            {
                Id = dt.Id.ToLongId(),
                Name = dt.Name,
                StyleType = dt.StyleType.ToString(),
                TextSizePaperMm = textSizePaperMm,
                TextHeightModelMm = DimensionTextMetrics.ComputeTextHeightModelMm(textSizePaperMm, viewScale),
                TextWidthScale = Math.Round(widthScale, 3),
                FontName = fontName
            };
        }

        public static List<DimensionLabelBoxInput> CollectViewLabelBoxes(
            Document doc,
            View view,
            ViewCoordinateFrame frame,
            Dictionary<long, DimensionTypeInfo>? typeCache = null)
        {
            var boxes = new List<DimensionLabelBoxInput>();
            var dims = new FilteredElementCollector(doc, view.Id)
                .OfClass(typeof(Dimension))
                .Cast<Dimension>();

            foreach (var d in dims)
            {
                if (d is SpotDimension) continue;

                Line? curveLine = null;
                try { curveLine = d.Curve as Line; }
                catch (Exception caughtEx) { ExceptionTrace.Log("DimensionViewHelpers", caughtEx); }

                if (curveLine == null) continue;

                XYZ dir = curveLine.Direction;
                double dirU = dir.DotProduct(view.RightDirection);
                double dirV = dir.DotProduct(view.UpDirection);
                long dimId = d.Id.ToLongId();

                var segs = ExtractSegmentsInfo(d, view, frame, typeCache);
                foreach (var seg in segs)
                {
                    var pos = seg.TextPositionUvMm ?? seg.OriginUvMm;
                    if (pos == null) continue;

                    boxes.Add(new DimensionLabelBoxInput
                    {
                        DimensionId = dimId,
                        SegmentIndex = seg.Index,
                        ValueString = seg.ValueString,
                        TextPositionUvMm = pos,
                        EstimatedTextWidthMm = seg.EstimatedTextWidthMm,
                        TextHeightModelMm = seg.TextHeightModelMm,
                        LineDirU = dirU,
                        LineDirV = dirV
                    });
                }
            }

            return boxes;
        }

        public static List<DimensionSegmentInfo> ExtractSegmentsInfo(
            Dimension dim,
            View view,
            ViewCoordinateFrame frame,
            Dictionary<long, DimensionTypeInfo>? typeCache = null)
        {
            DimensionTypeInfo dtInfo;
            if (dim.DimensionType != null)
            {
                long dtId = dim.DimensionType.Id.ToLongId();
                if (typeCache != null && typeCache.TryGetValue(dtId, out var cachedDt))
                {
                    dtInfo = cachedDt;
                }
                else
                {
                    dtInfo = BuildDimensionTypeInfo(dim.DimensionType, view.Scale);
                    if (typeCache != null)
                    {
                        typeCache[dtId] = dtInfo;
                    }
                }
            }
            else
            {
                dtInfo = new DimensionTypeInfo
                {
                    TextHeightModelMm = DimensionTextMetrics.ComputeTextHeightModelMm(2.5, view.Scale),
                    TextWidthScale = 1.0
                };
            }

            double staggerStep = DimensionTextMetrics.RecommendedStaggerStepMm(dtInfo.TextHeightModelMm);
            var list = new List<DimensionSegmentInfo>();

            if (dim.NumberOfSegments == 0)
            {
                double valMm = dim.Value.HasValue ? Math.Round(RevitUnitConverter.FeetToMm(dim.Value.Value), 2) : 0;
                string valStr = SafeGetValueString(dim) ?? $"{valMm:F0}";
                double estW = DimensionTextMetrics.EstimateTextWidthMm(valStr, dtInfo.TextHeightModelMm, dtInfo.TextWidthScale);

                list.Add(new DimensionSegmentInfo
                {
                    Index = 0,
                    ValueMm = valMm,
                    ValueString = valStr,
                    OriginUvMm = TryPointToUv(frame, () => dim.Origin),
                    TextPositionUvMm = TryPointToUv(frame, () => dim.TextPosition),
                    LeaderEndUvMm = TryPointToUv(frame, () => dim.LeaderEndPosition),
                    IsTextAdjustable = SafeIsAdjustable(() => dim.IsTextPositionAdjustable()),
                    EstimatedTextWidthMm = estW,
                    TextHeightModelMm = dtInfo.TextHeightModelMm,
                    FitsInSegment = DimensionTextMetrics.FitsInSegment(valMm, estW),
                    RecommendedStaggerStepMm = staggerStep
                });
            }
            else
            {
                int i = 0;
                foreach (DimensionSegment seg in dim.Segments)
                {
                    double valMm = seg.Value.HasValue ? Math.Round(RevitUnitConverter.FeetToMm(seg.Value.Value), 2) : 0;
                    string valStr = SafeGetSegmentValueString(seg) ?? $"{valMm:F0}";
                    double estW = DimensionTextMetrics.EstimateTextWidthMm(valStr, dtInfo.TextHeightModelMm, dtInfo.TextWidthScale);

                    list.Add(new DimensionSegmentInfo
                    {
                        Index = i++,
                        ValueMm = valMm,
                        ValueString = valStr,
                        OriginUvMm = TryPointToUv(frame, () => seg.Origin),
                        TextPositionUvMm = TryPointToUv(frame, () => seg.TextPosition),
                        LeaderEndUvMm = TryPointToUv(frame, () => seg.LeaderEndPosition),
                        IsTextAdjustable = SafeIsAdjustable(() => seg.IsTextPositionAdjustable()),
                        EstimatedTextWidthMm = estW,
                        TextHeightModelMm = dtInfo.TextHeightModelMm,
                        FitsInSegment = DimensionTextMetrics.FitsInSegment(valMm, estW),
                        RecommendedStaggerStepMm = staggerStep
                    });
                }
            }

            return list;
        }

        public static UvBoxMm? GetBboxUvMm(Element elem, View view, ViewCoordinateFrame frame)
        {
            try
            {
                var bb = elem.get_BoundingBox(view);
                if (bb == null) return null;
                return frame.WorldAabbToUvBoxMm(
                    DimensionReferenceResolver.ToPointMm(bb.Min),
                    DimensionReferenceResolver.ToPointMm(bb.Max));
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("DimensionViewHelpers", caughtEx);
                return null;
            }
        }

        public static UvPointMm? TryPointToUv(ViewCoordinateFrame frame, Func<XYZ> getter)
        {
            try
            {
                XYZ pt = getter();
                if (pt == null) return null;
                return frame.WorldToUvMm(DimensionReferenceResolver.ToPointMm(pt));
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("DimensionViewHelpers", caughtEx);
                return null;
            }
        }

        public static bool SafeIsAdjustable(Func<bool> getter)
        {
            try { return getter(); }
            catch (Exception caughtEx) { ExceptionTrace.Log("DimensionViewHelpers", caughtEx); return false; }
        }

        public static string? SafeGetValueString(Dimension d)
        {
            try { return d.ValueString; }
            catch (Exception caughtEx) { ExceptionTrace.Log("DimensionViewHelpers", caughtEx); return null; }
        }

        public static string? SafeGetSegmentValueString(DimensionSegment seg)
        {
            try { return seg.ValueString; }
            catch (Exception caughtEx) { ExceptionTrace.Log("DimensionViewHelpers", caughtEx); return null; }
        }

        public static string FindWarningReason(List<WarningRecord>? warnings, long elementId)
        {
            if (warnings == null || warnings.Count == 0)
            {
                return string.Empty;
            }

            WarningRecord? match = warnings.FirstOrDefault(w =>
                w.ElementIds != null &&
                w.ElementIds.Contains(elementId) &&
                !string.IsNullOrWhiteSpace(w.Message));

            match ??= warnings.FirstOrDefault(w =>
                string.Equals(w.Severity, "Error", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(w.Message));

            return match != null ? " " + match.Message : string.Empty;
        }

        public static void EnsureView3DSketchPlaneForLine(Document doc, View view, Line dimLine)
        {
            if (view is not View3D) return;

            try
            {
                XYZ p0 = dimLine.GetEndPoint(0);
                XYZ dir = dimLine.Direction.Normalize();

                Plane? currentPlane = view.SketchPlane?.GetPlane();
                if (currentPlane != null)
                {
                    double dist = Math.Abs(currentPlane.Normal.DotProduct(p0 - currentPlane.Origin));
                    double dirDot = Math.Abs(currentPlane.Normal.DotProduct(dir));
                    if (dist < 1e-4 && dirDot < 1e-4)
                    {
                        return;
                    }
                }

                XYZ normal;
                if (Math.Abs(dir.Z) < 1e-4)
                {
                    // Horizontal dimension line -> horizontal plane at p0.Z
                    normal = XYZ.BasisZ;
                }
                else
                {
                    // Vertical or sloped dimension line -> plane containing dimLine and facing camera
                    XYZ cross = dir.CrossProduct(XYZ.BasisZ);
                    if (cross.GetLength() < 1e-4)
                    {
                        // Strictly vertical line: pick a horizontal normal aligned with camera view direction
                        XYZ camHoriz = new XYZ(view.ViewDirection.X, view.ViewDirection.Y, 0);
                        normal = camHoriz.GetLength() > 1e-4 ? camHoriz.Normalize() : XYZ.BasisY;
                    }
                    else
                    {
                        normal = cross.Normalize();
                    }
                }

                Plane plane = Plane.CreateByNormalAndOrigin(normal, p0);
                view.SketchPlane = SketchPlane.Create(doc, plane);
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("DimensionViewHelpers", caughtEx);
                // Let Revit report any remaining sketch-plane issue on NewDimension
            }
        }
    }
}
