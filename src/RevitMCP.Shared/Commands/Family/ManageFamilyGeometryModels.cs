using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Shared.Commands
{
    public class ManageFamilyGeometryRequest : IAgentAction
    {
        /// <summary>
        /// 'create_reference_planes' | 'create_sketch' | 'create_form' |
        /// 'add_constraint' | 'align_and_lock' | 'associate_parameter' | 'delete_elements'.
        /// </summary>
        public string Action { get; set; } = "create_reference_planes";

        public long? ViewId { get; set; }
        public string? WorkPlaneName { get; set; }

        // --- create_reference_planes ---
        public List<FamilyRefPlaneSpec>? Planes { get; set; }
        public List<FamilySymmetricPairSpec>? SymmetricPairs { get; set; }

        // --- create_sketch ---
        /// <summary>'detail' (default for profiles) | 'model' | 'symbolic'.</summary>
        public string? CurveKind { get; set; }
        /// <summary>Closed or open 2D loops in mm (vertices { x, y, bulge?, midPoint? }).</summary>
        public List<List<ContourVertexMm>>? Loops { get; set; }
        /// <summary>Close each loop automatically (default true).</summary>
        public bool CloseLoops { get; set; } = true;
        public string? Subcategory { get; set; }

        // --- create_form ---
        /// <summary>'extrusion' | 'sweep' | 'blend' | 'revolve'.</summary>
        public string? FormKind { get; set; }
        public bool IsSolid { get; set; } = true;
        public List<List<ContourVertexMm>>? ProfileLoops { get; set; }
        /// <summary>Top profile loops for 'blend' (mm).</summary>
        public List<List<ContourVertexMm>>? TopProfileLoops { get; set; }
        /// <summary>Loaded profile family name (or "Family: Type") for 'sweep' via NewFamilySymbolProfile.</summary>
        public string? ProfileFamilyName { get; set; }
        /// <summary>Loaded profile FamilySymbol ID for 'sweep' via NewFamilySymbolProfile.</summary>
        public long? ProfileSymbolId { get; set; }
        /// <summary>3D path points in mm for 'sweep'.</summary>
        public List<TransformPoint3D>? PathPointsMm { get; set; }
        /// <summary>Extrusion/Blend start offset in mm along workplane normal (default 0).</summary>
        public double StartMm { get; set; } = 0.0;
        /// <summary>Extrusion/Blend end offset in mm along workplane normal (default 1000).</summary>
        public double EndMm { get; set; } = 1000.0;
        /// <summary>Revolve axis start point in mm.</summary>
        public TransformPoint3D? AxisStartMm { get; set; }
        /// <summary>Revolve axis end point in mm.</summary>
        public TransformPoint3D? AxisEndMm { get; set; }
        public double StartAngleDeg { get; set; } = 0.0;
        public double EndAngleDeg { get; set; } = 360.0;
        /// <summary>Optional family Material parameter name to associate with the created form's Material.</summary>
        public string? MaterialParameter { get; set; }
        /// <summary>Optional family Yes/No parameter name to associate with the created form's Visible property.</summary>
        public string? VisibilityParameter { get; set; }

        // --- add_constraint ---
        /// <summary>'linear' | 'radial' | 'angular' | 'eq'.</summary>
        public string? ConstraintKind { get; set; }
        public List<FamilyConstraintRefSpec>? References { get; set; }
        public double LineOffsetMm { get; set; } = 200.0;
        public string? LabelParameter { get; set; }
        public bool Lock { get; set; }

        // --- align_and_lock ---
        public List<FamilyAlignmentSpec>? Alignments { get; set; }

        // --- associate_parameter ---
        public List<FamilyParameterAssociationSpec>? Associations { get; set; }

        // --- delete_elements ---
        public List<long>? ElementIds { get; set; }

        public string? TransactionName { get; set; }
        public string? ActionSummary { get; set; }
        public string? AgentName { get; set; }
    }

    public class FamilyRefPlaneSpec
    {
        public string? Name { get; set; }
        public TransformPoint3D BubbleEndMm { get; set; } = new TransformPoint3D();
        public TransformPoint3D FreeEndMm { get; set; } = new TransformPoint3D();
        /// <summary>Optional cut vector (default Z=(0,0,1) for XY plan planes).</summary>
        public TransformPoint3D? CutVecMm { get; set; }
        /// <summary>'StrongReference' | 'WeakReference' | 'NotAReference' | 'Left' | 'Right' | 'Top' | 'Bottom' | 'CenterLR' | 'CenterFB'.</summary>
        public string? IsReference { get; set; }
        public bool Pin { get; set; }
    }

    public class FamilySymmetricPairSpec
    {
        public string FirstPlane { get; set; } = string.Empty;
        public string CenterPlane { get; set; } = string.Empty;
        public string SecondPlane { get; set; } = string.Empty;
        public bool Equal { get; set; } = true;
        /// <summary>Optional overall dimension parameter name between FirstPlane and SecondPlane.</summary>
        public string? OverallLabelParameter { get; set; }
        public double LineOffsetMm { get; set; } = 200.0;
    }

    public class FamilyConstraintRefSpec
    {
        public string? RefPlaneName { get; set; }
        public long? ElementId { get; set; }
        /// <summary>'curve' (default) | 'center' | 'start' | 'end' | 'face'.</summary>
        public string? RefPart { get; set; }
        /// <summary>Optional face normal direction { x, y, z } when RefPart == 'face'.</summary>
        public TransformPoint3D? FaceNormal { get; set; }
    }

    public class FamilyAlignmentSpec
    {
        public long? ViewId { get; set; }
        public string? TargetRefPlaneName { get; set; }
        public long? TargetElementId { get; set; }
        public TransformPoint3D? TargetFaceNormal { get; set; }
        public long SourceElementId { get; set; }
        /// <summary>'curve' (default) | 'start' | 'end' | 'face'.</summary>
        public string? SourceRefPart { get; set; }
        public TransformPoint3D? SourceFaceNormal { get; set; }
        public bool Lock { get; set; } = true;
    }

    public class FamilyParameterAssociationSpec
    {
        public long ElementId { get; set; }
        public string ElementParameterName { get; set; } = string.Empty;
        public string FamilyParameterName { get; set; } = string.Empty;
    }

    public class ManageFamilyGeometryResult : IRevitCommandResult
    {
        public bool Success { get; set; } = true;
        public string Action { get; set; } = string.Empty;
        public List<long>? CreatedElementIds { get; set; }
        public List<long>? AffectedElementIds { get; set; }
        public List<string>? Details { get; set; }
        public string? Message { get; set; }
        public string? ErrorMessage { get; set; }
        public List<WarningRecord>? Warnings { get; set; }
    }
}
