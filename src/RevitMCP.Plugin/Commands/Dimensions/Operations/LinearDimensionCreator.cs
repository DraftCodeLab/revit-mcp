using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Dimensions;
using RevitMCP.Shared.Units;

namespace RevitMCP.Plugin.Commands.Dimensions
{
    internal static class LinearDimensionCreator
    {
        public static void ExecuteCreateLinear(
            Document doc,
            View view,
            ManageDimensionsRequest request,
            ManageDimensionsResult result)
        {
            var frame = DimensionReferenceResolver.BuildViewFrame(view);
            var (resolved, dimLine) = BuildLinearDimensionGeometry(
                doc, view, frame,
                request.Direction,
                request.LineOffsetMm,
                request.LineStartUvMm,
                request.LineEndUvMm,
                request.LineStartMm,
                request.LineEndMm,
                request.Witnesses,
                request.SortWitnesses,
                request.DeduplicateToleranceMm);

            var refArray = new ReferenceArray();
            foreach (var w in resolved)
            {
                refArray.Append(w.Reference);
            }

            DimensionViewHelpers.EnsureView3DSketchPlaneForLine(doc, view, dimLine);

            DimensionType? dimType = DimensionViewHelpers.ResolveDimensionType(doc, request.DimensionTypeId, request.DimensionTypeName, isSpot: false);
            Dimension dim = dimType != null
                ? doc.Create.NewDimension(view, dimLine, refArray, dimType)
                : doc.Create.NewDimension(view, dimLine, refArray);

            if (dim == null)
            {
                throw new InvalidOperationException("Revit returned null from Document.Create.NewDimension.");
            }

            doc.Regenerate();

            bool hasGlobalOverrides = !string.IsNullOrEmpty(request.Prefix) || !string.IsNullOrEmpty(request.Suffix) ||
                                      !string.IsNullOrEmpty(request.Above) || !string.IsNullOrEmpty(request.Below);
            if (hasGlobalOverrides)
            {
                DimensionTextAdjuster.ApplyTextOverrides(dim, request.Prefix, request.Suffix, request.Above, request.Below);
                doc.Regenerate();
            }

            bool useAutoStagger = request.AutoStagger ?? true;
            bool modifiedAfterCreate = false;
            if (useAutoStagger)
            {
                modifiedAfterCreate |= DimensionTextAdjuster.ApplyAutoStagger(doc, dim, view, frame, request.TextAdjustments, resetBeforeStagger: false);
            }

            if (request.TextAdjustments != null && request.TextAdjustments.Count > 0)
            {
                DimensionTextAdjuster.ApplyAdjustments(dim, view, frame, request.TextAdjustments);
                modifiedAfterCreate = true;
            }

            if (modifiedAfterCreate)
            {
                doc.Regenerate();
            }

            var startUv = frame.WorldToUvMm(DimensionReferenceResolver.ToPointMm(dimLine.GetEndPoint(0)));
            var endUv = frame.WorldToUvMm(DimensionReferenceResolver.ToPointMm(dimLine.GetEndPoint(1)));

            result.DimensionId = dim.Id.ToLongId();
            result.TypeName = dim.DimensionType?.Name;
            result.NumberOfSegments = dim.NumberOfSegments;
            result.IsChain = dim.NumberOfSegments > 0;
            result.ValueString = DimensionViewHelpers.SafeGetValueString(dim);
            result.LineUvMm = new UvLineMm
            {
                StartU = startUv.U,
                StartV = startUv.V,
                EndU = endUv.U,
                EndV = endUv.V
            };
            result.BboxUvMm = DimensionViewHelpers.GetBboxUvMm(dim, view, frame);
            result.Segments = DimensionViewHelpers.ExtractSegmentsInfo(dim, view, frame);
            result.ResolvedWitnesses = resolved.Select((w, i) => new ResolvedWitnessInfo
            {
                Index = i,
                Label = w.Label,
                Source = w.Source,
                ElementId = w.ElementId,
                LinkInstanceId = w.LinkInstanceId,
                AxisPositionUvMm = w.AxisCoordMm,
                StableRepresentation = w.StableRepresentation
            }).ToList();
        }

