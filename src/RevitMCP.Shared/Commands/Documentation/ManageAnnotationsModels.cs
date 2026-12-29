using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Shared.Commands
{
    /// <summary>
    /// A 2D vertex in millimetres for closed contours (FilledRegion, MaskingRegion, RevisionCloud).
    /// Supports straight segments (bulge = 0) and circular arcs via DXF bulge = tan(angle / 4)
    /// or an explicit arc midPoint between this vertex and the next vertex.
    /// </summary>
    public class ContourVertexMm
    {
        public double X { get; set; }
        public double Y { get; set; }

        /// <summary>Optional alias for X in view UV coordinates.</summary>
        public double? U { get; set; }

        /// <summary>Optional alias for Y in view UV coordinates.</summary>
        public double? V { get; set; }

        /// <summary>
        /// Optional DXF-style bulge = tan(sweepAngle / 4) for the segment from this vertex to the next vertex.
        /// 0 = straight line, &gt; 0 = CCW arc, &lt; 0 = CW arc (e.g. 1.0 = CCW semicircle).
        /// </summary>
        public double Bulge { get; set; }

        /// <summary>Optional intermediate point on the arc between this vertex and the next vertex (overrides Bulge).</summary>
        public UvPointMm? MidPoint { get; set; }

        public double ResolvedX => U ?? X;
        public double ResolvedY => V ?? Y;
    }

    public class TextLeaderSpec
    {
        /// <summary>Leader arrow end point in mm.</summary>
        public UvPointMm EndMm { get; set; } = new UvPointMm();

        /// <summary>Optional leader elbow point in mm.</summary>
        public UvPointMm? ElbowMm { get; set; }

        /// <summary>Leader attachment side: 'left' (default) or 'right'.</summary>
        public string? Side { get; set; }
    }

    public class ManageAnnotationsRequest : IAgentAction
    {
        /// <summary>
        /// 'inspect' | 'create_filled_region' | 'create_text_note' | 'place_symbol' | 'create_revision_cloud' | 'delete'.
        /// </summary>
        public string Action { get; set; } = "inspect";

        /// <summary>Target view or sheet ID. Omit to use the active view.</summary>
        public long? ViewId { get; set; }

        /// <summary>
        /// Coordinate interpretation for 2D points (mm):
        /// 'world' (project X,Y in mm projected onto view plane; default for FloorPlan/CeilingPlan/AreaPlan)
        /// or 'view_uv' (U along View.RightDirection, V along View.UpDirection from View.Origin; default for Sections/Elevations/Drafting/Sheets).
        /// </summary>
        public string? CoordMode { get; set; }

        // --- FilledRegion / MaskingRegion / RevisionCloud ---
        /// <summary>Ordered vertices of the outer closed contour (mm).</summary>
        public List<ContourVertexMm>? OuterLoop { get; set; }

        /// <summary>Optional inner cutout loops (holes) for FilledRegion/MaskingRegion (mm).</summary>
        public List<List<ContourVertexMm>>? InnerLoops { get; set; }

        /// <summary>When true on 'create_filled_region', prefers a masking FilledRegionType.</summary>
        public bool IsMasking { get; set; }

        /// <summary>Optional GraphicsStyle name for region boundary lines (e.g. '&lt;Invisible lines&gt;', '&lt;Невидимые линии&gt;').</summary>
        public string? LineStyleName { get; set; }

        // --- Shared type selector ---
        public long? TypeId { get; set; }
        public string? TypeName { get; set; }
        public string? FamilyName { get; set; }

        // --- TextNote ---
        public string? Text { get; set; }
        public UvPointMm? PositionMm { get; set; }
        public double? WidthMm { get; set; }
        /// <summary>Horizontal alignment for TextNote: 'left' (default), 'center', or 'right'.</summary>
        public string? HorizontalAlignment { get; set; }
        public List<TextLeaderSpec>? Leaders { get; set; }

        // --- 2D Symbol / DetailComponent ---
        public double RotationDeg { get; set; }

        // --- RevisionCloud ---
        public long? RevisionId { get; set; }
        public string? Comments { get; set; }
        public string? Mark { get; set; }

        // --- Delete ---
        public List<long>? ElementIds { get; set; }

        public string? TransactionName { get; set; }
        public string? ActionSummary { get; set; }
        public string? AgentName { get; set; }
    }

    public class AnnotationInfo
    {
        public long ElementId { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string? TypeName { get; set; }
        public string? Text { get; set; }
        public UvBoxMm? BoundsUvMm { get; set; }
    }

    public class ManageAnnotationsResult : IRevitCommandResult
    {
        public bool Success { get; set; } = true;
        public string Action { get; set; } = string.Empty;
        public long? ViewId { get; set; }
        public string? ViewName { get; set; }
        public long? CreatedElementId { get; set; }
        public List<long>? CreatedElementIds { get; set; }
        public UvBoxMm? BoundsMm { get; set; }
        public List<long>? DeletedElementIds { get; set; }
        public List<AnnotationInfo>? Annotations { get; set; }
        public int SegmentCount { get; set; }
        public int LoopCount { get; set; }
        public string? Message { get; set; }
        public string? ErrorMessage { get; set; }
        public List<WarningRecord>? Warnings { get; set; }
    }
}
