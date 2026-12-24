using System;
using System.Collections.Generic;

namespace RevitMCP.Shared.Commands
{
    public sealed class ResolvedContourSegment2D
    {
        public double StartX { get; set; }
        public double StartY { get; set; }
        public double EndX { get; set; }
        public double EndY { get; set; }
        public bool IsArc { get; set; }
        public double ArcMidX { get; set; }
        public double ArcMidY { get; set; }
    }

    /// <summary>
    /// Pure 2D contour normalization and arc math (in millimetres) for FilledRegion / MaskingRegion / RevisionCloud.
    /// Guarantees contiguous, closed loops where each segment starts at the exact previous vertex.
    /// </summary>
    public static class AnnotationContourMath
    {
        /// <summary>Default minimum segment length in mm (safely above Revit's ~0.79 mm ShortCurveTolerance).</summary>
        public const double DefaultMinSegmentMm = 1.0;

        /// <summary>
        /// Normalizes an ordered list of 2D vertices into contiguous closed segments (lines and arcs).
        /// Filters out consecutive duplicate vertices and any explicit closing duplicate of the first vertex.
        /// </summary>
        public static List<ResolvedContourSegment2D> BuildClosedSegments(
            IReadOnlyList<ContourVertexMm> rawVertices,
            out string? error,
            double minSegmentMm = DefaultMinSegmentMm)
        {
            error = null;
            var segments = new List<ResolvedContourSegment2D>();

            if (rawVertices == null || rawVertices.Count < 2)
            {
                error = "Contour loop requires at least 3 vertices (or 2 vertices with non-zero bulge for arcs).";
                return segments;
            }

            // 1. Filter out consecutive near-identical vertices
            var cleaned = new List<ContourVertexMm>(rawVertices.Count);
            for (int i = 0; i < rawVertices.Count; i++)
            {
                ContourVertexMm v = rawVertices[i];
                if (v == null) continue;

                if (cleaned.Count > 0)
                {
                    ContourVertexMm prev = cleaned[cleaned.Count - 1];
                    if (Distance(prev.ResolvedX, prev.ResolvedY, v.ResolvedX, v.ResolvedY) < minSegmentMm)
                    {
                        continue;
                    }
                }

                cleaned.Add(v);
            }

            // 2. Drop closing duplicate if last vertex matches first vertex
            while (cleaned.Count > 1 &&
                   Distance(
                       cleaned[cleaned.Count - 1].ResolvedX,
                       cleaned[cleaned.Count - 1].ResolvedY,
                       cleaned[0].ResolvedX,
                       cleaned[0].ResolvedY) < minSegmentMm)
            {
                cleaned.RemoveAt(cleaned.Count - 1);
            }

            if (cleaned.Count < 2)
            {
                error = "Contour loop collapsed to fewer than 2 distinct vertices after deduplication.";
                return segments;
            }

            bool hasAnyArc = false;
            for (int i = 0; i < cleaned.Count; i++)
            {
                if (Math.Abs(cleaned[i].Bulge) > 1e-6 || cleaned[i].MidPoint != null)
                {
                    hasAnyArc = true;
                    break;
                }
            }

            if (cleaned.Count < 3 && !hasAnyArc)
            {
                error = "Straight-line contour loop requires at least 3 distinct vertices.";
                return segments;
            }

            // 3. Chain segments strictly: segment i goes from cleaned[i] -> cleaned[(i + 1) % n]
            for (int i = 0; i < cleaned.Count; i++)
            {
                ContourVertexMm a = cleaned[i];
                ContourVertexMm b = cleaned[(i + 1) % cleaned.Count];

                double ax = a.ResolvedX;
                double ay = a.ResolvedY;
                double bx = b.ResolvedX;
                double by = b.ResolvedY;

                double chordLen = Distance(ax, ay, bx, by);
                if (chordLen < minSegmentMm)
                {
                    error = $"Contour segment {i} is shorter than {minSegmentMm:0.##} mm ({chordLen:0.##} mm).";
                    return new List<ResolvedContourSegment2D>();
                }

                bool isArc = false;
                double midX = 0;
                double midY = 0;

                if (a.MidPoint != null)
                {
                    midX = a.MidPoint.U;
                    midY = a.MidPoint.V;
                    if (!IsCollinear(ax, ay, bx, by, midX, midY, 1e-3))
                    {
                        isArc = true;
                    }
                }
                else if (Math.Abs(a.Bulge) > 1e-6)
                {
                    (midX, midY) = ComputeArcMidPoint(ax, ay, bx, by, a.Bulge);
                    isArc = true;
                }

                segments.Add(new ResolvedContourSegment2D
                {
                    StartX = ax,
                    StartY = ay,
                    EndX = bx,
                    EndY = by,
                    IsArc = isArc,
                    ArcMidX = midX,
                    ArcMidY = midY
                });
            }

            return segments;
        }

        /// <summary>
        /// Computes the exact midpoint on a circular arc from (x0, y0) to (x1, y1) with DXF bulge = tan(sweepAngle / 4).
        /// Positive bulge sweeps CCW (bulges to the right of chord vector p0 -> p1); negative bulge sweeps CW.
        /// </summary>
        public static (double MidX, double MidY) ComputeArcMidPoint(
            double x0,
            double y0,
            double x1,
            double y1,
            double bulge)
        {
            double dx = x1 - x0;
            double dy = y1 - y0;
            double chordLen = Math.Sqrt(dx * dx + dy * dy);
            if (chordLen < 1e-9 || Math.Abs(bulge) < 1e-9)
            {
                return ((x0 + x1) * 0.5, (y0 + y1) * 0.5);
            }

            double mx = (x0 + x1) * 0.5;
            double my = (y0 + y1) * 0.5;

            // Right perpendicular unit vector of chord (dx, dy): (dy, -dx) / L
            double rx = dy / chordLen;
            double ry = -dx / chordLen;

            // Sagitta = bulge * L / 2
            double sagitta = bulge * chordLen * 0.5;
            return (mx + rx * sagitta, my + ry * sagitta);
        }

        private static double Distance(double x0, double y0, double x1, double y1)
        {
            double dx = x1 - x0;
            double dy = y1 - y0;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static bool IsCollinear(double x0, double y0, double x1, double y1, double xm, double ym, double tolMm)
        {
            double dx = x1 - x0;
            double dy = y1 - y0;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-9) return true;
            double cross = Math.Abs(dx * (ym - y0) - dy * (xm - x0));
            return (cross / len) < tolMm;
        }
    }
}
