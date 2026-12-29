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
    internal static class DimensionTextAdjuster
    {
        public static void ExecuteAdjustText(
            Document doc,
            View view,
            ManageDimensionsRequest request,
            ManageDimensionsResult result)
        {
            if (!request.DimensionId.HasValue || request.DimensionId.Value <= 0)
            {
                throw new InvalidOperationException("'dimensionId' is required for adjust_text.");
            }

            bool useAutoStagger = request.AutoStagger ?? false;
            bool hasExplicit = request.Adjustments != null && request.Adjustments.Count > 0;

            if (!useAutoStagger && !hasExplicit)
            {
                throw new InvalidOperationException("Provide 'adjustments' array or set 'autoStagger: true' for adjust_text.");
            }

            var dim = doc.GetElement(ElementIdExtensions.FromLongId(request.DimensionId.Value)) as Dimension
                ?? throw new InvalidOperationException($"Dimension {request.DimensionId.Value} not found.");

            var frame = DimensionReferenceResolver.BuildViewFrame(view);
            bool anyApplied = false;

            if (useAutoStagger)
            {
                anyApplied |= ApplyAutoStagger(doc, dim, view, frame, request.Adjustments, resetBeforeStagger: true);
            }

            if (hasExplicit)
            {
                ApplyAdjustments(dim, view, frame, request.Adjustments!);
                anyApplied = true;
            }

            if (anyApplied)
            {
                doc.Regenerate();
            }

            result.DimensionId = dim.Id.ToLongId();
            result.TypeName = dim.DimensionType?.Name;
            result.NumberOfSegments = dim.NumberOfSegments;
            result.IsChain = dim.NumberOfSegments > 0;
            result.ValueString = DimensionViewHelpers.SafeGetValueString(dim);
            result.BboxUvMm = DimensionViewHelpers.GetBboxUvMm(dim, view, frame);
            result.Segments = DimensionViewHelpers.ExtractSegmentsInfo(dim, view, frame);
        }

        public static void ExecuteAdjustTextBatch(
            Document doc,
            View defaultView,
            ManageDimensionsRequest request,
            ManageDimensionsResult result)
        {
            if (request.AdjustItems == null || request.AdjustItems.Count == 0)
            {
                throw new InvalidOperationException("'adjustItems' array is required and must be non-empty for adjust_text_batch.");
            }

            var defaultFrame = DimensionReferenceResolver.BuildViewFrame(defaultView);
            var viewCache = new Dictionary<long, (View View, ViewCoordinateFrame Frame)>
            {
                [defaultView.Id.ToLongId()] = (defaultView, defaultFrame)
            };
            var typeInfoCache = new Dictionary<long, DimensionTypeInfo>();

            var batchResults = new DimensionBatchItemResult?[request.AdjustItems.Count];
            var validated = new List<(int Index, AdjustDimensionBatchItemSpec Spec, Dimension Dim, View View, ViewCoordinateFrame Frame, bool UseAutoStagger, bool HasExplicit)>(request.AdjustItems.Count);
            bool anyPreReset = false;

            // Phase 1: Validate targets, adjustability, and perform all pre-resets before a single Regenerate().
            for (int i = 0; i < request.AdjustItems.Count; i++)
            {
                var item = request.AdjustItems[i];
                if (item == null)
                {
                    var nullErr = "Batch item at index " + i + " is null.";
                    if (!request.ContinueOnError) throw new InvalidOperationException(nullErr);
                    batchResults[i] = new DimensionBatchItemResult { Index = i, Success = false, ErrorMessage = nullErr };
                    continue;
                }

                try
                {
                    if (item.DimensionId <= 0)
                    {
                        throw new InvalidOperationException("'dimensionId' must be positive.");
                    }

                    bool useAutoStagger = item.AutoStagger ?? request.AutoStagger ?? false;
                    bool hasExplicit = item.Adjustments != null && item.Adjustments.Count > 0;
                    if (!useAutoStagger && !hasExplicit)
                    {
                        throw new InvalidOperationException("Provide 'adjustments' or set 'autoStagger: true'.");
                    }

                    var dim = doc.GetElement(ElementIdExtensions.FromLongId(item.DimensionId)) as Dimension
                        ?? throw new InvalidOperationException($"Dimension {item.DimensionId} not found.");

                    (View ownerView, ViewCoordinateFrame ownerFrame) = DimensionViewHelpers.ResolveOwnerViewAndFrame(doc, dim, defaultView, defaultFrame, viewCache);

                    var explicitExcluded = new HashSet<int>();
                    if (hasExplicit)
                    {
                        ValidateAdjustmentsAndPreReset(dim, item.Adjustments!, performReset: false, out _);
                        foreach (var adj in item.Adjustments!)
                        {
                            if (adj != null) explicitExcluded.Add(adj.SegmentIndex ?? 0);
                        }
                    }

                    if (useAutoStagger)
                    {
                        anyPreReset |= ResetNonExcludedSegments(dim, explicitExcluded);
                    }

                    if (hasExplicit)
                    {
                        ValidateAdjustmentsAndPreReset(dim, item.Adjustments!, performReset: true, out bool explicitReset);
                        anyPreReset |= explicitReset;
                    }

                    validated.Add((i, item, dim, ownerView, ownerFrame, useAutoStagger, hasExplicit));
                }
                catch (Exception ex)
                {
                    if (!request.ContinueOnError)
                    {
                        throw new InvalidOperationException($"Adjust batch item [{i}] (Dim {item.DimensionId}): {ex.Message}", ex);
                    }

                    batchResults[i] = new DimensionBatchItemResult
                    {
                        Index = i,
                        Label = item.Label,
                        DimensionId = item.DimensionId > 0 ? item.DimensionId : (long?)null,
                        Success = false,
                        ErrorMessage = ex.Message
                    };
                }
            }

            // Phase 2: Single doc.Regenerate() after all pre-resets.
            if (anyPreReset)
            {
                doc.Regenerate();
            }

            // Phase 3: Apply autoStagger and explicit adjustments.
            bool anyModified = false;
            var staggeredMap = new Dictionary<int, bool>();
            foreach (var entry in validated)
            {
                try
                {
                    bool staggered = false;
                    if (entry.UseAutoStagger)
                    {
                        staggered = ApplyAutoStagger(
                            doc, entry.Dim, entry.View, entry.Frame, entry.Spec.Adjustments,
                            resetBeforeStagger: false, typeCache: typeInfoCache);
                        anyModified |= staggered;
                    }

                    if (entry.HasExplicit)
                    {
                        ApplyAdjustments(entry.Dim, entry.View, entry.Frame, entry.Spec.Adjustments!, skipPreReset: true);
                        anyModified = true;
                    }

                    staggeredMap[entry.Index] = staggered;
                }
                catch (Exception ex)
                {
                    if (!request.ContinueOnError)
                    {
                        throw new InvalidOperationException($"Adjust batch item [{entry.Index}] (Dim {entry.Spec.DimensionId}): {ex.Message}", ex);
                    }

                    batchResults[entry.Index] = new DimensionBatchItemResult
                    {
                        Index = entry.Index,
                        Label = entry.Spec.Label,
                        DimensionId = entry.Dim.Id.ToLongId(),
                        Success = false,
                        ErrorMessage = ex.Message
                    };
                }
            }

            // Phase 4: Final doc.Regenerate().
            if (anyModified)
            {
                doc.Regenerate();
            }

            // Phase 5: Assemble compact per-item results.
            var adjustedIds = new HashSet<long>();
            foreach (var entry in validated)
            {
                long dimId = entry.Dim.Id.ToLongId();
                adjustedIds.Add(dimId);

                if (batchResults[entry.Index] != null)
                {
                    continue;
                }

                batchResults[entry.Index] = DimensionViewHelpers.BuildCompactBatchItemResult(
                    entry.Index,
                    entry.Spec.Label,
                    entry.Dim,
                    staggeredMap.TryGetValue(entry.Index, out bool stag) && stag);
            }

            DimensionViewHelpers.FinalizeBatchSummary(result, batchResults);

            // Phase 6: Detect remaining 2D text-label overlaps involving the adjusted dimensions.
            if (request.DetectOverlaps && adjustedIds.Count > 0)
            {
                var labelBoxes = DimensionViewHelpers.CollectViewLabelBoxes(doc, defaultView, defaultFrame, typeInfoCache);
                var (overlaps, totalOverlapCount) = DimensionTextOverlapDetector.DetectOverlaps(
                    labelBoxes, focusDimensionIds: adjustedIds, maxOverlaps: request.MaxOverlaps);
                result.TextOverlaps = overlaps;
                result.TotalOverlapCount = totalOverlapCount;
            }
        }

        public static bool ApplyAutoStagger(
            Document doc,
            Dimension dim,
            View view,
            ViewCoordinateFrame frame,
            IReadOnlyList<DimensionTextAdjustmentSpec>? explicitAdjustments,
            bool resetBeforeStagger,
            Dictionary<long, DimensionTypeInfo>? typeCache = null)
        {
            var excluded = new HashSet<int>();
            if (explicitAdjustments != null)
            {
                foreach (var adj in explicitAdjustments)
                {
                    if (adj != null) excluded.Add(adj.SegmentIndex ?? 0);
                }
            }

            if (resetBeforeStagger && ResetNonExcludedSegments(dim, excluded))
            {
                doc.Regenerate();
            }

            var segInfos = DimensionViewHelpers.ExtractSegmentsInfo(dim, view, frame, typeCache);
            var inputs = segInfos
                .Where(s => s.OriginUvMm != null)
                .Select(s => new StaggerSegmentInput
                {
                    SegmentIndex = s.Index,
                    OriginUvMm = s.OriginUvMm!,
                    ValueMm = s.ValueMm,
                    EstimatedTextWidthMm = s.EstimatedTextWidthMm,
                    TextHeightModelMm = s.TextHeightModelMm,
                    FitsInSegment = s.FitsInSegment,
                    IsTextAdjustable = s.IsTextAdjustable
                })
                .ToList();

            if (inputs.Count == 0)
            {
                return false;
            }

            var (dirU, dirV) = GetDimensionLineDirectionUv(dim, view);
            var unstaggeredBbox = DimensionViewHelpers.GetBboxUvMm(dim, view, frame);
            double refH = inputs.Max(x => x.TextHeightModelMm);
            int preferredPerpSign = DimensionTextStaggerPlanner.ComputePreferredPerpSign(
                unstaggeredBbox, inputs[0].OriginUvMm, dirU, dirV, refH);

            var autoAdjustments = DimensionTextStaggerPlanner.ComputeAdjustments(
                inputs, dirU, dirV, fromOrigin: false, excludedSegmentIndices: excluded, preferredPerpSign: preferredPerpSign);

            if (autoAdjustments.Count == 0)
            {
                return false;
            }

            ApplyAdjustments(dim, view, frame, autoAdjustments);
            return true;
        }

        public static void ApplyAdjustments(
            Dimension dim,
            View view,
            ViewCoordinateFrame frame,
            IReadOnlyList<DimensionTextAdjustmentSpec> adjustments,
            bool skipPreReset = false)
        {
            bool isChain = dim.NumberOfSegments > 0;

            ValidateAdjustmentsAndPreReset(dim, adjustments, performReset: !skipPreReset, out bool anyPreReset);

            if (anyPreReset)
            {
                dim.Document.Regenerate();
            }

            foreach (var adj in adjustments)
            {
                if (adj == null) continue;

                if (!isChain)
                {
                    if (adj.Reset)
                    {
                        dim.ResetTextPosition();
                    }
                    else
                    {
                        XYZ? newPos = ComputeNewTextPosition(
                            () => dim.TextPosition,
                            () => dim.IsTextPositionAdjustable(),
                            adj, view, frame);
                        if (newPos != null)
                        {
                            dim.TextPosition = newPos;
                        }
                    }

                    ApplySegmentTextLabels(dim, adj);
                }
                else
                {
                    int segIdx = adj.SegmentIndex ?? 0;
                    DimensionSegment seg = dim.Segments.get_Item(segIdx);
                    if (adj.Reset)
                    {
                        seg.ResetTextPosition();
                    }
                    else
                    {
                        XYZ? newPos = ComputeNewTextPosition(
                            () => seg.TextPosition,
                            () => seg.IsTextPositionAdjustable(),
                            adj, view, frame);
                        if (newPos != null)
                        {
                            seg.TextPosition = newPos;
                        }
                    }

                    ApplySegmentTextLabels(seg, adj);
                }
            }
        }

        public static void ApplyTextOverrides(Dimension dim, string? prefix, string? suffix, string? above, string? below)
        {
            if (prefix == null && suffix == null && above == null && below == null) return;

            if (dim.NumberOfSegments == 0)
            {
                if (prefix != null) dim.Prefix = prefix;
                if (suffix != null) dim.Suffix = suffix;
                if (above != null) dim.Above = above;
                if (below != null) dim.Below = below;
            }
            else
            {
                foreach (DimensionSegment seg in dim.Segments)
                {
                    if (prefix != null) seg.Prefix = prefix;
                    if (suffix != null) seg.Suffix = suffix;
                    if (above != null) seg.Above = above;
                    if (below != null) seg.Below = below;
                }
            }
        }

        private static bool ResetNonExcludedSegments(Dimension dim, HashSet<int> excluded)
        {
            bool anyReset = false;
            if (dim.NumberOfSegments == 0)
            {
                if (!excluded.Contains(0) && DimensionViewHelpers.SafeIsAdjustable(() => dim.IsTextPositionAdjustable()))
                {
                    dim.ResetTextPosition();
                    anyReset = true;
                }
            }
            else
            {
                for (int i = 0; i < dim.NumberOfSegments; i++)
                {
                    if (excluded.Contains(i)) continue;
                    var seg = dim.Segments.get_Item(i);
                    if (DimensionViewHelpers.SafeIsAdjustable(() => seg.IsTextPositionAdjustable()))
                    {
                        seg.ResetTextPosition();
                        anyReset = true;
                    }
                }
            }
            return anyReset;
        }

        private static (double dirU, double dirV) GetDimensionLineDirectionUv(Dimension dim, View view)
        {
            try
            {
                if (dim.Curve is Line line)
                {
                    XYZ d = line.Direction;
                    return (d.DotProduct(view.RightDirection), d.DotProduct(view.UpDirection));
                }
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("DimensionTextAdjuster", caughtEx);
                // Fallback to horizontal view direction
            }
            return (1.0, 0.0);
        }

        private static void ValidateAdjustmentsAndPreReset(
            Dimension dim,
            IReadOnlyList<DimensionTextAdjustmentSpec> adjustments,
            bool performReset,
            out bool anyPreReset)
        {
            bool isChain = dim.NumberOfSegments > 0;
            anyPreReset = false;

            foreach (var adj in adjustments)
            {
                if (adj == null) continue;

                if (!isChain)
                {
                    if (!adj.Reset && adj.FromOrigin && adj.OffsetUvMm != null && adj.PositionMm == null && adj.PositionUvMm == null)
                    {
                        if (!dim.IsTextPositionAdjustable())
                        {
                            throw new InvalidOperationException("Dimension text position is not adjustable for this segment/dimension.");
                        }
                        if (performReset)
                        {
                            dim.ResetTextPosition();
                            anyPreReset = true;
                        }
                    }
                }
                else
                {
                    int segIdx = adj.SegmentIndex ?? 0;
                    if (segIdx < 0 || segIdx >= dim.NumberOfSegments)
                    {
                        throw new InvalidOperationException(
                            $"segmentIndex {segIdx} is out of range for dimension {dim.Id.ToLongId()} (0..{dim.NumberOfSegments - 1}).");
                    }

                    if (!adj.Reset && adj.FromOrigin && adj.OffsetUvMm != null && adj.PositionMm == null && adj.PositionUvMm == null)
                    {
                        DimensionSegment seg = dim.Segments.get_Item(segIdx);
                        if (!seg.IsTextPositionAdjustable())
                        {
                            throw new InvalidOperationException("Dimension text position is not adjustable for this segment/dimension.");
                        }
                        if (performReset)
                        {
                            seg.ResetTextPosition();
                            anyPreReset = true;
                        }
                    }
                }
            }
        }

        private static XYZ? ComputeNewTextPosition(
            Func<XYZ> getCurrentTextPos,
            Func<bool> isAdjustable,
            DimensionTextAdjustmentSpec adj,
            View view,
            ViewCoordinateFrame frame)
        {
            if (adj.OffsetUvMm == null && adj.PositionUvMm == null && adj.PositionMm == null)
            {
                return null;
            }

            if (!isAdjustable())
            {
                throw new InvalidOperationException("Dimension text position is not adjustable for this segment/dimension.");
            }

            if (adj.PositionMm != null)
            {
                var proj = frame.ProjectToViewPlaneMm(adj.PositionMm);
                return DimensionReferenceResolver.ToXyzFeet(proj);
            }

            if (adj.PositionUvMm != null)
            {
                var worldMm = frame.UvToWorldMm(adj.PositionUvMm);
                return DimensionReferenceResolver.ToXyzFeet(worldMm);
            }

            XYZ basePt = getCurrentTextPos();
            return basePt
                + RevitUnitConverter.MmToFeet(adj.OffsetUvMm!.Du) * view.RightDirection
                + RevitUnitConverter.MmToFeet(adj.OffsetUvMm!.Dv) * view.UpDirection;
        }

        private static void ApplySegmentTextLabels(Dimension dim, DimensionTextAdjustmentSpec adj)
        {
            if (adj.Prefix != null) dim.Prefix = adj.Prefix;
            if (adj.Suffix != null) dim.Suffix = adj.Suffix;
            if (adj.Above != null) dim.Above = adj.Above;
            if (adj.Below != null) dim.Below = adj.Below;
        }

        private static void ApplySegmentTextLabels(DimensionSegment seg, DimensionTextAdjustmentSpec adj)
        {
            if (adj.Prefix != null) seg.Prefix = adj.Prefix;
            if (adj.Suffix != null) seg.Suffix = adj.Suffix;
            if (adj.Above != null) seg.Above = adj.Above;
            if (adj.Below != null) seg.Below = adj.Below;
        }
    }
}
