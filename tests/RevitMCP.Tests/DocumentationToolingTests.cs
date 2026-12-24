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
    }
}
