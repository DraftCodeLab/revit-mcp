using System;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Dimensions;
using RevitMCP.Shared.Units;

namespace RevitMCP.Plugin.Commands.Dimensions
{
    internal static class SpotElevationCreator
    {
        public static void Execute(
            Document doc,
            View view,
            ManageDimensionsRequest request,
            ManageDimensionsResult result)
        {
            if (!request.ElementId.HasValue || request.ElementId.Value <= 0)
            {
                throw new InvalidOperationException("'elementId' is required for create_spot_elevation.");
            }

            var frame = DimensionReferenceResolver.BuildViewFrame(view);
            var (faceInfo, originPt, _) = DimensionReferenceResolver.ResolveSpotTargetAndPoint(
                doc, view, frame,
                request.ElementId.Value,
                request.LinkInstanceId,
                request.Side ?? "top",
                request.NearPointMm,
                request.OriginUvMm,
                request.OriginMm);

            bool isSectionOrElev = view.ViewType == ViewType.Section || view.ViewType == ViewType.Elevation;
            var (defaultBend, defaultEnd) = DimensionTextMetrics.ComputeDefaultSpotOffsetsMm(view.Scale, isSectionOrElev);

            var bendOff = request.BendOffsetUvMm ?? defaultBend;
            var endOff = request.EndOffsetUvMm ?? defaultEnd;

            XYZ bendPt = request.HasLeader
                ? originPt + RevitUnitConverter.MmToFeet(bendOff.Du) * view.RightDirection + RevitUnitConverter.MmToFeet(bendOff.Dv) * view.UpDirection
                : originPt;
            XYZ endPt = request.HasLeader
                ? originPt + RevitUnitConverter.MmToFeet(endOff.Du) * view.RightDirection + RevitUnitConverter.MmToFeet(endOff.Dv) * view.UpDirection
                : originPt;

            SpotDimension spot = doc.Create.NewSpotElevation(
                view,
                faceInfo.Reference,
                originPt,
                bendPt,
                endPt,
                originPt,
                request.HasLeader);

            if (spot == null)
            {
                throw new InvalidOperationException("Revit returned null from Document.Create.NewSpotElevation.");
            }

            DimensionType? spotType = DimensionViewHelpers.ResolveDimensionType(doc, request.DimensionTypeId, request.DimensionTypeName, isSpot: true);
            if (spotType != null && spot.GetTypeId() != spotType.Id)
            {
                spot.ChangeTypeId(spotType.Id);
            }

            doc.Regenerate();

            result.DimensionId = spot.Id.ToLongId();
            result.TypeName = spot.DimensionType?.Name;
            result.ValueString = DimensionViewHelpers.SafeGetValueString(spot);
            result.OriginUvMm = DimensionViewHelpers.TryPointToUv(frame, () => spot.Origin);
#if REVIT_2019 || REVIT_2020
            result.ShoulderUvMm = request.HasLeader ? DimensionViewHelpers.TryPointToUv(frame, () => bendPt) : result.OriginUvMm;
#else
            result.ShoulderUvMm = DimensionViewHelpers.TryPointToUv(frame, () => spot.LeaderShoulderPosition);
#endif
            result.EndUvMm = DimensionViewHelpers.TryPointToUv(frame, () => spot.LeaderEndPosition);
            result.BboxUvMm = DimensionViewHelpers.GetBboxUvMm(spot, view, frame);
        }
    }
}
