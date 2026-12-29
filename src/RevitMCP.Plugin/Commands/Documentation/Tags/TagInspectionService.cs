using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.Units;

namespace RevitMCP.Plugin.Commands
{
    internal static class TagInspectionService
    {
        public const double FeetToMm = RevitUnitConverter.FeetToMmRatio;
        public const double MmToFeet = RevitUnitConverter.MmToFeetRatio;

        public static void ExecuteInspect(Document doc, View view, ManageTagsResult result)
        {
            var tags = CollectViewTags(doc, view);
            result.Tags = tags;
            result.Overlaps = DetectTagOverlaps(doc, view, tags);
            result.Success = true;
            result.Message = $"Found {tags.Count} tag(s) and {result.Overlaps.Count} overlap(s) on view '{view.Name}'.";
        }

        public static List<TagInfo> CollectViewTags(Document doc, View view)
        {
            var list = new List<TagInfo>();

            foreach (IndependentTag tag in new FilteredElementCollector(doc, view.Id).OfClass(typeof(IndependentTag)).Cast<IndependentTag>())
            {
                var taggedIds = GetTaggedIds(tag);
                string? text = null;
                try { text = tag.TagText; } catch (Exception caughtEx) { ExceptionTrace.Log(nameof(TagInspectionService), caughtEx); }

                list.Add(new TagInfo
                {
                    TagId = tag.Id.ToLongId(),
                    TagKind = "independent",
                    TypeName = doc.GetElement(tag.GetTypeId())?.Name,
                    TagText = text,
                    TaggedElementIds = taggedIds,
                    HasLeader = tag.HasLeader,
                    HeadUvMm = WorldToUv(view, tag.TagHeadPosition),
                    BoundsUvMm = TryGetUvBox(tag, view)
                });
            }

            foreach (SpatialElementTag stag in new FilteredElementCollector(doc, view.Id).OfClass(typeof(SpatialElementTag)).Cast<SpatialElementTag>())
            {
                string kind = stag is RoomTag ? "room" : stag is SpaceTag ? "space" : stag is AreaTag ? "area" : "spatial";
                var taggedIds = new List<long>();
                if (stag is RoomTag rt && rt.Room != null) taggedIds.Add(rt.Room.Id.ToLongId());
                else if (stag is SpaceTag st && st.Space != null) taggedIds.Add(st.Space.Id.ToLongId());
                else if (stag is AreaTag at && at.Area != null) taggedIds.Add(at.Area.Id.ToLongId());

                string? text = null;
                try { text = stag.TagText; } catch (Exception caughtEx) { ExceptionTrace.Log(nameof(TagInspectionService), caughtEx); }

                list.Add(new TagInfo
                {
                    TagId = stag.Id.ToLongId(),
                    TagKind = kind,
                    TypeName = doc.GetElement(stag.GetTypeId())?.Name,
                    TagText = text,
                    TaggedElementIds = taggedIds,
                    HasLeader = stag.HasLeader,
                    HeadUvMm = WorldToUv(view, stag.TagHeadPosition),
                    BoundsUvMm = TryGetUvBox(stag, view)
                });
            }

            return list;
        }

        public static HashSet<long> CollectTaggedElementIds(Document doc, View view)
        {
            var set = new HashSet<long>();
            foreach (TagInfo t in CollectViewTags(doc, view))
                foreach (long id in t.TaggedElementIds) set.Add(id);
            return set;
        }

        public static List<TagOverlapInfo> DetectTagOverlaps(Document doc, View view, List<TagInfo> tags)
        {
            var overlaps = new List<TagOverlapInfo>();
            for (int i = 0; i < tags.Count; i++)
            {
                if (tags[i].BoundsUvMm == null) continue;
                for (int j = i + 1; j < tags.Count; j++)
                {
                    if (tags[j].BoundsUvMm == null) continue;
                    double area = ComputeOverlapArea(tags[i].BoundsUvMm!, tags[j].BoundsUvMm!);
                    if (area > 1.0)
                        overlaps.Add(new TagOverlapInfo { FirstId = tags[i].TagId, SecondId = tags[j].TagId, SecondKind = "tag", OverlapAreaMm2 = Math.Round(area, 1) });
                }
            }

            var dims = new FilteredElementCollector(doc, view.Id)
                .OfClass(typeof(Dimension))
                .Cast<Dimension>()
                .Select(d => (Id: d.Id.ToLongId(), Box: TryGetUvBox(d, view)))
                .Where(x => x.Box != null)
                .ToList();

            foreach (TagInfo t in tags)
            {
                if (t.BoundsUvMm == null) continue;
                foreach (var d in dims)
                {
                    double area = ComputeOverlapArea(t.BoundsUvMm, d.Box!);
                    if (area > 1.0)
                        overlaps.Add(new TagOverlapInfo { FirstId = t.TagId, SecondId = d.Id, SecondKind = "dimension", OverlapAreaMm2 = Math.Round(area, 1) });
                }
            }

            return overlaps;
        }