        public static void ExecuteCreateLinearBatch(
            Document doc,
            View view,
            ManageDimensionsRequest request,
            ManageDimensionsResult result)
        {
            if (request.Items == null || request.Items.Count == 0)
            {
                throw new InvalidOperationException("'items' array is required and must be non-empty for create_linear_batch.");
            }

            var frame = DimensionReferenceResolver.BuildViewFrame(view);
            DimensionType? defaultDimType = DimensionViewHelpers.ResolveDimensionType(doc, request.DimensionTypeId, request.DimensionTypeName, isSpot: false);
            var typeNameCache = new Dictionary<string, DimensionType?>(StringComparer.OrdinalIgnoreCase);
            var typeInfoCache = new Dictionary<long, DimensionTypeInfo>();

            var batchResults = new DimensionBatchItemResult?[request.Items.Count];
            var created = new List<(int Index, LinearDimensionBatchItemSpec Spec, Dimension Dim)>(request.Items.Count);
            var staggeredMap = new Dictionary<int, bool>();

            // Phase 1: Create all dimensions in the single transaction.
            for (int i = 0; i < request.Items.Count; i++)
            {
                var item = request.Items[i];
                if (item == null)
                {
                    var nullErr = "Batch item at index " + i + " is null.";
                    if (!request.ContinueOnError) throw new InvalidOperationException(nullErr);
                    batchResults[i] = new DimensionBatchItemResult
                    {
                        Index = i,
                        Success = false,
                        ErrorMessage = nullErr
                    };
                    continue;
                }

                try
                {
                    bool sortWitnesses = item.SortWitnesses ?? request.SortWitnesses;
                    double dedupTol = item.DeduplicateToleranceMm ?? request.DeduplicateToleranceMm;

                    DimensionType? itemType = defaultDimType;
                    if (item.DimensionTypeId.HasValue && item.DimensionTypeId.Value > 0)
                    {
                        itemType = DimensionViewHelpers.ResolveDimensionType(doc, item.DimensionTypeId, null, isSpot: false);
                    }
                    else if (!string.IsNullOrWhiteSpace(item.DimensionTypeName))
                    {
                        string trimmedName = item.DimensionTypeName!.Trim();
                        if (!typeNameCache.TryGetValue(trimmedName, out itemType))
                        {
                            itemType = DimensionViewHelpers.ResolveDimensionType(doc, null, trimmedName, isSpot: false);
                            typeNameCache[trimmedName] = itemType;
                        }
                    }

                    var (resolved, dimLine) = BuildLinearDimensionGeometry(
                        doc, view, frame,
                        item.Direction,
                        item.LineOffsetMm,
                        item.LineStartUvMm,
                        item.LineEndUvMm,
                        item.LineStartMm,
                        item.LineEndMm,
                        item.Witnesses,
                        sortWitnesses,
                        dedupTol);

                    var refArray = new ReferenceArray();
                    foreach (var w in resolved)
                    {
                        refArray.Append(w.Reference);
                    }

                    DimensionViewHelpers.EnsureView3DSketchPlaneForLine(doc, view, dimLine);

                    Dimension dim = itemType != null
                        ? doc.Create.NewDimension(view, dimLine, refArray, itemType)
                        : doc.Create.NewDimension(view, dimLine, refArray);

                    if (dim == null)
                    {
                        throw new InvalidOperationException("Revit returned null from Document.Create.NewDimension.");
                    }

                    string? prefix = item.Prefix ?? request.Prefix;
                    string? suffix = item.Suffix ?? request.Suffix;
                    string? above = item.Above ?? request.Above;
                    string? below = item.Below ?? request.Below;
                    if (!string.IsNullOrEmpty(prefix) || !string.IsNullOrEmpty(suffix) ||
                        !string.IsNullOrEmpty(above) || !string.IsNullOrEmpty(below))
                    {
                        DimensionTextAdjuster.ApplyTextOverrides(dim, prefix, suffix, above, below);
                    }

                    created.Add((i, item, dim));
                }
                catch (Exception ex)
                {
                    if (!request.ContinueOnError)
                    {
                        throw new InvalidOperationException($"Batch item [{i}] ({item.Label ?? "unnamed"}): {ex.Message}", ex);
                    }

                    batchResults[i] = new DimensionBatchItemResult
                    {
                        Index = i,
                        Label = item.Label,
                        Success = false,
                        ErrorMessage = ex.Message
                    };
                }
            }

            // Phase 2: Single doc.Regenerate() before computing resting bboxes and stagger positions.
            if (created.Count > 0)
            {
                doc.Regenerate();
            }

            // Phase 3: Apply deterministic autoStagger and explicit text adjustments.
            bool anyModified = false;
            foreach (var entry in created)
            {
                try
                {
                    bool useAutoStagger = entry.Spec.AutoStagger ?? request.AutoStagger ?? true;
                    bool staggered = false;
                    if (useAutoStagger)
                    {
                        staggered = DimensionTextAdjuster.ApplyAutoStagger(
                            doc, entry.Dim, view, frame, entry.Spec.TextAdjustments,
                            resetBeforeStagger: false, typeCache: typeInfoCache);
                        anyModified |= staggered;
                    }

                    if (entry.Spec.TextAdjustments != null && entry.Spec.TextAdjustments.Count > 0)
                    {
                        DimensionTextAdjuster.ApplyAdjustments(entry.Dim, view, frame, entry.Spec.TextAdjustments);
                        anyModified = true;
                    }

                    staggeredMap[entry.Index] = staggered;
                }
                catch (Exception ex)
                {
                    if (!request.ContinueOnError)
                    {
                        throw new InvalidOperationException($"Batch item [{entry.Index}] ({entry.Spec.Label ?? "unnamed"}) text adjustment failed: {ex.Message}", ex);
                    }

                    batchResults[entry.Index] = new DimensionBatchItemResult
                    {
                        Index = entry.Index,
                        Label = entry.Spec.Label,
                        Success = false,
                        DimensionId = entry.Dim.Id.ToLongId(),
                        NumberOfSegments = entry.Dim.NumberOfSegments,
                        ValueString = DimensionViewHelpers.SafeGetValueString(entry.Dim),
                        ErrorMessage = $"Dimension created but text adjustment failed: {ex.Message}"
                    };
                }
            }

            // Phase 4: Final doc.Regenerate() if any text positions changed.
            if (anyModified)
            {
                doc.Regenerate();
            }

            // Phase 5: Assemble compact per-item results.
            var createdIds = new HashSet<long>();
            foreach (var entry in created)
            {
                long dimId = entry.Dim.Id.ToLongId();
                createdIds.Add(dimId);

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

            // Phase 6: Detect 2D text-label overlaps involving the newly created dimensions.
            if (request.DetectOverlaps && createdIds.Count > 0)
            {
                var labelBoxes = DimensionViewHelpers.CollectViewLabelBoxes(doc, view, frame, typeInfoCache);
                var (overlaps, totalOverlapCount) = DimensionTextOverlapDetector.DetectOverlaps(
                    labelBoxes, focusDimensionIds: createdIds, maxOverlaps: request.MaxOverlaps);
                result.TextOverlaps = overlaps;
                result.TotalOverlapCount = totalOverlapCount;
            }
        }

        private static (List<ResolvedWitness> Resolved, Line DimLine) BuildLinearDimensionGeometry(
            Document doc,
            View view,
            ViewCoordinateFrame frame,
            string? direction,
            double? lineOffsetMm,
            UvPointMm? lineStartUvMm,
            UvPointMm? lineEndUvMm,
            TransformPoint3D? lineStartMm,
            TransformPoint3D? lineEndMm,
            List<DimensionWitnessSpec>? witnesses,
            bool sortWitnesses,
            double deduplicateToleranceMm)
        {
            if (witnesses == null || witnesses.Count == 0)
            {
                throw new InvalidOperationException("'witnesses' array is required for create_linear.");
            }

            string dirStr = (direction ?? "horizontal").Trim().ToLowerInvariant();
            bool hasExplicitLine = (lineStartUvMm != null && lineEndUvMm != null) ||
                                   (lineStartMm != null && lineEndMm != null);

            if (dirStr == "aligned" && !hasExplicitLine)
            {
                throw new InvalidOperationException(
                    "direction='aligned' requires explicit 'lineStartUvMm'+'lineEndUvMm' or 'lineStartMm'+'lineEndMm' defining the dimension line direction and position.");
            }

            XYZ measureDir;
            XYZ? explicitStart = null;
            XYZ? explicitEnd = null;
            if (hasExplicitLine)
            {
                explicitStart = DimensionViewHelpers.ResolveLineEndpoint(lineStartUvMm, lineStartMm, frame);
                explicitEnd = DimensionViewHelpers.ResolveLineEndpoint(lineEndUvMm, lineEndMm, frame);
                XYZ diff = explicitEnd - explicitStart;
                if (diff.GetLength() < RevitUnitConverter.MmToFeet(1.0))
                {
                    throw new InvalidOperationException("Explicit dimension line start and end points are identical.");
                }
                measureDir = diff.Normalize();
            }
            else if (dirStr == "vertical" || dirStr == "v" || dirStr == "y")
            {
                measureDir = view.UpDirection.Normalize();
            }
            else
            {
                measureDir = view.RightDirection.Normalize();
            }

            var resolved = DimensionReferenceResolver.ResolveWitnesses(
                doc, view, frame, measureDir,
                witnesses, sortWitnesses, deduplicateToleranceMm);

            Line dimLine;
            if (hasExplicitLine)
            {
                dimLine = Line.CreateBound(explicitStart!, explicitEnd!);
            }
            else
            {
                if (!lineOffsetMm.HasValue)
                {
                    throw new InvalidOperationException(
                        "'lineOffsetMm' is required unless explicit 'lineStartUvMm'+'lineEndUvMm' or 'lineStartMm'+'lineEndMm' are provided.");
                }

                double offsetFeet = RevitUnitConverter.MmToFeet(lineOffsetMm.Value);
                XYZ perpDir = (dirStr == "vertical" || dirStr == "v" || dirStr == "y")
                    ? view.RightDirection.Normalize()
                    : view.UpDirection.Normalize();

                double minCoord = resolved.Min(w => w.AxisCoordFeet);
                double maxCoord = resolved.Max(w => w.AxisCoordFeet);
                double tailFeet = RevitUnitConverter.MmToFeet(200.0);

                XYZ basePt = view.Origin + offsetFeet * perpDir;
                XYZ lineStart = basePt + (minCoord - tailFeet) * measureDir;
                XYZ lineEnd = basePt + (maxCoord + tailFeet) * measureDir;
                dimLine = Line.CreateBound(lineStart, lineEnd);
            }

            return (resolved, dimLine);
        }
    }
}
