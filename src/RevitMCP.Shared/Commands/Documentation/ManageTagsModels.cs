using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Shared.Commands
{
    public class ManageTagsRequest : IAgentAction
    {
        /// <summary>
        /// 'inspect' | 'tag_elements' | 'create_multi_reference' | 'move' | 'delete'.
        /// </summary>
        public string Action { get; set; } = "inspect";

        /// <summary>Target view ID. Omit to use the active view.</summary>
        public long? ViewId { get; set; }

        /// <summary>Element IDs to tag (for 'tag_elements' or 'create_multi_reference').</summary>
        public List<long>? ElementIds { get; set; }

        /// <summary>Optional RevitLinkInstance ID when tagging elements inside a linked model.</summary>
        public long? LinkInstanceId { get; set; }

        /// <summary>
        /// Tagging mode for 'tag_elements': 'by_category' (default), 'by_material', or 'multi_leader' (Revit 2022+).
        /// Room/Space/Area elements automatically use RoomTag/SpaceTag/AreaTag.
        /// </summary>
        public string? TagMode { get; set; }

        /// <summary>Optional tag FamilySymbol ID.</summary>
        public long? TagTypeId { get; set; }

        /// <summary>Optional tag family or type name (fuzzy match supported).</summary>
        public string? TagTypeName { get; set; }

        /// <summary>Tag orientation: 'horizontal' (default), 'vertical', or 'model'.</summary>
        public string? Orientation { get; set; }

        /// <summary>Whether to add a leader line (default false).</summary>
        public bool HasLeader { get; set; }

        /// <summary>
        /// Leader line geometry when HasLeader is true:
        /// 'shelf' (default — clean angled leg + strictly horizontal shelf to tag text),
        /// 'straight' (single straight line with no kink),
        /// or 'default' (Revit built-in leader elbow).
        /// </summary>
        public string? LeaderStyle { get; set; }

        /// <summary>Horizontal shelf length in paper-space mm for leaderStyle='shelf' (default 6.0 mm on sheet).</summary>
        public double? LeaderShelfMm { get; set; }

        /// <summary>Optional leader end condition: 'attached' (default) or 'free'.</summary>
        public string? LeaderEndCondition { get; set; }

        /// <summary>Optional offset of tag head from element center in view UV coordinates (mm).</summary>
        public UvOffsetMm? OffsetUvMm { get; set; }

        /// <summary>Optional explicit tag head position in view UV coordinates (mm) for 'move' or 'multi_leader'.</summary>
        public UvPointMm? HeadPositionUvMm { get; set; }

        /// <summary>Optional leader elbow position in view UV coordinates (mm).</summary>
        public UvPointMm? LeaderElbowUvMm { get; set; }

        /// <summary>Skip elements that already have a tag on the target view (default true).</summary>
        public bool SkipAlreadyTagged { get; set; } = true;

        /// <summary>Automatically stagger overlapping tags on the view (default false).</summary>
        public bool AutoStagger { get; set; }

        /// <summary>Step in mm when staggering overlapping tags (default 350 model mm, scaled by view if omitted).</summary>
        public double? StaggerStepMm { get; set; }

        /// <summary>Existing tag element IDs (for 'move' or 'delete').</summary>
        public List<long>? TagIds { get; set; }

        /// <summary>Optional MultiReferenceAnnotation specification (for 'create_multi_reference').</summary>
        public MultiReferenceAnnotationSpec? MultiReference { get; set; }

        public string? TransactionName { get; set; }
        public string? ActionSummary { get; set; }
        public string? AgentName { get; set; }
    }

    public class MultiReferenceAnnotationSpec
    {
        public long? TypeId { get; set; }
        public string? TypeName { get; set; }
        public List<long>? ElementIds { get; set; }
        /// <summary>Dimension line origin in view UV coordinates (mm).</summary>
        public UvPointMm? DimensionLineOriginUvMm { get; set; }
        /// <summary>Dimension line direction in view UV ('horizontal' or 'vertical', default 'horizontal').</summary>
        public string? Direction { get; set; }
        /// <summary>Tag head position in view UV coordinates (mm).</summary>
        public UvPointMm? TagHeadUvMm { get; set; }
    }

    public class TagInfo
    {
        public long TagId { get; set; }
        public string TagKind { get; set; } = "independent";
        public string? TypeName { get; set; }
        public string? TagText { get; set; }
        public List<long> TaggedElementIds { get; set; } = new List<long>();
        public bool HasLeader { get; set; }
        public UvPointMm? HeadUvMm { get; set; }
        public UvBoxMm? BoundsUvMm { get; set; }
    }

    public class TagOverlapInfo
    {
        public long FirstId { get; set; }
        public long SecondId { get; set; }
        public string SecondKind { get; set; } = "tag";
        public double OverlapAreaMm2 { get; set; }
    }

    public class TagOperationItemResult
    {
        public long ElementId { get; set; }
        public long? TagId { get; set; }
        public string? TagText { get; set; }
        public bool Success { get; set; }
        public bool Skipped { get; set; }
        public string? Message { get; set; }
    }

    public class ManageTagsResult : IRevitCommandResult
    {
        public bool Success { get; set; } = true;
        public string Action { get; set; } = string.Empty;
        public long? ViewId { get; set; }
        public string? ViewName { get; set; }
        public int CreatedCount { get; set; }
        public int UpdatedCount { get; set; }
        public int DeletedCount { get; set; }
        public int SkippedCount { get; set; }
        public int StaggeredCount { get; set; }
        public List<long>? CreatedTagIds { get; set; }
        public List<long>? UpdatedTagIds { get; set; }
        public List<long>? DeletedTagIds { get; set; }
        public List<TagInfo>? Tags { get; set; }
        public List<TagOverlapInfo>? Overlaps { get; set; }
        public List<TagOperationItemResult>? Items { get; set; }
        public string? Message { get; set; }
        public string? ErrorMessage { get; set; }
        public List<WarningRecord>? Warnings { get; set; }
    }
}