        public static double ComputeOverlapArea(UvBoxMm a, UvBoxMm b)
        {
            double du = Math.Min(a.MaxU, b.MaxU) - Math.Max(a.MinU, b.MinU);
            double dv = Math.Min(a.MaxV, b.MaxV) - Math.Max(a.MinV, b.MinV);
            return (du > 0 && dv > 0) ? du * dv : 0.0;
        }

        public static List<long> GetTaggedIds(IndependentTag tag)
        {
            var ids = new List<long>();
#if REVIT_2019 || REVIT_2020 || REVIT_2021
            if (tag.TaggedLocalElementId != null && tag.TaggedLocalElementId != ElementId.InvalidElementId)
                ids.Add(tag.TaggedLocalElementId.ToLongId());
            else if (tag.TaggedElementId != null && tag.TaggedElementId.LinkedElementId != ElementId.InvalidElementId)
                ids.Add(tag.TaggedElementId.LinkedElementId.ToLongId());
#else
            foreach (ElementId lid in tag.GetTaggedLocalElementIds())
                if (lid != null && lid != ElementId.InvalidElementId) ids.Add(lid.ToLongId());
            if (ids.Count == 0)
            {
                foreach (LinkElementId lei in tag.GetTaggedElementIds())
                    if (lei.LinkedElementId != null && lei.LinkedElementId != ElementId.InvalidElementId) ids.Add(lei.LinkedElementId.ToLongId());
            }
#endif
            return ids;
        }

        public static FamilySymbol? ResolveTagSymbol(Document doc, long? typeId, string? typeName)
        {
            if (typeId.HasValue && typeId.Value > 0) return doc.GetElement(ElementIdExtensions.FromLongId(typeId.Value)) as FamilySymbol;
            if (string.IsNullOrWhiteSpace(typeName)) return null;

            string query = typeName!.Trim();
            var symbols = new FilteredElementCollector(doc)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .Where(s => s.Category != null && s.Category.CategoryType == CategoryType.Annotation)
                .ToList();

            return symbols.FirstOrDefault(s =>
                       string.Equals(s.Name, query, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals($"{s.FamilyName}: {s.Name}", query, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(s.FamilyName, query, StringComparison.OrdinalIgnoreCase))
                   ?? symbols.FirstOrDefault(s =>
                       (s.Name?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0 ||
                       (s.FamilyName?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0);
        }

        public static XYZ? TryGetElementAnchor(Element elem, View view, Transform transform)
        {
            if (elem.Location is LocationPoint lp && lp.Point != null) return transform.OfPoint(lp.Point);
            if (elem.Location is LocationCurve lc && lc.Curve != null) return transform.OfPoint(lc.Curve.Evaluate(0.5, true));
            BoundingBoxXYZ? bb = elem.get_BoundingBox(view) ?? elem.get_BoundingBox(null);
            return bb != null ? transform.OfPoint((bb.Min + bb.Max) * 0.5) : null;
        }

        public static XYZ ApplyUvOffset(XYZ point, View view, UvOffsetMm? offset)
            => offset == null ? point : point + view.RightDirection * (offset.Du * MmToFeet) + view.UpDirection * (offset.Dv * MmToFeet);

        public static XYZ UvToWorld(View view, double uMm, double vMm)
            => view.Origin + view.RightDirection * (uMm * MmToFeet) + view.UpDirection * (vMm * MmToFeet);

        public static UvPointMm WorldToUv(View view, XYZ p)
        {
            XYZ d = p - view.Origin;
            return new UvPointMm(Math.Round(d.DotProduct(view.RightDirection) * FeetToMm, 2), Math.Round(d.DotProduct(view.UpDirection) * FeetToMm, 2));
        }

        public static UvBoxMm? TryGetUvBox(Element elem, View view)
        {
            BoundingBoxXYZ? bb = elem.get_BoundingBox(view);
            if (bb == null) return null;

            double minU = double.MaxValue, minV = double.MaxValue, maxU = double.MinValue, maxV = double.MinValue;
            foreach (double x in new[] { bb.Min.X, bb.Max.X })
            foreach (double y in new[] { bb.Min.Y, bb.Max.Y })
            foreach (double z in new[] { bb.Min.Z, bb.Max.Z })
            {
                UvPointMm uv = WorldToUv(view, new XYZ(x, y, z));
                if (uv.U < minU) minU = uv.U;
                if (uv.U > maxU) maxU = uv.U;
                if (uv.V < minV) minV = uv.V;
                if (uv.V > maxV) maxV = uv.V;
            }

            return new UvBoxMm { MinU = Math.Round(minU, 2), MinV = Math.Round(minV, 2), MaxU = Math.Round(maxU, 2), MaxV = Math.Round(maxV, 2) };
        }
    }
}
