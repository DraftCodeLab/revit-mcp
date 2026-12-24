using System;
using System.Collections.Generic;
using System.Linq;
using RevitMCP.Cli.Mcp;
using RevitMCP.Shared;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Scripting;
using Xunit;

namespace RevitMCP.Tests
{
    public class DocumentationToolingTests
    {
        [Fact]
        public void ContourMath_StraightRectangle_ChainsContiguouslyAndDropsClosingDuplicate()
        {
            var verts = new List<ContourVertexMm>
            {
                new ContourVertexMm { X = 0, Y = 0 },
                new ContourVertexMm { X = 1000, Y = 0 },
                new ContourVertexMm { X = 1000.2, Y = 0.1 }, // duplicate within 1 mm -> filtered
                new ContourVertexMm { X = 1000, Y = 500 },
                new ContourVertexMm { X = 0, Y = 500 },
                new ContourVertexMm { X = 0, Y = 0 }         // explicit closing duplicate -> filtered
            };

            var segs = AnnotationContourMath.BuildClosedSegments(verts, out string? error);
            Assert.Null(error);
            Assert.Equal(4, segs.Count);

            for (int i = 0; i < segs.Count; i++)
            {
                var cur = segs[i];
                var next = segs[(i + 1) % segs.Count];
                Assert.False(cur.IsArc);
                Assert.Equal(cur.EndX, next.StartX);
                Assert.Equal(cur.EndY, next.StartY);
            }
        }

        [Fact]
        public void ContourMath_BulgeArc_ComputesExactCcwAndCwMidPoints()
        {
            // CCW semicircle from (0,0) to (100,0) -> midpoint at (50, -50)
            var ccw = AnnotationContourMath.ComputeArcMidPoint(0, 0, 100, 0, 1.0);
            Assert.Equal(50.0, ccw.MidX, 6);
            Assert.Equal(-50.0, ccw.MidY, 6);

            // CW semicircle from (0,0) to (100,0) -> midpoint at (50, +50)
            var cw = AnnotationContourMath.ComputeArcMidPoint(0, 0, 100, 0, -1.0);
            Assert.Equal(50.0, cw.MidX, 6);
            Assert.Equal(50.0, cw.MidY, 6);

            // 2-vertex closed circle via two semicircles (bulge = 1.0)
            var circleVerts = new List<ContourVertexMm>
            {
                new ContourVertexMm { X = 0, Y = 0, Bulge = 1.0 },
                new ContourVertexMm { X = 100, Y = 0, Bulge = 1.0 }
            };
            var segs = AnnotationContourMath.BuildClosedSegments(circleVerts, out string? error);
            Assert.Null(error);
            Assert.Equal(2, segs.Count);
            Assert.All(segs, s => Assert.True(s.IsArc));
            Assert.Equal(50.0, segs[0].ArcMidX, 6);
            Assert.Equal(-50.0, segs[0].ArcMidY, 6);
            Assert.Equal(50.0, segs[1].ArcMidX, 6);
            Assert.Equal(50.0, segs[1].ArcMidY, 6);
        }

        [Fact]
        public void ContourMath_ExplicitMidPoint_ProducesArcSegment()
        {
            var verts = new List<ContourVertexMm>
            {
                new ContourVertexMm { X = 0, Y = 0, MidPoint = new UvPointMm(50, -25) },
                new ContourVertexMm { X = 100, Y = 0 },
                new ContourVertexMm { X = 100, Y = 100 },
                new ContourVertexMm { X = 0, Y = 100 }
            };

            var segs = AnnotationContourMath.BuildClosedSegments(verts, out string? error);
            Assert.Null(error);
            Assert.Equal(4, segs.Count);
            Assert.True(segs[0].IsArc);
            Assert.Equal(50, segs[0].ArcMidX);
            Assert.Equal(-25, segs[0].ArcMidY);
            Assert.False(segs[1].IsArc);
        }

        [Fact]
        public void ContourMath_RejectsDegenerateStraightLoop()
        {
            var verts = new List<ContourVertexMm>
            {
                new ContourVertexMm { X = 0, Y = 0 },
                new ContourVertexMm { X = 100, Y = 0 }
            };

            var segs = AnnotationContourMath.BuildClosedSegments(verts, out string? error);
            Assert.NotNull(error);
            Assert.Empty(segs);
        }

        [Fact]
        public void DocumentationTools_RegisteredInCatalogAndHiddenInCodeProfile()
        {
            var registry = McpToolRegistry.CreateDefault();
            string[] newTools = { "manage_tags", "manage_annotations", "manage_sheets" };

            foreach (string name in newTools)
            {
                Assert.True(registry.TryGetTool(name, out var tool) && tool != null, $"Missing MCP tool {name}");
                Assert.True(ScriptToolCatalog.TryGet(name, out var desc) && desc != null, $"Missing ScriptToolCatalog entry {name}");
                Assert.True(McpToolRegistry.IsHiddenInCodeProfile(name), $"{name} should stay hidden in code profile");
                Assert.NotNull(registry.GetToolSchema(name));
            }
        }

