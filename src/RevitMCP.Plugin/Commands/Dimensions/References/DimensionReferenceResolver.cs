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
    public sealed class ResolvedWitness
    {
        public Reference Reference { get; set; } = null!;
        public string? Label { get; set; }
        public string Source { get; set; } = string.Empty;
        public long ElementId { get; set; }
        public long? LinkInstanceId { get; set; }
        public double AxisCoordFeet { get; set; }
        public double AxisCoordMm => Math.Round(RevitUnitConverter.FeetToMm(AxisCoordFeet), 2);
        public bool HasExactAxisCoord { get; set; } = true;
        public string StableRepresentation { get; set; } = string.Empty;
    }

    public sealed class ExtractedPlanarFace
    {
        public int Index { get; set; }
        public PlanarFace Face { get; set; } = null!;
        public Reference Reference { get; set; } = null!;
        public XYZ WorldOrigin { get; set; } = XYZ.Zero;
        public XYZ WorldNormal { get; set; } = XYZ.BasisZ;
        public Transform? LinkTransform { get; set; }
    }

    public sealed class ExtractedViewEdge
    {
        public int Index { get; set; }
        public Edge Edge { get; set; } = null!;
        public Reference Reference { get; set; } = null!;
        public XYZ WorldPoint { get; set; } = XYZ.Zero;
        public XYZ WorldDirection { get; set; } = XYZ.BasisZ;
        public Transform? LinkTransform { get; set; }
    }

    public static class DimensionReferenceResolver
    {
        public static void ValidateDimensionableView(View view)
            => DimensionViewFrameBuilder.ValidateDimensionableView(view);

        public static ViewCoordinateFrame BuildViewFrame(View view)
            => DimensionViewFrameBuilder.BuildViewFrame(view);

        public static UvBoxMm? TryGetViewCropUvMm(View view, ViewCoordinateFrame frame)
            => DimensionViewFrameBuilder.TryGetViewCropUvMm(view, frame);

        public static List<ResolvedWitness> ResolveWitnesses(
            Document hostDoc,
            View view,
            ViewCoordinateFrame frame,
            XYZ measureDir,
            IReadOnlyList<DimensionWitnessSpec> specs,
            bool sortWitnesses,
            double deduplicateToleranceMm)
        {
            if (specs == null || specs.Count == 0)
            {
                throw new InvalidOperationException("Witnesses list is empty. At least 2 witnesses are required.");
            }

            var resolved = new List<ResolvedWitness>();
            XYZ origin = view.Origin;

            foreach (var spec in specs)
            {
                if (spec == null) continue;
                string src = (spec.Source ?? "face").Trim().ToLowerInvariant();

                switch (src)
                {
                    case "grid":
                        ResolveGridWitness(hostDoc, spec, origin, measureDir, resolved);
                        break;
                    case "level":
                        ResolveLevelWitness(hostDoc, spec, origin, measureDir, resolved);
                        break;
                    case "reference_plane":
                        ResolveReferencePlaneWitness(hostDoc, view, spec, origin, measureDir, resolved);
                        break;
                    case "family_ref":
                        ResolveFamilyRefWitness(hostDoc, spec, origin, measureDir, resolved);
                        break;
                    case "face":
                        ResolveFaceWitness(hostDoc, view, spec, origin, measureDir, resolved);
                        break;
                    case "edge":
                        ResolveEdgeWitness(hostDoc, view, spec, origin, measureDir, resolved);
                        break;
                    default:
                        throw new InvalidOperationException($"Unsupported witness source '{spec.Source}'. Use 'grid', 'level', 'reference_plane', 'face', 'edge', or 'family_ref'.");
                }
            }

            if (sortWitnesses)
            {
                resolved = resolved.OrderBy(w => w.AxisCoordFeet).ToList();
            }

            double dedupTolFeet = RevitUnitConverter.MmToFeet(Math.Max(0, deduplicateToleranceMm));
            if (resolved.Count > 1)
            {
                var unique = new List<ResolvedWitness>();
                foreach (var w in resolved)
                {
                    bool duplicate = unique.Any(u =>
                    {
                        if (!u.HasExactAxisCoord || !w.HasExactAxisCoord)
                        {
                            return !string.IsNullOrEmpty(w.StableRepresentation) &&
                                   string.Equals(u.StableRepresentation, w.StableRepresentation, StringComparison.Ordinal);
                        }
                        return dedupTolFeet > 0 && Math.Abs(u.AxisCoordFeet - w.AxisCoordFeet) <= dedupTolFeet;
                    });
                    if (!duplicate) unique.Add(w);
                }
                resolved = unique;
            }

            if (resolved.Count < 2)
            {
                throw new InvalidOperationException(
                    $"Need at least 2 distinct witness planes along the measurement axis, but resolved only {resolved.Count} after deduplication. " +
                    "Tip: For a single wall whose ends are miter-joined with adjacent walls, dimension between the outer side faces of the two perpendicular adjacent walls, or use source='edge' with side='both'.");
            }

            return resolved;
        }

        public static (ExtractedPlanarFace face, XYZ snappedHostPoint, Transform? linkTransform) ResolveSpotTargetAndPoint(
            Document hostDoc,
            View view,
            ViewCoordinateFrame frame,
            long elementId,
            long? linkInstanceId,
            string side,
            TransformPoint3D? nearPointMm,
            UvPointMm? explicitOriginUvMm,
            TransformPoint3D? explicitOriginMm)
        {
            var elem = DimensionViewFrameBuilder.ResolveElement(hostDoc, elementId, linkInstanceId, out var targetDoc, out var linkInst, out var linkTf);
            var allFaces = DimensionGeometryReferenceResolver.ExtractPlanarFaces(hostDoc, targetDoc, elem, linkInst, linkTf, view);

            XYZ targetNormalAxis = (view.ViewType == ViewType.Section || view.ViewType == ViewType.Elevation)
                ? view.UpDirection
                : view.ViewDirection;

            var candidates = allFaces
                .Where(f => Math.Abs(Math.Abs(f.WorldNormal.DotProduct(targetNormalAxis)) - 1.0) < 0.05)
                .ToList();

            if (candidates.Count == 0)
            {
                candidates = allFaces
                    .Where(f => Math.Abs(Math.Abs(f.WorldNormal.DotProduct(XYZ.BasisZ)) - 1.0) < 0.05)
                    .ToList();
            }

            if (candidates.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Element {elementId} has no suitable planar face for spot elevation (total planar faces: {allFaces.Count}).");
            }

            ExtractedPlanarFace chosen;
            if (nearPointMm != null)
            {
                XYZ nearHost = ToXyzFeet(nearPointMm);
                chosen = candidates
                    .OrderBy(f => Math.Abs((nearHost - f.WorldOrigin).DotProduct(f.WorldNormal)))
                    .ThenBy(f => f.WorldOrigin.DistanceTo(nearHost))
                    .First();
            }
            else
            {
                bool pickBottom = string.Equals(side, "bottom", StringComparison.OrdinalIgnoreCase);
                chosen = pickBottom
                    ? candidates.OrderBy(f => (f.WorldOrigin - view.Origin).DotProduct(targetNormalAxis)).First()
                    : candidates.OrderByDescending(f => (f.WorldOrigin - view.Origin).DotProduct(targetNormalAxis)).First();
            }

            XYZ? explicitHostPt = explicitOriginMm != null
                ? ToXyzFeet(explicitOriginMm)
                : explicitOriginUvMm != null
                    ? ToXyzFeet(frame.UvToWorldMm(explicitOriginUvMm))
                    : null;

            XYZ snappedHostPt = DimensionGeometryReferenceResolver.FindValidPointOnFace(chosen, explicitHostPt, view, frame, linkTf);
            return (chosen, snappedHostPt, linkTf);
        }

        public static List<ExtractedPlanarFace> ExtractPlanarFaces(
            Document hostDoc, Document targetDoc, Element elem, RevitLinkInstance? linkInst, Transform? linkTf, View view)
            => DimensionGeometryReferenceResolver.ExtractPlanarFaces(hostDoc, targetDoc, elem, linkInst, linkTf, view);

        public static List<ExtractedViewEdge> ExtractViewPerpendicularEdges(
            Document hostDoc, Document targetDoc, Element elem, RevitLinkInstance? linkInst, Transform? linkTf, View view)
            => DimensionGeometryReferenceResolver.ExtractViewPerpendicularEdges(hostDoc, targetDoc, elem, linkInst, linkTf, view);

        public static string SafeStable(Document doc, Reference r)
            => DimensionViewFrameBuilder.SafeStable(doc, r);

        public static TransformPoint3D ToPointMm(XYZ p)
            => DimensionViewFrameBuilder.ToPointMm(p);

        public static TransformPoint3D ToUnitVector(XYZ v)
            => DimensionViewFrameBuilder.ToUnitVector(v);

        public static XYZ ToXyzFeet(TransformPoint3D pMm)
            => DimensionViewFrameBuilder.ToXyzFeet(pMm);

        private static void ResolveGridWitness(Document hostDoc, DimensionWitnessSpec spec, XYZ origin, XYZ measureDir, List<ResolvedWitness> resolved)
        {
            var grid = hostDoc.GetElement(ElementIdExtensions.FromLongId(spec.ElementId)) as Grid
                ?? throw new InvalidOperationException($"Grid element {spec.ElementId} not found.");
            double axisCoord = grid.Curve != null ? (grid.Curve.GetEndPoint(0) - origin).DotProduct(measureDir) : 0;
            var r = new Reference(grid);
            resolved.Add(new ResolvedWitness
            {
                Reference = r, Label = spec.Label ?? grid.Name, Source = "grid", ElementId = spec.ElementId,
                AxisCoordFeet = axisCoord, StableRepresentation = SafeStable(hostDoc, r)
            });
        }

        private static void ResolveLevelWitness(Document hostDoc, DimensionWitnessSpec spec, XYZ origin, XYZ measureDir, List<ResolvedWitness> resolved)
        {
            var level = DimensionViewFrameBuilder.ResolveElement(hostDoc, spec.ElementId, spec.LinkInstanceId, out _, out var linkInst, out var linkTf) as Level
                ?? throw new InvalidOperationException($"Level element {spec.ElementId} not found.");
            Reference rawRef = level.GetPlaneReference() ?? new Reference(level);
            Reference hostRef = linkInst != null ? DimensionViewFrameBuilder.NormalizeLinkReference(hostDoc, rawRef, linkInst) : rawRef;
            XYZ levelPt = linkTf != null ? linkTf.OfPoint(new XYZ(0, 0, level.Elevation)) : new XYZ(origin.X, origin.Y, level.Elevation);
            resolved.Add(new ResolvedWitness
            {
                Reference = hostRef, Label = spec.Label ?? level.Name, Source = "level", ElementId = spec.ElementId,
                LinkInstanceId = spec.LinkInstanceId, AxisCoordFeet = (levelPt - origin).DotProduct(measureDir),
                StableRepresentation = SafeStable(hostDoc, hostRef)
            });
        }

        private static void ResolveReferencePlaneWitness(Document hostDoc, View view, DimensionWitnessSpec spec, XYZ origin, XYZ measureDir, List<ResolvedWitness> resolved)
        {
            var rp = hostDoc.GetElement(ElementIdExtensions.FromLongId(spec.ElementId)) as ReferencePlane
                ?? throw new InvalidOperationException($"ReferencePlane element {spec.ElementId} not found.");
            if (rp.IsHidden(view))
            {
                throw new InvalidOperationException(
                    $"ReferencePlane {spec.ElementId} ('{rp.Name}') is hidden in view '{view.Name}' and cannot be used as a dimension witness. " +
                    "Unhide it before dimensioning, or use source='edge' on the target wall/element instead of a helper ReferencePlane.");
            }

            XYZ rpNormal = rp.Normal;
            double normalDot = rpNormal != null && rpNormal.GetLength() > 1e-6 ? Math.Abs(rpNormal.Normalize().DotProduct(measureDir)) : 0.0;
            if (normalDot < 0.98)
            {
                string normText = rpNormal != null ? $"({rpNormal.X:F2}, {rpNormal.Y:F2}, {rpNormal.Z:F2})" : "(null)";
                throw new InvalidOperationException(
                    $"ReferencePlane {spec.ElementId} ('{rp.Name}') is not perpendicular to the measurement axis " +
                    $"(|Normal·measureDir| = {normalDot:F3}, Normal={normText}). " +
                    "On a floor plan, a vertical ReferencePlane must be created with cutVec = (0, 0, 1).");
            }

            var r = rp.GetReference() ?? throw new InvalidOperationException($"ReferencePlane {spec.ElementId} returned null Reference.");
            XYZ mid = 0.5 * (rp.BubbleEnd + rp.FreeEnd);
            resolved.Add(new ResolvedWitness
            {
                Reference = r, Label = spec.Label ?? rp.Name, Source = "reference_plane", ElementId = spec.ElementId,
                AxisCoordFeet = (mid - origin).DotProduct(measureDir), StableRepresentation = SafeStable(hostDoc, r)
            });
        }

        private static void ResolveFamilyRefWitness(Document hostDoc, DimensionWitnessSpec spec, XYZ origin, XYZ measureDir, List<ResolvedWitness> resolved)
        {
            var fi = DimensionViewFrameBuilder.ResolveElement(hostDoc, spec.ElementId, spec.LinkInstanceId, out var targetDoc, out var linkInst, out var linkTf) as FamilyInstance
                ?? throw new InvalidOperationException($"FamilyInstance {spec.ElementId} not found.");

            if (string.IsNullOrWhiteSpace(spec.FamilyRefType) ||
                !Enum.TryParse<FamilyInstanceReferenceType>(spec.FamilyRefType!.Trim(), true, out var refType))
            {
                throw new InvalidOperationException(
                    $"Invalid or missing familyRefType '{spec.FamilyRefType}'. " +
                    "Valid values: Left, Right, Front, Back, CenterLeftRight, CenterFrontBack, Top, Bottom, CenterElevation.");
            }

            var refs = fi.GetReferences(refType);
            if (refs == null || refs.Count == 0)
            {
                throw new InvalidOperationException($"FamilyInstance {spec.ElementId} has no references of type '{refType}'.");
            }

            Reference rawRef = refs[0];
            Reference hostRef = linkInst != null ? DimensionViewFrameBuilder.NormalizeLinkReference(hostDoc, rawRef, linkInst) : rawRef;
            var (axisCoord, isExact) = DimensionGeometryReferenceResolver.EstimateFamilyRefAxisCoordFeet(fi, targetDoc, rawRef, refType, linkTf, origin, measureDir);
            resolved.Add(new ResolvedWitness
            {
                Reference = hostRef, Label = spec.Label ?? $"{fi.Name}:{refType}", Source = "family_ref", ElementId = spec.ElementId,
                LinkInstanceId = spec.LinkInstanceId, AxisCoordFeet = axisCoord, HasExactAxisCoord = isExact,
                StableRepresentation = SafeStable(hostDoc, hostRef)
            });
        }

        private static void ResolveFaceWitness(Document hostDoc, View view, DimensionWitnessSpec spec, XYZ origin, XYZ measureDir, List<ResolvedWitness> resolved)
        {
            var elem = DimensionViewFrameBuilder.ResolveElement(hostDoc, spec.ElementId, spec.LinkInstanceId, out var targetDoc, out var linkInst, out var linkTf);
            var allFaces = DimensionGeometryReferenceResolver.ExtractPlanarFaces(hostDoc, targetDoc, elem, linkInst, linkTf, view);
            var matching = allFaces
                .Where(f => Math.Abs(Math.Abs(f.WorldNormal.DotProduct(measureDir)) - 1.0) < 0.02)
                .Select(f => (face: f, coordFeet: (f.WorldOrigin - origin).DotProduct(measureDir)))
                .OrderBy(x => x.coordFeet)
                .ToList();

            if (matching.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Element {spec.ElementId} has no planar faces perpendicular to the measurement axis (total planar faces inspected: {allFaces.Count}). " +
                    "Tip: For miter-joined walls, use the outer side faces of perpendicular adjacent walls or source='edge' (side='min'/'max'/'both') to snap to vertical corner edges. " +
                    "For angled walls, use direction='aligned' with lineStartUvMm+lineEndUvMm or source='edge'.");
            }

            foreach (var item in DimensionGeometryReferenceResolver.SelectFacesFromCandidates(spec, allFaces, matching, origin, measureDir))
            {
                resolved.Add(new ResolvedWitness
                {
                    Reference = item.face.Reference, Label = spec.Label, Source = "face", ElementId = spec.ElementId,
                    LinkInstanceId = spec.LinkInstanceId, AxisCoordFeet = item.coordFeet,
                    StableRepresentation = SafeStable(hostDoc, item.face.Reference)
                });
            }
        }

        private static void ResolveEdgeWitness(Document hostDoc, View view, DimensionWitnessSpec spec, XYZ origin, XYZ measureDir, List<ResolvedWitness> resolved)
        {
            var elem = DimensionViewFrameBuilder.ResolveElement(hostDoc, spec.ElementId, spec.LinkInstanceId, out var targetDoc, out var linkInst, out var linkTf);
            var allEdges = DimensionGeometryReferenceResolver.ExtractViewPerpendicularEdges(hostDoc, targetDoc, elem, linkInst, linkTf, view);
            var matching = allEdges
                .Select(e => (edge: e, coordFeet: (e.WorldPoint - origin).DotProduct(measureDir)))
                .OrderBy(x => x.coordFeet)
                .ToList();

            if (matching.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Element {spec.ElementId} has no linear edges perpendicular to the view plane (suitable for source='edge').");
            }

            foreach (var item in DimensionGeometryReferenceResolver.SelectEdgesFromCandidates(spec, matching, view.ViewDirection.Normalize()))
            {
                resolved.Add(new ResolvedWitness
                {
                    Reference = item.edge.Reference, Label = spec.Label, Source = "edge", ElementId = spec.ElementId,
                    LinkInstanceId = spec.LinkInstanceId, AxisCoordFeet = item.coordFeet,
                    StableRepresentation = SafeStable(hostDoc, item.edge.Reference)
                });
            }
        }
    }
}
