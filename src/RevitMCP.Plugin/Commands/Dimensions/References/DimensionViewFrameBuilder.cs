using System;
using System.Linq;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.Dimensions;
using RevitMCP.Shared.Units;

namespace RevitMCP.Plugin.Commands.Dimensions
{
    internal static class DimensionViewFrameBuilder
    {
        public static void ValidateDimensionableView(View view)
        {
            if (view == null) throw new ArgumentNullException(nameof(view));

            switch (view.ViewType)
            {
                case ViewType.FloorPlan:
                case ViewType.CeilingPlan:
                case ViewType.EngineeringPlan:
                case ViewType.AreaPlan:
                case ViewType.Section:
                case ViewType.Elevation:
                case ViewType.Detail:
                case ViewType.DraftingView:
                case ViewType.Legend:
                case ViewType.ThreeD:
                    return;

                default:
                    throw new InvalidOperationException(
                        $"View [{view.Id.ToLongId()}] '{view.Name}' has unsupported ViewType '{view.ViewType}'. " +
                        "Supported view types: FloorPlan, CeilingPlan, EngineeringPlan, AreaPlan, Section, Elevation, Detail, DraftingView, Legend, ThreeD.");
            }
        }

        public static ViewCoordinateFrame BuildViewFrame(View view)
        {
            if (view == null) throw new ArgumentNullException(nameof(view));

            return new ViewCoordinateFrame(
                ToPointMm(view.Origin),
                ToUnitVector(view.RightDirection),
                ToUnitVector(view.UpDirection),
                ToUnitVector(view.ViewDirection));
        }

        public static UvBoxMm? TryGetViewCropUvMm(View view, ViewCoordinateFrame frame)
        {
            try
            {
                var crop = view.CropBox;
                if (crop == null) return null;

                var tf = crop.Transform ?? Transform.Identity;
                var min = crop.Min;
                var max = crop.Max;

                var worldCorners = new[]
                {
                    tf.OfPoint(new XYZ(min.X, min.Y, min.Z)),
                    tf.OfPoint(new XYZ(min.X, min.Y, max.Z)),
                    tf.OfPoint(new XYZ(min.X, max.Y, min.Z)),
                    tf.OfPoint(new XYZ(min.X, max.Y, max.Z)),
                    tf.OfPoint(new XYZ(max.X, min.Y, min.Z)),
                    tf.OfPoint(new XYZ(max.X, min.Y, max.Z)),
                    tf.OfPoint(new XYZ(max.X, max.Y, min.Z)),
                    tf.OfPoint(new XYZ(max.X, max.Y, max.Z))
                };

                return frame.WorldToUvBoxMm(worldCorners.Select(ToPointMm));
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("DimensionViewFrameBuilder", caughtEx);
                return null;
            }
        }

        public static Element ResolveElement(
            Document hostDoc,
            long elementId,
            long? linkInstanceId,
            out Document targetDoc,
            out RevitLinkInstance? linkInst,
            out Transform? linkTf)
        {
            if (linkInstanceId.HasValue && linkInstanceId.Value > 0)
            {
                linkInst = hostDoc.GetElement(ElementIdExtensions.FromLongId(linkInstanceId.Value)) as RevitLinkInstance
                    ?? throw new InvalidOperationException($"RevitLinkInstance {linkInstanceId.Value} not found in host document.");
                targetDoc = linkInst.GetLinkDocument()
                    ?? throw new InvalidOperationException($"RevitLinkInstance {linkInstanceId.Value} ('{linkInst.Name}') is not loaded.");
                linkTf = linkInst.GetTotalTransform();
            }
            else
            {
                linkInst = null;
                targetDoc = hostDoc;
                linkTf = null;
            }

            Element elem = targetDoc.GetElement(ElementIdExtensions.FromLongId(elementId))
                ?? throw new InvalidOperationException(
                    linkInst != null
                        ? $"Element {elementId} not found in linked document '{targetDoc.Title}' (linkInstanceId={linkInstanceId})."
                        : $"Element {elementId} not found in host document.");
            return elem;
        }

        public static Reference NormalizeLinkReference(
            Document hostDoc,
            Reference rawInLinkDoc,
            RevitLinkInstance linkInst)
        {
            Reference linkRef = rawInLinkDoc.CreateLinkReference(linkInst);
            string rawStable = SafeStable(hostDoc, linkRef);
            string normalized = LinkReferenceNormalizer.NormalizeStableRepresentation(rawStable);
            if (!string.IsNullOrEmpty(normalized) && !string.Equals(normalized, rawStable, StringComparison.Ordinal))
            {
                try
                {
                    return Reference.ParseFromStableRepresentation(hostDoc, normalized);
                }
                catch (Exception caughtEx)
                {
                    ExceptionTrace.Log("DimensionViewFrameBuilder", caughtEx);
                    // Fallback to raw linkRef if ParseFromStableRepresentation rejects in future Revit versions
                }
            }
            return linkRef;
        }

        public static string SafeStable(Document doc, Reference r)
        {
            try { return r.ConvertToStableRepresentation(doc); }
            catch (Exception caughtEx) { ExceptionTrace.Log("DimensionViewFrameBuilder", caughtEx); return string.Empty; }
        }

        public static TransformPoint3D ToPointMm(XYZ p)
            => new TransformPoint3D(
                RevitUnitConverter.FeetToMm(p.X),
                RevitUnitConverter.FeetToMm(p.Y),
                RevitUnitConverter.FeetToMm(p.Z));

        public static TransformPoint3D ToUnitVector(XYZ v)
            => new TransformPoint3D(v.X, v.Y, v.Z);

        public static XYZ ToXyzFeet(TransformPoint3D pMm)
            => new XYZ(
                RevitUnitConverter.MmToFeet(pMm.X),
                RevitUnitConverter.MmToFeet(pMm.Y),
                RevitUnitConverter.MmToFeet(pMm.Z));
    }
}