        [Fact]
        public void ContourMath_EnsureClockwise_ReversesCcwAndPreservesArcMidpoint()
        {
            // CCW square with bulge=0.5 on bottom edge (0,0)->(1000,0)
            var ccw = new List<ContourVertexMm>
            {
                new ContourVertexMm { X = 0, Y = 0, Bulge = 0.5 },
                new ContourVertexMm { X = 1000, Y = 0 },
                new ContourVertexMm { X = 1000, Y = 1000 },
                new ContourVertexMm { X = 0, Y = 1000 }
            };

            Assert.True(AnnotationContourMath.ComputeSignedArea(ccw) > 0);
            var origSegs = AnnotationContourMath.BuildClosedSegments(ccw, out string? origErr);
            Assert.Null(origErr);

            var cw = AnnotationContourMath.EnsureClockwise(ccw);
            Assert.True(AnnotationContourMath.ComputeSignedArea(cw) < 0);

            var revSegs = AnnotationContourMath.BuildClosedSegments(cw, out string? revErr);
            Assert.Null(revErr);
            Assert.Equal(4, revSegs.Count);

            // Reversed arc segment must pass through the exact same arc midpoint
            var origArc = origSegs.Find(s => s.IsArc);
            var revArc = revSegs.Find(s => s.IsArc);
            Assert.NotNull(origArc);
            Assert.NotNull(revArc);
            Assert.InRange(Math.Abs(origArc!.ArcMidX - revArc!.ArcMidX), 0, 1e-6);
            Assert.InRange(Math.Abs(origArc.ArcMidY - revArc.ArcMidY), 0, 1e-6);

            // Already CW loop stays unchanged
            var cwAgain = AnnotationContourMath.EnsureClockwise(cw);
            Assert.True(AnnotationContourMath.ComputeSignedArea(cwAgain) < 0);
        }

        [Fact]
        public void SheetLayoutMath_NextFree_A4Portrait_PlacesPlanAndSectionWithoutOverlap()
        {
            // Exact smoke-test A4K sheet: [-210..0] x [0..297], agent workArea excluding header (~55 mm top) & stamp (~40 mm bottom)
            var workArea = new UvBoxMm { MinU = -195, MinV = 40, MaxU = -5, MaxV = 242 };
            var occupied = new List<UvBoxMm>();

            // 1. Place Plan (122.6 x 122.4 mm)
            UvPointMm c1 = SheetLayoutMath.FindViewportCenter(workArea, occupied, 122.6, 122.4, "next_free");
            var box1 = new UvBoxMm { MinU = c1.U - 61.3, MaxU = c1.U + 61.3, MinV = c1.V - 61.2, MaxV = c1.V + 61.2 };
            occupied.Add(box1);

            // 2. Place Section (150.8 x 71.6 mm)
            UvPointMm c2 = SheetLayoutMath.FindViewportCenter(workArea, occupied, 150.8, 71.6, "next_free");
            var box2 = new UvBoxMm { MinU = c2.U - 75.4, MaxU = c2.U + 75.4, MinV = c2.V - 35.8, MaxV = c2.V + 35.8 };

            Assert.False(SheetLayoutMath.CollidesWithAny(box2.MinU, box2.MinV, box2.MaxU, box2.MaxV, occupied, gapMm: 0.5));
            Assert.True(box2.MinV >= workArea.MinV - 0.5 && box2.MaxV <= workArea.MaxV + 0.5);
        }

        [Fact]
        public void SheetLayoutMath_NextFree_OverflowFallback_NeverOverlapsExisting()
        {
            var tinyArea = new UvBoxMm { MinU = 0, MinV = 0, MaxU = 100, MaxV = 100 };
            var occupied = new List<UvBoxMm> { new UvBoxMm { MinU = 10, MinV = 10, MaxU = 90, MaxV = 90 } };

            UvPointMm c2 = SheetLayoutMath.FindViewportCenter(tinyArea, occupied, 80, 80, "next_free");
            Assert.False(SheetLayoutMath.CollidesWithAny(c2.U - 40, c2.V - 40, c2.U + 40, c2.V + 40, occupied, gapMm: 0.5));
        }

        [Fact]
        public void View3DMath_PresetsAndEyeTarget_ProduceOrthonormalVectors()
        {
            foreach (string preset in new[] { "iso_ne", "iso_nw", "iso_se", "iso_sw", "front", "back", "left", "right", "top" })
            {
                var cam = View3DMath.BuildFromPreset(preset, 3000, 2000, 1500, 8000);
                double fLen = Math.Sqrt(cam.ForwardX * cam.ForwardX + cam.ForwardY * cam.ForwardY + cam.ForwardZ * cam.ForwardZ);
                double uLen = Math.Sqrt(cam.UpX * cam.UpX + cam.UpY * cam.UpY + cam.UpZ * cam.UpZ);
                double dot = cam.ForwardX * cam.UpX + cam.ForwardY * cam.UpY + cam.ForwardZ * cam.UpZ;

                Assert.InRange(fLen, 0.9999, 1.0001);
                Assert.InRange(uLen, 0.9999, 1.0001);
                Assert.InRange(Math.Abs(dot), 0.0, 1e-6);
            }

            // Custom eye/target with non-orthogonal up vector is auto-orthogonalized
            var custom = View3DMath.BuildFromEyeAndTarget(10000, 10000, 8000, 0, 0, 0, 0, 0, 1);
            double customDot = custom.ForwardX * custom.UpX + custom.ForwardY * custom.UpY + custom.ForwardZ * custom.UpZ;
            Assert.InRange(Math.Abs(customDot), 0.0, 1e-6);
        }
    }
}
