using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitMCP.Shared.Commands
{
    /// <summary>
    /// Pure 2D sheet layout math (in millimetres, sheet U/V coordinates).
    /// Contains zero hardcoded titleblock/stamp margins: the caller supplies the usable
    /// work area (either explicitly from the agent or the full TitleBlockOutlineMm).
    /// </summary>
    public static class SheetLayoutMath
    {
        public const double DefaultGapMm = 8.0;
        public const double DefaultGridStepMm = 10.0;

        /// <summary>
        /// Computes a center point (in mm) for placing a viewport of size
        /// (<paramref name="widthMm"/> x <paramref name="heightMm"/>) inside <paramref name="workArea"/>
        /// without overlapping any box in <paramref name="occupiedBoxes"/>.
        ///
        /// Strategy:
        /// - 'center' (or empty): geometric center of workArea.
        /// - 'next_free':
        ///   1) Scan top-to-bottom, left-to-right inside workArea with step 10 mm and clearance gapMm.
        ///   2) If nothing fits with gapMm, retry with minimal 2 mm clearance inside workArea.
        ///   3) Guaranteed non-overlapping fallback: place next to the rightmost or bottommost
        ///      occupied box so two viewports NEVER land directly on top of each other.
        /// </summary>
        public static UvPointMm FindViewportCenter(
            UvBoxMm workArea,
            IReadOnlyList<UvBoxMm> occupiedBoxes,
            double widthMm,
            double heightMm,
            string? autoLayout,
            double gapMm = DefaultGapMm,
            double stepMm = DefaultGridStepMm)
        {
            double cx = (workArea.MinU + workArea.MaxU) * 0.5;
            double cy = (workArea.MinV + workArea.MaxV) * 0.5;

            bool isNextFree = string.Equals(autoLayout?.Trim(), "next_free", StringComparison.OrdinalIgnoreCase);
            if (!isNextFree)
            {
                return new UvPointMm(Math.Round(cx, 2), Math.Round(cy, 2));
            }

            double halfW = Math.Max(0.5, widthMm * 0.5);
            double halfH = Math.Max(0.5, heightMm * 0.5);
            double safeStep = Math.Max(2.0, stepMm);

            // Pass 1: inside workArea with requested gapMm
            UvPointMm? found = TryGridSearch(workArea, occupiedBoxes, halfW, halfH, gapMm, safeStep);
            if (found != null) return found;

            // Pass 2: inside workArea with tighter clearance (2 mm)
            if (gapMm > 2.0)
            {
                found = TryGridSearch(workArea, occupiedBoxes, halfW, halfH, 2.0, Math.Min(safeStep, 5.0));
                if (found != null) return found;
            }

            // Pass 3: guaranteed non-overlapping fallback outside workArea if needed
            if (occupiedBoxes == null || occupiedBoxes.Count == 0)
            {
                return new UvPointMm(Math.Round(cx, 2), Math.Round(cy, 2));
            }

            // Prefer stacking below the lowest occupied box on portrait sheets, or to the right on landscape sheets
            bool isPortrait = (workArea.MaxV - workArea.MinV) >= (workArea.MaxU - workArea.MinU);
            double minOccupiedV = occupiedBoxes.Min(b => b.MinV);
            double maxOccupiedU = occupiedBoxes.Max(b => b.MaxU);

            if (isPortrait)
            {
                return new UvPointMm(
                    Math.Round(cx, 2),
                    Math.Round(minOccupiedV - gapMm - halfH, 2));
            }

            return new UvPointMm(
                Math.Round(maxOccupiedU + gapMm + halfW, 2),
                Math.Round(cy, 2));
        }

        private static UvPointMm? TryGridSearch(
            UvBoxMm area,
            IReadOnlyList<UvBoxMm>? occupied,
            double halfW,
            double halfH,
            double gapMm,
            double stepMm)
        {
            double startX = area.MinU + halfW;
            double endX = area.MaxU - halfW;
            double startY = area.MaxV - halfH;
            double endY = area.MinV + halfH;

            if (startX > endX + 0.5 || startY < endY - 0.5)
            {
                return null;
            }

            // Build candidate Y coordinates (top-down, always including the exact bottom edge endY)
            var yCandidates = new List<double>();
            for (double y = startY; y >= endY; y -= stepMm)
            {
                yCandidates.Add(y);
            }
            if (yCandidates.Count == 0 || Math.Abs(yCandidates[yCandidates.Count - 1] - endY) > 0.5)
            {
                yCandidates.Add(endY);
            }

            // Build candidate X coordinates (try centered X first when portrait/narrow, then left-to-right)
            var xCandidates = new List<double>();
            double midX = (startX + endX) * 0.5;
            bool preferCenteredX = (area.MaxU - area.MinU) < (halfW * 2.0 * 1.6);
            if (preferCenteredX)
            {
                xCandidates.Add(midX);
            }
            for (double x = startX; x <= endX; x += stepMm)
            {
                xCandidates.Add(x);
            }
            if (Math.Abs(xCandidates[xCandidates.Count - 1] - endX) > 0.5)
            {
                xCandidates.Add(endX);
            }

            foreach (double y in yCandidates)
            {
                foreach (double x in xCandidates)
                {
                    if (!CollidesWithAny(x - halfW, y - halfH, x + halfW, y + halfH, occupied, gapMm))
                    {
                        return new UvPointMm(Math.Round(x, 2), Math.Round(y, 2));
                    }
                }
            }

            return null;
        }

        public static bool CollidesWithAny(
            double minU,
            double minV,
            double maxU,
            double maxV,
            IReadOnlyList<UvBoxMm>? occupied,
            double gapMm)
        {
            if (occupied == null || occupied.Count == 0) return false;
            for (int i = 0; i < occupied.Count; i++)
            {
                UvBoxMm ex = occupied[i];
                double du = Math.Min(maxU, ex.MaxU) - Math.Max(minU, ex.MinU);
                double dv = Math.Min(maxV, ex.MaxV) - Math.Max(minV, ex.MinV);
                if (du > -gapMm && dv > -gapMm)
                {
                    return true;
                }
            }
            return false;
        }
    }
}
