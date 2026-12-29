using System;
using System.IO;
using System.Text.Json;
using Autodesk.Revit.DB;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.Units;

namespace RevitMCP.Plugin.Commands
{
    internal static class SyncDbGeometryAndRelationsExporter
    {
        private const double FeetToMm = RevitUnitConverter.FeetToMmRatio;
        private const double SqFeetToSqM = RevitUnitConverter.SqFeetToSqMetersRatio;
        private const double CuFeetToCuM = RevitUnitConverter.CuFeetToCuMetersRatio;
        private const double RadToDeg = RevitUnitConverter.RadiansToDegreesRatio;

        public static void EmitGeometryRecord(Element elem, StreamWriter writer, JsonSerializerOptions jsonOptions, ref int geometryCount)
        {
            string? locKind = null;
            double? lx = null, ly = null, lz = null;
            double? ex = null, ey = null, ez = null;
            double? rotDeg = null;
            double? mnx = null, mny = null, mnz = null;
            double? mxx = null, mxy = null, mxz = null;

            try
            {
                Location? loc = elem.Location;
                if (loc is LocationPoint lp && lp.Point != null)
                {
                    locKind = "point";
                    lx = RoundMm(lp.Point.X);
                    ly = RoundMm(lp.Point.Y);
                    lz = RoundMm(lp.Point.Z);
                    try
                    {
                        double r = lp.Rotation * RadToDeg;
                        if (!double.IsNaN(r) && !double.IsInfinity(r))
                        {
                            rotDeg = Math.Round(r, 2);
                        }
                    }
                    catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbGeometryAndRelationsExporter", caughtEx); }
                }
                else if (loc is LocationCurve lc && lc.Curve != null)
                {
                    Curve c = lc.Curve;
                    locKind = c is Line ? "line" : (c is Arc ? "arc" : "curve");
                    if (c.IsBound)
                    {
                        XYZ p0 = c.GetEndPoint(0);
                        XYZ p1 = c.GetEndPoint(1);
                        lx = RoundMm(p0.X);
                        ly = RoundMm(p0.Y);
                        lz = RoundMm(p0.Z);
                        ex = RoundMm(p1.X);
                        ey = RoundMm(p1.Y);
                        ez = RoundMm(p1.Z);
                    }
                }
                else if (elem is Grid grid && grid.Curve != null)
                {
                    Curve c = grid.Curve;
                    locKind = c is Line ? "line" : (c is Arc ? "arc" : "curve");
                    if (c.IsBound)
                    {
                        XYZ p0 = c.GetEndPoint(0);
                        XYZ p1 = c.GetEndPoint(1);
                        lx = RoundMm(p0.X);
                        ly = RoundMm(p0.Y);
                        lz = RoundMm(p0.Z);
                        ex = RoundMm(p1.X);
                        ey = RoundMm(p1.Y);
                        ez = RoundMm(p1.Z);
                    }
                }
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbGeometryAndRelationsExporter", caughtEx); }

            try
            {
                BoundingBoxXYZ? bb = elem.get_BoundingBox(null);
                if (bb != null && bb.Min != null && bb.Max != null)
                {
                    mnx = RoundMm(bb.Min.X);
                    mny = RoundMm(bb.Min.Y);
                    mnz = RoundMm(bb.Min.Z);
                    mxx = RoundMm(bb.Max.X);
                    mxy = RoundMm(bb.Max.Y);
                    mxz = RoundMm(bb.Max.Z);
                }
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbGeometryAndRelationsExporter", caughtEx); }

            if (locKind == null && !mnx.HasValue) return;

            var geoRec = new ModelDbDumpRecord
            {
                Kind = "geo",
                LocKind = locKind ?? "none",
                LocX = lx,
                LocY = ly,
                LocZ = lz,
                EndX = ex,
                EndY = ey,
                EndZ = ez,
                RotationDeg = rotDeg,
                MinX = mnx,
                MinY = mny,
                MinZ = mnz,
                MaxX = mxx,
                MaxY = mxy,
                MaxZ = mxz
            };
            writer.WriteLine(JsonSerializer.Serialize(geoRec, jsonOptions));
            geometryCount++;
        }

        public static void EmitSpatialElementRecord(SpatialElement se, StreamWriter writer, JsonSerializerOptions jsonOptions, ref int spatialElementCount)
        {
            string kind = se is Autodesk.Revit.DB.Architecture.Room ? "room"
                : se is Autodesk.Revit.DB.Mechanical.Space ? "space"
                : se is Area ? "area"
                : "spatial";

            string? number = null;
            string? name = null;
            double? areaM2 = null;
            double? volM3 = null;
            bool isPlaced = false;
            bool isEnclosed = false;

            try { number = se.Number; } catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbGeometryAndRelationsExporter", caughtEx); }
            try
            {
                name = se.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString();
                if (string.IsNullOrEmpty(name)) name = se.Name;
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbGeometryAndRelationsExporter", caughtEx); }

            try
            {
                isPlaced = se.Location != null;
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbGeometryAndRelationsExporter", caughtEx); }

            try
            {
                double a = se.Area;
                if (!double.IsNaN(a) && !double.IsInfinity(a))
                {
                    isEnclosed = a > 1e-6;
                    areaM2 = Math.Round(a * SqFeetToSqM, 4);
                }
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbGeometryAndRelationsExporter", caughtEx); }

            try
            {
                if (se is Autodesk.Revit.DB.Architecture.Room room)
                {
                    double v = room.Volume;
                    if (!double.IsNaN(v) && !double.IsInfinity(v))
                        volM3 = Math.Round(v * CuFeetToCuM, 4);
                }
                else if (se is Autodesk.Revit.DB.Mechanical.Space space)
                {
                    double v = space.Volume;
                    if (!double.IsNaN(v) && !double.IsInfinity(v))
                        volM3 = Math.Round(v * CuFeetToCuM, 4);
                }
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbGeometryAndRelationsExporter", caughtEx); }

            var spRec = new ModelDbDumpRecord
            {
                Kind = "sp",
                SpatialKind = kind,
                SpatialNumber = number,
                Name = name,
                AreaM2 = areaM2,
                VolumeM3 = volM3,
                IsPlaced = isPlaced,
                IsEnclosed = isEnclosed
            };
            writer.WriteLine(JsonSerializer.Serialize(spRec, jsonOptions));
            spatialElementCount++;
        }

        public static void EmitRelationRecord(
            Document doc,
            Element elem,
            Phase? lastPhase,
            StreamWriter writer,
            JsonSerializerOptions jsonOptions,
            ref int relationCount)
        {
            string? hostUid = null;
            string? superUid = null;
            string? groupUid = null;
            string? assemblyUid = null;
            string? roomUid = null;
            string? fromRoomUid = null;
            string? toRoomUid = null;

            try
            {
                if (elem is FamilyInstance fi)
                {
                    if (fi.Host != null) hostUid = fi.Host.UniqueId;
                    if (fi.SuperComponent != null) superUid = fi.SuperComponent.UniqueId;

                    Phase? phase = ResolveElementPhase(doc, elem, lastPhase);
                    roomUid = SafeGetRoomUniqueId(fi, phase, mode: 0);
                    fromRoomUid = SafeGetRoomUniqueId(fi, phase, mode: 1);
                    toRoomUid = SafeGetRoomUniqueId(fi, phase, mode: 2);
                }
                else if (elem is Opening op && op.Host != null)
                {
                    hostUid = op.Host.UniqueId;
                }
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbGeometryAndRelationsExporter", caughtEx); }

            try
            {
                if (elem.GroupId != null && elem.GroupId != ElementId.InvalidElementId)
                {
                    groupUid = doc.GetElement(elem.GroupId)?.UniqueId;
                }
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbGeometryAndRelationsExporter", caughtEx); }

            try
            {
                if (elem.AssemblyInstanceId != null && elem.AssemblyInstanceId != ElementId.InvalidElementId)
                {
                    assemblyUid = doc.GetElement(elem.AssemblyInstanceId)?.UniqueId;
                }
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbGeometryAndRelationsExporter", caughtEx); }

            if (hostUid == null && superUid == null && groupUid == null &&
                assemblyUid == null && roomUid == null && fromRoomUid == null && toRoomUid == null)
            {
                return;
            }

            var relRec = new ModelDbDumpRecord
            {
                Kind = "rel",
                HostUniqueId = hostUid,
                SuperComponentUniqueId = superUid,
                GroupUniqueId = groupUid,
                AssemblyUniqueId = assemblyUid,
                RoomUniqueId = roomUid,
                FromRoomUniqueId = fromRoomUid,
                ToRoomUniqueId = toRoomUid
            };
            writer.WriteLine(JsonSerializer.Serialize(relRec, jsonOptions));
            relationCount++;
        }

        private static Phase? ResolveElementPhase(Document doc, Element elem, Phase? lastPhase)
        {
            try
            {
                ElementId createdId = elem.CreatedPhaseId;
                if (createdId != null && createdId != ElementId.InvalidElementId)
                {
                    if (doc.GetElement(createdId) is Phase createdPhase)
                    {
                        return createdPhase;
                    }
                }
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbGeometryAndRelationsExporter", caughtEx); }

            return lastPhase;
        }

        private static string? SafeGetRoomUniqueId(FamilyInstance fi, Phase? phase, int mode)
        {
            try
            {
                Autodesk.Revit.DB.Architecture.Room? r;
                if (phase != null)
                {
                    r = mode == 0 ? fi.get_Room(phase)
                        : mode == 1 ? fi.get_FromRoom(phase)
                        : fi.get_ToRoom(phase);
                }
                else
                {
                    r = mode == 0 ? fi.Room
                        : mode == 1 ? fi.FromRoom
                        : fi.ToRoom;
                }

                return r?.UniqueId;
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("SyncDbGeometryAndRelationsExporter", caughtEx);
                return null;
            }
        }

        private static double RoundMm(double feet) => Math.Round(feet * FeetToMm, 2);
    }
}
