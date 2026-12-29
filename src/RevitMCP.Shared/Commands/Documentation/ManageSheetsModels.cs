using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Shared.Commands
{
    public class ManageSheetsRequest : IAgentAction
    {
        /// <summary>
        /// 'inspect' | 'create_sheet' | 'place_viewport' | 'place_schedule' |
        /// 'move_viewport' | 'align_viewports' | 'duplicate_view' | 'set_crop' |
        /// 'create_section' | 'create_callout' | 'create_3d_view' | 'set_3d_view'.
        /// </summary>
        public string Action { get; set; } = "inspect";

        // --- Sheet targeting / creation ---
        public long? SheetId { get; set; }
        public string? SheetNumber { get; set; }
        public string? SheetName { get; set; }
        public long? TitleBlockTypeId { get; set; }
        public string? TitleBlockName { get; set; }

        // --- View / Viewport / Schedule ---
        public long? ViewId { get; set; }
        public long? ViewportId { get; set; }
        public List<long>? ViewportIds { get; set; }
        public long? ViewportTypeId { get; set; }
        public string? ViewportTypeName { get; set; }
        public long? ScheduleId { get; set; }
        public string? ScheduleName { get; set; }

        /// <summary>Position on sheet in mm from bottom-left of sheet (or titleblock origin).</summary>
        public UvPointMm? PositionMm { get; set; }

        /// <summary>Auto-layout mode for 'place_viewport': 'center' or 'next_free'.</summary>
        public string? AutoLayout { get; set; }

        /// <summary>
        /// Optional usable work area on the sheet in mm (defined by the agent to exclude titleblock stamps/headers).
        /// When omitted, the full TitleBlockOutlineMm is used with zero hardcoded margins.
        /// </summary>
        public UvBoxMm? WorkAreaMm { get; set; }

        /// <summary>Optional batch viewport placements for 'place_viewport' or 'create_sheet' (executed in one transaction).</summary>
        public List<ViewportPlacementSpec>? Viewports { get; set; }

        /// <summary>Optional batch viewport moves for 'move_viewport' (executed in one transaction).</summary>
        public List<ViewportMoveSpec>? Moves { get; set; }

        /// <summary>Alignment axis for 'align_viewports': 'left' | 'right' | 'top' | 'bottom' | 'center_x' | 'center_y'.</summary>
        public string? AlignMode { get; set; }

        // --- Duplicate view / template ---
        /// <summary>'duplicate' (default) | 'with_detailing' | 'as_dependent'.</summary>
        public string? DuplicateOption { get; set; }
        public string? NewViewName { get; set; }
        public long? ViewTemplateId { get; set; }
        public string? ViewTemplateName { get; set; }

        // --- CropBox ---
        public bool? CropBoxActive { get; set; }
        public bool? CropBoxVisible { get; set; }
        public UvPointMm? CropMinMm { get; set; }
        public UvPointMm? CropMaxMm { get; set; }
        /// <summary>Optional element IDs to frame for 'set_crop' or 'create_callout'.</summary>
        public List<long>? ElementIds { get; set; }
        /// <summary>Margin around framed elements in mm (default 1000).</summary>
        public double MarginMm { get; set; } = 1000.0;

        // --- Section / Callout ---
        public TransformPoint3D? StartMm { get; set; }
        public TransformPoint3D? EndMm { get; set; }
        /// <summary>Section view depth (far clip offset) in mm (default 3000).</summary>
        public double DepthMm { get; set; } = 3000.0;
        /// <summary>Optional bottom elevation of section box in mm.</summary>
        public double? MinZMm { get; set; }
        /// <summary>Optional top elevation of section box in mm.</summary>
        public double? MaxZMm { get; set; }
        /// <summary>Flip section viewing direction (default false).</summary>
        public bool FlipDirection { get; set; }
        /// <summary>Use Detail view family type instead of Section for 'create_section' (default false).</summary>
        public bool AsDetail { get; set; }
        public long? ViewFamilyTypeId { get; set; }
        public string? ViewFamilyTypeName { get; set; }

        // --- 3D view ('create_3d_view' / 'set_3d_view') ---
        /// <summary>Create perspective 3D view instead of isometric (default false).</summary>
        public bool IsPerspective { get; set; }
        /// <summary>Lock or unlock 3D view orientation (locking is required in Revit before placing tags on a 3D view).</summary>
        public bool? LockOrientation { get; set; }
        /// <summary>Explicit confirmation to unlock a locked 3D view that already has tags (Revit deletes all 3D tags on unlock; default false).</summary>
        public bool AllowUnlockWithTags { get; set; }
        /// <summary>Enable or disable SectionBox on 3D view.</summary>
        public bool? SectionBoxActive { get; set; }
        /// <summary>Explicit 3D SectionBox min corner in mm (model coordinates).</summary>
        public TransformPoint3D? SectionBoxMinMm { get; set; }
        /// <summary>Explicit 3D SectionBox max corner in mm (model coordinates).</summary>
        public TransformPoint3D? SectionBoxMaxMm { get; set; }
        /// <summary>Camera preset: 'iso_ne' | 'iso_nw' | 'iso_se' | 'iso_sw' | 'front' | 'back' | 'left' | 'right' | 'top'.</summary>
        public string? CameraPreset { get; set; }
        /// <summary>Custom camera eye position in mm (model coordinates).</summary>
        public TransformPoint3D? EyeMm { get; set; }
        /// <summary>Custom camera target position in mm (model coordinates).</summary>
        public TransformPoint3D? TargetMm { get; set; }
        /// <summary>Optional camera up vector (normalized automatically and orthogonalized against forward).</summary>
        public TransformPoint3D? UpDirection { get; set; }
        /// <summary>Optional horizontal work plane (SketchPlane) elevation in mm for placing 3D dimensions.</summary>
        public double? WorkPlaneElevationMm { get; set; }

        public string? TransactionName { get; set; }
        public string? ActionSummary { get; set; }
        public string? AgentName { get; set; }
    }

    public class ViewportPlacementSpec
    {
        public long ViewId { get; set; }
        public UvPointMm? PositionMm { get; set; }
        public string? AutoLayout { get; set; }
        public UvBoxMm? WorkAreaMm { get; set; }
        public long? ViewportTypeId { get; set; }
        public string? ViewportTypeName { get; set; }
    }

    public class ViewportMoveSpec
    {
        public long ViewportId { get; set; }
        public UvPointMm PositionMm { get; set; } = new UvPointMm();
    }

    public class SheetViewportInfo
    {
        public long ViewportId { get; set; }
        public long ViewId { get; set; }
        public string? ViewName { get; set; }
        public string? DetailNumber { get; set; }
        public UvPointMm? CenterMm { get; set; }
        public UvBoxMm? OutlineMm { get; set; }
    }

    public class SheetScheduleInfo
    {
        public long ScheduleInstanceId { get; set; }
        public long ScheduleId { get; set; }
        public string? ScheduleName { get; set; }
        public UvBoxMm? OutlineMm { get; set; }
    }

    public class Box3DMm
    {
        public TransformPoint3D MinMm { get; set; } = new TransformPoint3D();
        public TransformPoint3D MaxMm { get; set; } = new TransformPoint3D();
        public double SizeXMm { get; set; }
        public double SizeYMm { get; set; }
        public double SizeZMm { get; set; }
    }

    public class ManageSheetsResult : IRevitCommandResult
    {
        public bool Success { get; set; } = true;
        public string Action { get; set; } = string.Empty;
        public long? SheetId { get; set; }
        public string? SheetNumber { get; set; }
        public string? SheetName { get; set; }
        public long? ViewId { get; set; }
        public string? ViewName { get; set; }
        public long? ViewportId { get; set; }
        public long? ScheduleInstanceId { get; set; }
        public UvBoxMm? TitleBlockOutlineMm { get; set; }
        public UvBoxMm? CropBoxMm { get; set; }
        public Box3DMm? SectionBoxMm { get; set; }
        public bool? IsLocked { get; set; }
        public bool? IsPerspective { get; set; }
        public List<SheetViewportInfo>? Viewports { get; set; }
        public List<SheetScheduleInfo>? Schedules { get; set; }
        public List<long>? AffectedElementIds { get; set; }
        public List<string>? LayoutWarnings { get; set; }
        public string? Message { get; set; }
        public string? ErrorMessage { get; set; }
        public List<WarningRecord>? Warnings { get; set; }
    }
}
