using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Plugin.Commands
{
    internal static class FamilySketchHelpers
    {
        public const double MmToFeet = 1.0 / 304.8;

        public static XYZ ToXyzFeet(TransformPoint3D p) => new XYZ(p.X * MmToFeet, p.Y * MmToFeet, p.Z * MmToFeet);

        public static View ResolveFamilyView(Document doc, long? viewId)
        {
            if (viewId.HasValue && viewId.Value > 0)
            {
                if (doc.GetElement(ElementIdExtensions.FromLongId(viewId.Value)) is View v && !v.IsTemplate) return v;
                throw new ArgumentException($"View ID {viewId.Value} not found or is a template.");
            }

            if (doc.ActiveView != null && !doc.ActiveView.IsTemplate) return doc.ActiveView;

            View? plan = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().FirstOrDefault(v => !v.IsTemplate);
            if (plan != null) return plan;

            View? any = new FilteredElementCollector(doc)
                .OfClass(typeof(View))
                .Cast<View>()
                .FirstOrDefault(v => !v.IsTemplate && v.ViewType != ViewType.ProjectBrowser && v.ViewType != ViewType.SystemBrowser);
            return any ?? throw new InvalidOperationException("No usable view found in family document.");
        }

        public static ReferencePlane? FindRefPlaneByName(Document doc, string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            string q = name!.Trim();
            return new FilteredElementCollector(doc)
                .OfClass(typeof(ReferencePlane))
                .Cast<ReferencePlane>()
                .FirstOrDefault(rp => string.Equals(rp.Name, q, StringComparison.OrdinalIgnoreCase));
        }

        public static SketchPlane ResolveOrCreateSketchPlane(Document doc, View view, string? workPlaneName)
        {
            if (!string.IsNullOrWhiteSpace(workPlaneName))
            {
                ReferencePlane? rp = FindRefPlaneByName(doc, workPlaneName);
                if (rp != null) return SketchPlane.Create(doc, rp.GetPlane());
            }

            if (view.SketchPlane != null) return view.SketchPlane;

            XYZ normal = view.ViewDirection.GetLength() > 1e-6 ? view.ViewDirection.Normalize() : XYZ.BasisZ;
            return SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(normal, view.Origin));
        }

        public static void ApplyIsReference(ReferencePlane rp, string raw)
        {
            int code = raw.Trim().ToLowerInvariant() switch
            {
                "notareference" or "not_a_reference" or "none" => 12,
                "left" => 0,
                "centerlr" or "center_lr" => 1,
                "right" => 2,
                "front" => 3,
                "centerfb" or "center_fb" => 4,
                "back" => 5,
                "bottom" => 6,
                "centerelev" or "center_elev" => 7,
                "top" => 8,
                "strongreference" or "strong" => 13,
                "weakreference" or "weak" => 14,
                _ => -1
            };
            if (code >= 0)
            {
                Parameter? p = rp.get_Parameter(BuiltInParameter.ELEM_REFERENCE_NAME);
                if (p != null && !p.IsReadOnly) p.Set(code);
            }
        }

        public static XYZ ProjectMidpointToView(ReferencePlane rp, View view)
        {
            XYZ mid = (rp.BubbleEnd + rp.FreeEnd) * 0.5;
            Plane vp = Plane.CreateByNormalAndOrigin(view.ViewDirection, view.Origin);
            double d = vp.Normal.DotProduct(mid - vp.Origin);
            return mid - vp.Normal * d;
        }

        public static List<Curve> BuildCurvesFrom2DVertices(List<ContourVertexMm> vertices, View view, Plane? explicitPlane, bool closeLoop)
        {
            Plane plane = explicitPlane ?? Plane.CreateByNormalAndOrigin(view.ViewDirection, view.Origin);
            XYZ origin = plane.Origin;
            XYZ xAxis = plane.XVec;
            XYZ yAxis = plane.YVec;

            var curves = new List<Curve>();
            if (closeLoop)
            {
                List<ResolvedContourSegment2D> segs = AnnotationContourMath.BuildClosedSegments(vertices, out string? err);
                if (!string.IsNullOrEmpty(err)) throw new ArgumentException(err);
                foreach (ResolvedContourSegment2D seg in segs)
                {
                    XYZ p0 = origin + xAxis * (seg.StartX * MmToFeet) + yAxis * (seg.StartY * MmToFeet);
                    XYZ p1 = origin + xAxis * (seg.EndX * MmToFeet) + yAxis * (seg.EndY * MmToFeet);
                    if (seg.IsArc)
                    {
                        XYZ pm = origin + xAxis * (seg.ArcMidX * MmToFeet) + yAxis * (seg.ArcMidY * MmToFeet);
                        curves.Add(Arc.Create(p0, p1, pm));
                    }
                    else
                    {
                        curves.Add(Line.CreateBound(p0, p1));
                    }
                }
            }
            else
            {
                for (int i = 0; i < vertices.Count - 1; i++)
                {
                    ContourVertexMm a = vertices[i];
                    ContourVertexMm b = vertices[i + 1];
                    XYZ p0 = origin + xAxis * (a.X * MmToFeet) + yAxis * (a.Y * MmToFeet);
                    XYZ p1 = origin + xAxis * (b.X * MmToFeet) + yAxis * (b.Y * MmToFeet);
                    if (p0.DistanceTo(p1) < 1e-5) continue;

                    if (a.MidPoint != null)
                    {
                        XYZ pm = origin + xAxis * (a.MidPoint.U * MmToFeet) + yAxis * (a.MidPoint.V * MmToFeet);
                        curves.Add(Arc.Create(p0, p1, pm));
                    }
                    else if (Math.Abs(a.Bulge) > 1e-6)
                    {
                        double mx = (a.X + b.X) * 0.5;
                        double my = (a.Y + b.Y) * 0.5;
                        double dx = b.X - a.X;
                        double dy = b.Y - a.Y;
                        double sag = a.Bulge * 0.5;
                        XYZ pm = origin + xAxis * ((mx + dy * sag) * MmToFeet) + yAxis * ((my - dx * sag) * MmToFeet);
                        curves.Add(Arc.Create(p0, p1, pm));
                    }
                    else
                    {
                        curves.Add(Line.CreateBound(p0, p1));
                    }
                }
            }

            return curves;
        }

        public static CurveArrArray BuildCurveArrArray(List<List<ContourVertexMm>> loops, Plane workPlane)
        {
            var arrArr = new CurveArrArray();
            foreach (List<ContourVertexMm> loop in loops) arrArr.Append(BuildSingleCurveArray(loop, workPlane));
            return arrArr;
        }

        public static CurveArray BuildSingleCurveArray(List<ContourVertexMm> loop, Plane workPlane)
        {
            var arr = new CurveArray();
            List<ResolvedContourSegment2D> segs = AnnotationContourMath.BuildClosedSegments(loop, out string? err);
            if (!string.IsNullOrEmpty(err)) throw new ArgumentException(err);
            foreach (ResolvedContourSegment2D seg in segs)
            {
                XYZ p0 = workPlane.Origin + workPlane.XVec * (seg.StartX * MmToFeet) + workPlane.YVec * (seg.StartY * MmToFeet);
                XYZ p1 = workPlane.Origin + workPlane.XVec * (seg.EndX * MmToFeet) + workPlane.YVec * (seg.EndY * MmToFeet);
                if (seg.IsArc)
                {
                    XYZ pm = workPlane.Origin + workPlane.XVec * (seg.ArcMidX * MmToFeet) + workPlane.YVec * (seg.ArcMidY * MmToFeet);
                    arr.Append(Arc.Create(p0, p1, pm));
                }
                else
                {
                    arr.Append(Line.CreateBound(p0, p1));
                }
            }
            return arr;
        }

        public static FamilySymbol? ResolveProfileSymbol(Document doc, long? symbolId, string? familyName)
        {
            if (symbolId.HasValue && symbolId.Value > 0) return doc.GetElement(ElementIdExtensions.FromLongId(symbolId.Value)) as FamilySymbol;
            if (string.IsNullOrWhiteSpace(familyName)) return null;

            string q = familyName!.Trim();
            var syms = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).WhereElementIsElementType().Cast<FamilySymbol>().ToList();
            return syms.FirstOrDefault(s =>
                       string.Equals(s.FamilyName, q, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(s.Name, q, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals($"{s.FamilyName}: {s.Name}", q, StringComparison.OrdinalIgnoreCase))
                   ?? syms.FirstOrDefault(s =>
                       (s.FamilyName?.IndexOf(q, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0 ||
                       (s.Name?.IndexOf(q, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0);
        }

        public static (Reference Ref, XYZ Point) ResolveConstraintReference(Document doc, View view, FamilyConstraintRefSpec spec)
        {
            if (!string.IsNullOrWhiteSpace(spec.RefPlaneName))
            {
                ReferencePlane? rp = FindRefPlaneByName(doc, spec.RefPlaneName);
                if (rp == null) throw new ArgumentException($"ReferencePlane '{spec.RefPlaneName}' not found.");
                return (rp.GetReference(), ProjectMidpointToView(rp, view));
            }

            if (!spec.ElementId.HasValue) throw new ArgumentException("Each reference must specify 'refPlaneName' or 'elementId'.");

            Element? el = doc.GetElement(ElementIdExtensions.FromLongId(spec.ElementId.Value));
            if (el == null) throw new ArgumentException($"Element ID {spec.ElementId.Value} not found.");
            if (el is ReferencePlane rpEl) return (rpEl.GetReference(), ProjectMidpointToView(rpEl, view));

            string part = (spec.RefPart ?? "curve").Trim().ToLowerInvariant();
            if (el is CurveElement ce)
            {
                Curve c = ce.GeometryCurve;
                if (part == "start") return (c.GetEndPointReference(0), c.GetEndPoint(0));
                if (part == "end") return (c.GetEndPointReference(1), c.GetEndPoint(1));
                if (part == "center" && ce is DetailArc da) return (da.CenterPointReference, ((Arc)c).Center);
                if (part == "center" && ce is ModelArc ma) return (ma.CenterPointReference, ((Arc)c).Center);
                return (ce.GeometryCurve.Reference, c.Evaluate(0.5, true));
            }

            if (part == "face" || spec.FaceNormal != null)
            {
                XYZ desiredNormal = spec.FaceNormal != null
                    ? new XYZ(spec.FaceNormal.X, spec.FaceNormal.Y, spec.FaceNormal.Z).Normalize()
                    : XYZ.BasisZ;
                var opts = new Options { ComputeReferences = true, IncludeNonVisibleObjects = true };
                GeometryElement? geom = el.get_Geometry(opts);
                PlanarFace? best = null;
                double bestDot = -2.0;

                if (geom != null)
                {
                    foreach (GeometryObject go in geom)
                    {
                        if (go is not Solid solid) continue;
                        foreach (Face f in solid.Faces)
                        {
                            if (f is PlanarFace pf && pf.Reference != null)
                            {
                                double dot = pf.FaceNormal.DotProduct(desiredNormal);
                                if (dot > bestDot) { bestDot = dot; best = pf; }
                            }
                        }
                    }
                }

                if (best != null) return (best.Reference, best.Origin);
            }

            throw new ArgumentException($"Could not resolve reference '{part}' on element {spec.ElementId.Value} ({el.GetType().Name}).");
        }

        public static GraphicsStyle? ResolveSubcategoryStyle(Document doc, string? subcategoryName)
            => FindSubcategory(doc, subcategoryName)?.GetGraphicsStyle(GraphicsStyleType.Projection);

        public static Category? FindSubcategory(Document doc, string? subcategoryName)
        {
            if (string.IsNullOrWhiteSpace(subcategoryName)) return null;
            string q = subcategoryName!.Trim();
            Category? ownerCat = doc.OwnerFamily?.FamilyCategory;
            if (ownerCat == null) return null;

            foreach (Category sub in ownerCat.SubCategories)
            {
                if (string.Equals(sub.Name, q, StringComparison.OrdinalIgnoreCase)) return sub;
            }
            return null;
        }
    }
}
