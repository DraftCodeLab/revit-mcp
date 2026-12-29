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
    internal static class DimensionGeometryReferenceResolver
    {
        public static List<ExtractedPlanarFace> ExtractPlanarFaces(
            Document hostDoc,
            Document targetDoc,
            Element elem,
            RevitLinkInstance? linkInst,
            Transform? linkTf,
            View view)
        {
            var fineOpt = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
            var faces = ExtractPlanarFacesWithOptions(hostDoc, elem, linkInst, linkTf, fineOpt, normalizeHostRefs: false);

            if (faces.Count == 0 && elem is Wall curtainWall && curtainWall.CurtainGrid != null)
            {
                Options? viewOpt = linkInst == null ? new Options { ComputeReferences = true, View = view } : null;
                foreach (Element subElem in CollectCurtainGridSubElements(targetDoc, curtainWall))
                {
                    var subFaces = ExtractPlanarFacesWithOptions(hostDoc, subElem, linkInst, linkTf, fineOpt, normalizeHostRefs: false);
                    if (subFaces.Count == 0 && viewOpt != null)
                    {
                        subFaces = ExtractPlanarFacesWithOptions(hostDoc, subElem, null, null, viewOpt, normalizeHostRefs: true);
                    }
                    faces.AddRange(subFaces);
                }

                for (int i = 0; i < faces.Count; i++) faces[i].Index = i;
                if (faces.Count > 0) return faces;
            }

            if (faces.Count > 0) return faces;

            if (linkInst == null)
            {
                var viewOpt = new Options { ComputeReferences = true, View = view };
                faces = ExtractPlanarFacesWithOptions(hostDoc, elem, null, null, viewOpt, normalizeHostRefs: true);
            }

            return faces;
        }

        public static List<ExtractedViewEdge> ExtractViewPerpendicularEdges(
            Document hostDoc,
            Document targetDoc,
            Element elem,
            RevitLinkInstance? linkInst,
            Transform? linkTf,
            View view)
        {
            XYZ viewDir = view.ViewDirection.Normalize();
            var fineOpt = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
            var edges = ExtractViewPerpendicularEdgesWithOptions(hostDoc, elem, linkInst, linkTf, fineOpt, viewDir, normalizeHostRefs: false);

            if (edges.Count == 0 && elem is Wall curtainWall && curtainWall.CurtainGrid != null)
            {
                Options? viewOpt = linkInst == null ? new Options { ComputeReferences = true, View = view } : null;
                foreach (Element subElem in CollectCurtainGridSubElements(targetDoc, curtainWall))
                {
                    var subEdges = ExtractViewPerpendicularEdgesWithOptions(hostDoc, subElem, linkInst, linkTf, fineOpt, viewDir, normalizeHostRefs: false);
                    if (subEdges.Count == 0 && viewOpt != null)
                    {
                        subEdges = ExtractViewPerpendicularEdgesWithOptions(hostDoc, subElem, null, null, viewOpt, viewDir, normalizeHostRefs: true);
                    }
                    edges.AddRange(subEdges);
                }

                for (int i = 0; i < edges.Count; i++) edges[i].Index = i;
                if (edges.Count > 0) return edges;
            }

            if (edges.Count > 0) return edges;

            if (linkInst == null)
            {
                var viewOpt = new Options { ComputeReferences = true, View = view };
                edges = ExtractViewPerpendicularEdgesWithOptions(hostDoc, elem, null, null, viewOpt, viewDir, normalizeHostRefs: true);
            }

            return edges;
        }

        public static List<(ExtractedPlanarFace face, double coordFeet)> SelectFacesFromCandidates(
            DimensionWitnessSpec spec,
            List<ExtractedPlanarFace> allFaces,
            List<(ExtractedPlanarFace face, double coordFeet)> matching,
            XYZ origin,
            XYZ measureDir)
        {
            if (spec.FaceIndex.HasValue)
            {
                var byIdx = allFaces.FirstOrDefault(f => f.Index == spec.FaceIndex.Value)
                    ?? throw new InvalidOperationException(
                        $"FaceIndex {spec.FaceIndex.Value} out of range for element {spec.ElementId} (0..{Math.Max(0, allFaces.Count - 1)}).");

                if (Math.Abs(Math.Abs(byIdx.WorldNormal.DotProduct(measureDir)) - 1.0) >= 0.05)
                {
                    throw new InvalidOperationException(
                        $"FaceIndex {spec.FaceIndex.Value} on element {spec.ElementId} is not perpendicular to the measurement axis.");
                }

                double coord = (byIdx.WorldOrigin - origin).DotProduct(measureDir);
                return new List<(ExtractedPlanarFace, double)> { (byIdx, coord) };
            }

            if (!string.IsNullOrWhiteSpace(spec.Side))
            {
                return PickBySide(spec.Side!, matching, m => m.coordFeet, "face");
            }

            if (spec.NearUvMm.HasValue || spec.NearPointMm != null)
            {
                double targetCoordFeet = spec.NearPointMm != null
                    ? (DimensionViewFrameBuilder.ToXyzFeet(spec.NearPointMm) - origin).DotProduct(measureDir)
                    : RevitUnitConverter.MmToFeet(spec.NearUvMm!.Value);

                var best = matching.OrderBy(m => Math.Abs(m.coordFeet - targetCoordFeet)).First();
                double diffMm = RevitUnitConverter.FeetToMm(Math.Abs(best.coordFeet - targetCoordFeet));
                double tolMm = spec.ToleranceMm > 0 ? spec.ToleranceMm : 60.0;
                if (diffMm > tolMm)
                {
                    string available = string.Join(", ", matching.Select(m => $"{RevitUnitConverter.FeetToMm(m.coordFeet):F1}"));
                    throw new InvalidOperationException(
                        $"No face found on element {spec.ElementId} within {tolMm:F1} mm of {RevitUnitConverter.FeetToMm(targetCoordFeet):F1} mm. " +
                        $"Nearest face is at {RevitUnitConverter.FeetToMm(best.coordFeet):F1} mm (delta {diffMm:F1} mm). Available axis positions (mm): [{available}].");
                }

                return new List<(ExtractedPlanarFace, double)> { best };
            }

            string positions = string.Join(", ", matching.Select(m => $"{RevitUnitConverter.FeetToMm(m.coordFeet):F1}"));
            throw new InvalidOperationException(
                $"Witness for element {spec.ElementId} with source='face' must specify 'side' ('min'|'max'|'both'), 'nearUvMm', 'nearPointMm', or 'faceIndex'. " +
                $"Available face positions along axis (mm): [{positions}].");
        }

        public static List<(ExtractedViewEdge edge, double coordFeet)> SelectEdgesFromCandidates(
            DimensionWitnessSpec spec,
            List<(ExtractedViewEdge edge, double coordFeet)> matching,
            XYZ viewDir)
        {
            if (!string.IsNullOrWhiteSpace(spec.Side))
            {
                return PickBySide(spec.Side!, matching, m => m.coordFeet, "edge");
            }

            if (spec.NearPointMm != null)
            {
                XYZ nearPt = DimensionViewFrameBuilder.ToXyzFeet(spec.NearPointMm);
                double DistanceInViewPlane(XYZ worldPoint)
                {
                    XYZ delta = worldPoint - nearPt;
                    XYZ planarDelta = delta - delta.DotProduct(viewDir) * viewDir;
                    return planarDelta.GetLength();
                }

                var best = matching.OrderBy(m => DistanceInViewPlane(m.edge.WorldPoint)).First();
                double diffMm = RevitUnitConverter.FeetToMm(DistanceInViewPlane(best.edge.WorldPoint));
                double tolMm = spec.ToleranceMm > 0 ? spec.ToleranceMm : 60.0;
                if (diffMm > tolMm)
                {
                    string available = string.Join(", ", matching.Select(m => $"{RevitUnitConverter.FeetToMm(m.coordFeet):F1}"));
                    throw new InvalidOperationException(
                        $"No edge found on element {spec.ElementId} within {tolMm:F1} mm of nearPointMm in view plane. " +
                        $"Nearest edge is {diffMm:F1} mm away (axis coord {RevitUnitConverter.FeetToMm(best.coordFeet):F1} mm). Available axis positions (mm): [{available}].");
                }

                return new List<(ExtractedViewEdge, double)> { best };
            }

            if (spec.NearUvMm.HasValue)
            {
                double targetCoordFeet = RevitUnitConverter.MmToFeet(spec.NearUvMm.Value);
                var best = matching.OrderBy(m => Math.Abs(m.coordFeet - targetCoordFeet)).First();
                double diffMm = RevitUnitConverter.FeetToMm(Math.Abs(best.coordFeet - targetCoordFeet));
                double tolMm = spec.ToleranceMm > 0 ? spec.ToleranceMm : 60.0;
                if (diffMm > tolMm)
                {
                    string available = string.Join(", ", matching.Select(m => $"{RevitUnitConverter.FeetToMm(m.coordFeet):F1}"));
                    throw new InvalidOperationException(
                        $"No edge found on element {spec.ElementId} within {tolMm:F1} mm of {RevitUnitConverter.FeetToMm(targetCoordFeet):F1} mm. " +
                        $"Nearest edge is at {RevitUnitConverter.FeetToMm(best.coordFeet):F1} mm (delta {diffMm:F1} mm). Available axis positions (mm): [{available}].");
                }

                return new List<(ExtractedViewEdge, double)> { best };
            }

            string availablePositions = string.Join(", ", matching.Select(m => $"{RevitUnitConverter.FeetToMm(m.coordFeet):F1}"));
            throw new InvalidOperationException(
                $"Witness for element {spec.ElementId} with source='edge' must specify 'side' ('min'|'max'|'both'), 'nearUvMm', or 'nearPointMm'. " +
                $"Available edge positions along axis (mm): [{availablePositions}].");
        }

        public static XYZ FindValidPointOnFace(
            ExtractedPlanarFace faceInfo,
            XYZ? explicitHostPt,
            View view,
            ViewCoordinateFrame frame,
            Transform? linkTf)
        {
            Transform invLink = linkTf != null ? linkTf.Inverse : Transform.Identity;
            double tolFeet = RevitUnitConverter.MmToFeet(1.0);

            XYZ? TrySnap(XYZ candidateHost)
            {
                XYZ localPt = linkTf != null ? invLink.OfPoint(candidateHost) : candidateHost;
                XYZ onPlaneLocal = localPt - (localPt - faceInfo.Face.Origin).DotProduct(faceInfo.Face.FaceNormal) * faceInfo.Face.FaceNormal;
                IntersectionResult? proj = faceInfo.Face.Project(onPlaneLocal);
                if (proj != null && proj.Distance <= tolFeet)
                {
                    XYZ worldSnapped = linkTf != null ? linkTf.OfPoint(proj.XYZPoint) : proj.XYZPoint;
                    if (view.ViewType == ViewType.Section || view.ViewType == ViewType.Elevation)
                    {
                        XYZ viewProjectedHost = DimensionViewFrameBuilder.ToXyzFeet(frame.ProjectToViewPlaneMm(DimensionViewFrameBuilder.ToPointMm(worldSnapped)));
                        XYZ viewProjLocal = linkTf != null ? invLink.OfPoint(viewProjectedHost) : viewProjectedHost;
                        IntersectionResult? vpProj = faceInfo.Face.Project(viewProjLocal);
                        if (vpProj != null && vpProj.Distance <= tolFeet)
                        {
                            return linkTf != null ? linkTf.OfPoint(vpProj.XYZPoint) : vpProj.XYZPoint;
                        }
                    }
                    return worldSnapped;
                }
                return null;
            }

            if (explicitHostPt != null)
            {
                XYZ? snapped = TrySnap(explicitHostPt);
                if (snapped != null) return snapped;

                var uv = frame.WorldToUvMm(DimensionViewFrameBuilder.ToPointMm(explicitHostPt));
                var faceBox = EstimateFaceUvBounds(faceInfo, frame, linkTf);
                throw new InvalidOperationException(
                    $"Requested spot elevation point UV=({uv.U:F1}, {uv.V:F1}) mm does not lie on the target face polygon. " +
                    (faceBox != null ? $"Face UV bounds (mm): U=[{faceBox.MinU:F1}..{faceBox.MaxU:F1}], V=[{faceBox.MinV:F1}..{faceBox.MaxV:F1}]." : string.Empty));
            }

            var edgeLoops = faceInfo.Face.GetEdgesAsCurveLoops();
            var sampleLocalPts = new List<XYZ>();
            if (edgeLoops != null && edgeLoops.Count > 0)
            {
                var outerPts = new List<XYZ>();
                foreach (Curve c in edgeLoops[0])
                {
                    outerPts.Add(c.GetEndPoint(0));
                    outerPts.Add(c.Evaluate(0.5, true));
                }

                if (outerPts.Count > 0)
                {
                    XYZ centroid = new XYZ(outerPts.Average(p => p.X), outerPts.Average(p => p.Y), outerPts.Average(p => p.Z));
                    sampleLocalPts.Add(centroid);
                    foreach (var p in outerPts)
                    {
                        sampleLocalPts.Add(p + 0.1 * (centroid - p));
                        sampleLocalPts.Add(p);
                    }
                }
            }
            sampleLocalPts.Add(faceInfo.Face.Origin);

            foreach (var lp in sampleLocalPts)
            {
                XYZ? snapped = TrySnap(linkTf != null ? linkTf.OfPoint(lp) : lp);
                if (snapped != null) return snapped;
            }

            throw new InvalidOperationException("Failed to locate a valid interior point on the target planar face for SpotElevation.");
        }

        public static (double coordFeet, bool isExact) EstimateFamilyRefAxisCoordFeet(
            FamilyInstance fi,
            Document targetDoc,
            Reference rawRef,
            FamilyInstanceReferenceType refType,
            Transform? linkTf,
            XYZ viewOrigin,
            XYZ measureDir)
        {
            string targetStable = DimensionViewFrameBuilder.SafeStable(targetDoc, rawRef);
            if (!string.IsNullOrEmpty(targetStable))
            {
                var opt = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
                var ge = fi.get_Geometry(opt);
                if (ge != null)
                {
                    (double coord, bool found) ScanGeometry(GeometryElement elemGeom, Transform? extraTf)
                    {
                        foreach (GeometryObject obj in elemGeom)
                        {
                            if (obj is Solid s && s.Faces.Size > 0)
                            {
                                foreach (Face f in s.Faces)
                                {
                                    if (f is PlanarFace pf && pf.Reference != null &&
                                        string.Equals(DimensionViewFrameBuilder.SafeStable(targetDoc, pf.Reference), targetStable, StringComparison.Ordinal))
                                    {
                                        XYZ lo = extraTf != null ? extraTf.OfPoint(pf.Origin) : pf.Origin;
                                        XYZ wo = linkTf != null ? linkTf.OfPoint(lo) : lo;
                                        return ((wo - viewOrigin).DotProduct(measureDir), true);
                                    }
                                }
                            }
                            else if (obj is GeometryInstance gi)
                            {
                                var instGeom = gi.GetInstanceGeometry();
                                if (instGeom != null)
                                {
                                    var rInst = ScanGeometry(instGeom, null);
                                    if (rInst.found) return rInst;
                                }

                                var symGeom = gi.GetSymbolGeometry();
                                if (symGeom != null)
                                {
                                    var rSym = ScanGeometry(symGeom, gi.Transform);
                                    if (rSym.found) return rSym;
                                }
                            }
                        }
                        return (0, false);
                    }

                    var matched = ScanGeometry(ge, null);
                    if (matched.found) return (matched.coord, true);
                }
            }

            var bb = fi.get_BoundingBox(null);
            if (bb != null)
            {
                var corners = new[]
                {
                    new XYZ(bb.Min.X, bb.Min.Y, bb.Min.Z), new XYZ(bb.Min.X, bb.Min.Y, bb.Max.Z),
                    new XYZ(bb.Min.X, bb.Max.Y, bb.Min.Z), new XYZ(bb.Min.X, bb.Max.Y, bb.Max.Z),
                    new XYZ(bb.Max.X, bb.Min.Y, bb.Min.Z), new XYZ(bb.Max.X, bb.Min.Y, bb.Max.Z),
                    new XYZ(bb.Max.X, bb.Max.Y, bb.Min.Z), new XYZ(bb.Max.X, bb.Max.Y, bb.Max.Z)
                };

                double minProj = double.MaxValue, maxProj = double.MinValue;
                foreach (var c in corners)
                {
                    XYZ wp = linkTf != null ? linkTf.OfPoint(c) : c;
                    double p = (wp - viewOrigin).DotProduct(measureDir);
                    if (p < minProj) minProj = p;
                    if (p > maxProj) maxProj = p;
                }

                Transform famTf = fi.GetTransform();
                Transform worldTf = linkTf != null ? linkTf.Multiply(famTf) : famTf;
                XYZ? localDir = refType switch
                {
                    FamilyInstanceReferenceType.Left => -worldTf.BasisX,
                    FamilyInstanceReferenceType.Right => worldTf.BasisX,
                    FamilyInstanceReferenceType.Front => -worldTf.BasisY,
                    FamilyInstanceReferenceType.Back => worldTf.BasisY,
                    FamilyInstanceReferenceType.Bottom => -worldTf.BasisZ,
                    FamilyInstanceReferenceType.Top => worldTf.BasisZ,
                    _ => null
                };

                if (localDir != null)
                {
                    double align = localDir.Normalize().DotProduct(measureDir);
                    if (align < -0.5) return (minProj, false);
                    if (align > 0.5) return (maxProj, false);
                }

                return (0.5 * (minProj + maxProj), false);
            }

            if (fi.Location is LocationPoint lp && lp.Point != null)
            {
                XYZ wp = linkTf != null ? linkTf.OfPoint(lp.Point) : lp.Point;
                return ((wp - viewOrigin).DotProduct(measureDir), false);
            }

            return (0, false);
        }

        private static List<T> PickBySide<T>(string rawSide, List<T> matching, Func<T, double> getCoord, string kind)
        {
            string side = rawSide.Trim().ToLowerInvariant();
            if (side == "min") return new List<T> { matching.First() };
            if (side == "max") return new List<T> { matching.Last() };
            if (side == "both")
            {
                var first = matching.First();
                var last = matching.Last();
                if (Math.Abs(getCoord(last) - getCoord(first)) < RevitUnitConverter.MmToFeet(0.5))
                    return new List<T> { first };
                return new List<T> { first, last };
            }
            throw new InvalidOperationException($"Unsupported {kind} side '{rawSide}'. Use 'min', 'max', or 'both'.");
        }

        private static List<Element> CollectCurtainGridSubElements(Document targetDoc, Wall curtainWall)
        {
            var grid = curtainWall.CurtainGrid;
            if (grid == null) return new List<Element>();

            var seen = new HashSet<long>();
            var elements = new List<Element>();
            foreach (ElementId id in grid.GetMullionIds().Concat(grid.GetPanelIds()))
            {
                if (!seen.Add(id.ToLongId())) continue;
                Element? subElem = targetDoc.GetElement(id);
                if (subElem != null) elements.Add(subElem);
            }
            return elements;
        }

        private static List<ExtractedViewEdge> ExtractViewPerpendicularEdgesWithOptions(
            Document hostDoc, Element elem, RevitLinkInstance? linkInst, Transform? linkTf, Options opt, XYZ viewDir, bool normalizeHostRefs)
        {
            var result = new List<ExtractedViewEdge>();
            GeometryElement? geom = elem.get_Geometry(opt);
            if (geom == null) return result;
            int idx = 0;

            void AddSolidEdges(Solid solid, Transform? extraTf)
            {
                if (solid == null || solid.Edges.Size == 0) return;
                foreach (Edge e in solid.Edges)
                {
                    if (e.Reference == null) continue;
                    Curve? curve = null;
                    try { curve = e.AsCurve(); } catch (Exception caughtEx) { ExceptionTrace.Log("DimensionGeometryReferenceResolver", caughtEx); }
                    if (curve is not Line line) continue;

                    XYZ localDir = extraTf != null ? extraTf.OfVector(line.Direction) : line.Direction;
                    XYZ worldDir = linkTf != null ? linkTf.OfVector(localDir) : localDir;
                    if (worldDir.GetLength() < 1e-6) continue;
                    worldDir = worldDir.Normalize();
                    if (Math.Abs(Math.Abs(worldDir.DotProduct(viewDir)) - 1.0) >= 0.02) continue;

                    XYZ localMid = 0.5 * (line.GetEndPoint(0) + line.GetEndPoint(1));
                    XYZ extraMid = extraTf != null ? extraTf.OfPoint(localMid) : localMid;
                    XYZ worldMid = linkTf != null ? linkTf.OfPoint(extraMid) : extraMid;

                    Reference r = ResolveHostReference(hostDoc, e.Reference, linkInst, normalizeHostRefs);
                    result.Add(new ExtractedViewEdge { Index = idx++, Edge = e, Reference = r, WorldPoint = worldMid, WorldDirection = worldDir, LinkTransform = linkTf });
                }
            }

            WalkSolids(geom, AddSolidEdges, () => result.Count);
            return result;
        }

        private static List<ExtractedPlanarFace> ExtractPlanarFacesWithOptions(
            Document hostDoc, Element elem, RevitLinkInstance? linkInst, Transform? linkTf, Options opt, bool normalizeHostRefs)
        {
            var result = new List<ExtractedPlanarFace>();
            GeometryElement? geom = elem.get_Geometry(opt);
            if (geom == null) return result;
            int idx = 0;

            void AddSolidFaces(Solid solid, Transform? extraTf)
            {
                if (solid == null || solid.Faces.Size == 0) return;
                foreach (Face f in solid.Faces)
                {
                    if (f is PlanarFace pf && pf.Reference != null)
                    {
                        XYZ localOrig = extraTf != null ? extraTf.OfPoint(pf.Origin) : pf.Origin;
                        XYZ localNorm = extraTf != null ? extraTf.OfVector(pf.FaceNormal) : pf.FaceNormal;
                        XYZ worldOrig = linkTf != null ? linkTf.OfPoint(localOrig) : localOrig;
                        XYZ worldNorm = (linkTf != null ? linkTf.OfVector(localNorm) : localNorm).Normalize();

                        Reference r = ResolveHostReference(hostDoc, pf.Reference, linkInst, normalizeHostRefs);
                        result.Add(new ExtractedPlanarFace { Index = idx++, Face = pf, Reference = r, WorldOrigin = worldOrig, WorldNormal = worldNorm, LinkTransform = linkTf });
                    }
                }
            }

            WalkSolids(geom, AddSolidFaces, () => result.Count);
            return result;
        }

        private static void WalkSolids(GeometryElement geom, Action<Solid, Transform?> handleSolid, Func<int> count)
        {
            foreach (GeometryObject obj in geom)
            {
                if (obj is Solid solid) handleSolid(solid, null);
                else if (obj is GeometryInstance gi)
                {
                    int before = count();
                    var instGeom = gi.GetInstanceGeometry();
                    if (instGeom != null)
                        foreach (GeometryObject iObj in instGeom)
                            if (iObj is Solid iSolid) handleSolid(iSolid, null);

                    if (count() == before)
                    {
                        var symGeom = gi.GetSymbolGeometry();
                        if (symGeom != null)
                            foreach (GeometryObject sObj in symGeom)
                                if (sObj is Solid sSolid) handleSolid(sSolid, gi.Transform);
                    }
                }
            }
        }

        private static Reference ResolveHostReference(Document hostDoc, Reference r, RevitLinkInstance? linkInst, bool normalizeHostRefs)
        {
            if (linkInst != null) return DimensionViewFrameBuilder.NormalizeLinkReference(hostDoc, r, linkInst);
            if (normalizeHostRefs)
            {
                string st = DimensionViewFrameBuilder.SafeStable(hostDoc, r);
                if (!string.IsNullOrEmpty(st))
                {
                    try { return Reference.ParseFromStableRepresentation(hostDoc, st); }
                    catch (Exception caughtEx) { ExceptionTrace.Log("DimensionGeometryReferenceResolver", caughtEx); }
                }
            }
            return r;
        }

        private static UvBoxMm? EstimateFaceUvBounds(ExtractedPlanarFace faceInfo, ViewCoordinateFrame frame, Transform? linkTf)
        {
            try
            {
                var loops = faceInfo.Face.GetEdgesAsCurveLoops();
                if (loops == null || loops.Count == 0) return null;

                var pts = new List<TransformPoint3D>();
                foreach (Curve c in loops[0])
                {
                    foreach (XYZ p in c.Tessellate())
                    {
                        pts.Add(DimensionViewFrameBuilder.ToPointMm(linkTf != null ? linkTf.OfPoint(p) : p));
                    }
                }
                return frame.WorldToUvBoxMm(pts);
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("DimensionGeometryReferenceResolver", caughtEx);
                return null;
            }
        }
    }
}
