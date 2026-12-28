using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp.Tools
{
    public class ManageTagsTool : IMcpTool
    {
        public string Name => "manage_tags";
        public string Description =>
            "Inspect, create, move, stagger, or delete tags on a Revit view: IndependentTag (by category, by material, or multi-leader in Revit 2022+), RoomTag/SpaceTag/AreaTag, and MultiReferenceAnnotation (rebar comb). Supports skipAlreadyTagged, overlap detection against tags & dimensions, and autoStagger.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new { type = "string", description = McpToolSchema.ActionSummaryDescription },
                transactionName = new { type = "string", description = "Short human-readable transaction name for Revit Undo." },
                action = new
                {
                    type = "string",
                    description = "'inspect', 'tag_elements', 'create_multi_reference', 'move', or 'delete'.",
                    @enum = new[] { "inspect", "tag_elements", "create_multi_reference", "move", "delete" }
                },
                viewId = new { type = "integer", description = "Target view ID (omit for active view)." },
                elementIds = new { type = "array", items = new { type = "integer" }, description = "Element IDs to tag." },
                linkInstanceId = new { type = "integer", description = "Optional RevitLinkInstance ID when tagging linked elements." },
                tagMode = new
                {
                    type = "string",
                    description = "'by_category' (default), 'by_material', or 'multi_leader' (Revit 2022+). Room/Space/Area automatically use RoomTag/SpaceTag/AreaTag.",
                    @enum = new[] { "by_category", "by_material", "multi_leader" }
                },
                tagTypeId = new { type = "integer", description = "Optional tag FamilySymbol ID." },
                tagTypeName = new { type = "string", description = "Optional tag family or type name (fuzzy match)." },
                orientation = new { type = "string", description = "'horizontal' (default), 'vertical', or 'model'.", @enum = new[] { "horizontal", "vertical", "model" } },
                hasLeader = new { type = "boolean", description = "Add leader line (default false)." },
                leaderStyle = new { type = "string", description = "Leader geometry when hasLeader=true: 'shelf' (default — clean angled leg + strictly horizontal shelf to tag), 'straight' (single straight line without kink), or 'default' (Revit default).", @enum = new[] { "shelf", "straight", "default" } },
                leaderShelfMm = new { type = "number", description = "Horizontal shelf length in paper-space mm for leaderStyle='shelf' (default 6.0 mm on sheet)." },
                leaderEndCondition = new { type = "string", description = "Optional leader end condition: 'attached' or 'free'.", @enum = new[] { "attached", "free" } },
                offsetUvMm = new { type = "object", description = "{ du, dv } offset of tag head in view UV mm." },
                headPositionUvMm = new { type = "object", description = "{ u, v } explicit tag head position in view UV mm." },
                leaderElbowUvMm = new { type = "object", description = "{ u, v } leader elbow position in view UV mm." },
                skipAlreadyTagged = new { type = "boolean", description = "Skip elements already tagged on the view (default true)." },
                autoStagger = new { type = "boolean", description = "Automatically stagger overlapping tags (default false)." },
                staggerStepMm = new { type = "number", description = "Stagger step in model mm (default auto from view scale)." },
                tagIds = new { type = "array", items = new { type = "integer" }, description = "Existing tag IDs for 'move' or 'delete'." },
                multiReference = new { type = "object", description = "Spec for 'create_multi_reference': { typeId?, typeName?, elementIds, dimensionLineOriginUvMm?, direction?: 'horizontal'|'vertical', tagHeadUvMm? }." }
            },
            required = new[] { "actionSummary", "action" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<ManageTagsRequest>(json, context.JsonOptions) ?? new ManageTagsRequest();
            var result = await client.ManageTagsAsync(req, cancellationToken).ConfigureAwait(false);
            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions), isError: !result.Success);
        }
    }

    public class ManageAnnotationsTool : IMcpTool
    {
        public string Name => "manage_annotations";
        public string Description =>
            "Inspect, create, or delete 2D annotations on a view or sheet: FilledRegion / MaskingRegion (by ordered vertex arrays outerLoop + innerLoops in mm, with optional arcs via DXF bulge or midPoint, guaranteed contiguous closed CurveLoop on the view plane), TextNote (with optional leaders), 2D GenericAnnotation / DetailComponent symbols, and RevisionCloud.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new { type = "string", description = McpToolSchema.ActionSummaryDescription },
                transactionName = new { type = "string", description = "Short human-readable transaction name for Revit Undo." },
                action = new
                {
                    type = "string",
                    description = "'inspect', 'create_filled_region', 'create_text_note', 'place_symbol', 'create_revision_cloud', or 'delete'.",
                    @enum = new[] { "inspect", "create_filled_region", "create_text_note", "place_symbol", "create_revision_cloud", "delete" }
                },
                viewId = new { type = "integer", description = "Target view or sheet ID (omit for active view)." },
                coordMode = new
                {
                    type = "string",
                    description = "'world' (project X,Y mm projected onto view plane; default for plans) or 'view_uv' (U/V mm on view plane; default for sections/elevations/drafting/sheets).",
                    @enum = new[] { "world", "view_uv" }
                },
                outerLoop = new
                {
                    type = "array",
                    description = "Ordered vertices [{ x, y, bulge?, midPoint?: { u, v } }] in mm for closed outer contour (FilledRegion/MaskingRegion/RevisionCloud). Adjacent vertices are chained directly with zero gap; create_revision_cloud automatically normalizes orientation to CW so arcs puff outward.",
                    items = new { type = "object" }
                },
                innerLoops = new
                {
                    type = "array",
                    description = "Optional inner cutout loops (holes) in the same vertex array format.",
                    items = new { type = "array", items = new { type = "object" } }
                },
                isMasking = new { type = "boolean", description = "Prefer a masking FilledRegionType (default false)." },
                lineStyleName = new { type = "string", description = "Optional boundary line style name (e.g. '<Invisible lines>', '<Невидимые линии>')." },
                typeId = new { type = "integer", description = "Optional type ID (FilledRegionType, TextNoteType, or FamilySymbol)." },
                typeName = new { type = "string", description = "Optional type name (fuzzy match)." },
                familyName = new { type = "string", description = "Optional family name for 'place_symbol'." },
                text = new { type = "string", description = "Text content for 'create_text_note'." },
                positionMm = new { type = "object", description = "{ u, v } insertion point in mm for 'create_text_note' or 'place_symbol'." },
                widthMm = new { type = "number", description = "Optional text box width in paper-space mm (typically 20-250 mm; omit for auto-width without wrapping)." },
                horizontalAlignment = new { type = "string", description = "'left' (default), 'center', or 'right'.", @enum = new[] { "left", "center", "right" } },
                leaders = new { type = "array", items = new { type = "object" }, description = "Optional TextNote leaders: [{ endMm: { u, v }, elbowMm?: { u, v }, side?: 'left'|'right' }]." },
                rotationDeg = new { type = "number", description = "Rotation angle in degrees for 'place_symbol' (default 0)." },
                revisionId = new { type = "integer", description = "Optional Revision ID for 'create_revision_cloud' (defaults to latest unissued revision)." },
                comments = new { type = "string", description = "Optional Comments parameter for 'create_revision_cloud'." },
                mark = new { type = "string", description = "Optional Mark parameter for 'create_revision_cloud'." },
                elementIds = new { type = "array", items = new { type = "integer" }, description = "Annotation element IDs for 'delete'." }
            },
            required = new[] { "actionSummary", "action" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<ManageAnnotationsRequest>(json, context.JsonOptions) ?? new ManageAnnotationsRequest();
            var result = await client.ManageAnnotationsAsync(req, cancellationToken).ConfigureAwait(false);
            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions), isError: !result.Success);
        }
    }

    public class ManageSheetsTool : IMcpTool
    {
        public string Name => "manage_sheets";
        public string Description =>
            "Create and compose Revit sheets and views: create_sheet, place_viewport, place_schedule, move_viewport, align_viewports, duplicate_view, set_crop, create_section, create_callout, create_3d_view, set_3d_view, inspect. " +
            "BATCH & 3D TIPS: pass viewports[] directly to create_sheet/place_viewport for 1-call layout with workAreaMm & next_free; pass cropMinMm/cropMaxMm (or elementIds) to duplicate_view for 1-call duplicate+crop; pass moves[] to move_viewport; use create_3d_view/set_3d_view with sectionBox (elementIds+marginMm or min/max), cameraPreset ('iso_ne'|'iso_nw'|'iso_se'|'iso_sw'|'front'|'back'|'left'|'right'|'top') or eyeMm/targetMm, and lockOrientation=true (required before placing tags on 3D views).";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new { type = "string", description = McpToolSchema.ActionSummaryDescription },
                transactionName = new { type = "string", description = "Short human-readable transaction name for Revit Undo." },
                action = new
                {
                    type = "string",
                    description = "'inspect', 'create_sheet', 'place_viewport', 'place_schedule', 'move_viewport', 'align_viewports', 'duplicate_view', 'set_crop', 'create_section', 'create_callout', 'create_3d_view', or 'set_3d_view'.",
                    @enum = new[] { "inspect", "create_sheet", "place_viewport", "place_schedule", "move_viewport", "align_viewports", "duplicate_view", "set_crop", "create_section", "create_callout", "create_3d_view", "set_3d_view" }
                },
                sheetId = new { type = "integer", description = "Target sheet ID." },
                sheetNumber = new { type = "string", description = "Sheet number (for creation or lookup)." },
                sheetName = new { type = "string", description = "Sheet name (for 'create_sheet')." },
                titleBlockTypeId = new { type = "integer", description = "Optional TitleBlock FamilySymbol ID." },
                titleBlockName = new { type = "string", description = "Optional TitleBlock family/type name (fuzzy match)." },
                viewId = new { type = "integer", description = "Target or parent view ID." },
                viewportId = new { type = "integer", description = "Viewport ID for 'move_viewport'." },
                viewportIds = new { type = "array", items = new { type = "integer" }, description = "Viewport IDs for 'align_viewports' (first is anchor)." },
                viewportTypeId = new { type = "integer", description = "Optional Viewport type ID." },
                viewportTypeName = new { type = "string", description = "Optional Viewport type name." },
                scheduleId = new { type = "integer", description = "ViewSchedule ID for 'place_schedule'." },
                scheduleName = new { type = "string", description = "ViewSchedule name (fuzzy match)." },
                positionMm = new { type = "object", description = "{ u, v } sheet position in mm." },
                autoLayout = new { type = "string", description = "'center' or 'next_free' for 'place_viewport' when positionMm is omitted.", @enum = new[] { "center", "next_free" } },
                workAreaMm = new { type = "object", description = "Optional usable work area on sheet { minU, minV, maxU, maxV } in mm defined by the agent (e.g. excluding titleblock stamps/headers). When omitted, full TitleBlockOutlineMm is used." },
                viewports = new { type = "array", items = new { type = "object" }, description = "Optional batch viewport placements for 'place_viewport' or 'create_sheet' in one transaction: [{ viewId, positionMm?, autoLayout?, workAreaMm?, viewportTypeId?, viewportTypeName? }]." },
                moves = new { type = "array", items = new { type = "object" }, description = "Optional batch viewport moves for 'move_viewport' in one transaction: [{ viewportId, positionMm: { u, v } }]." },
                alignMode = new { type = "string", description = "'left', 'right', 'top', 'bottom', 'center_x', or 'center_y'.", @enum = new[] { "left", "right", "top", "bottom", "center_x", "center_y" } },
                duplicateOption = new { type = "string", description = "'duplicate', 'with_detailing', or 'as_dependent'.", @enum = new[] { "duplicate", "with_detailing", "as_dependent" } },
                newViewName = new { type = "string", description = "Name for duplicated/created view." },
                viewTemplateId = new { type = "integer", description = "Optional ViewTemplate ID." },
                viewTemplateName = new { type = "string", description = "Optional ViewTemplate name (fuzzy match)." },
                cropBoxActive = new { type = "boolean", description = "Enable/disable CropBox." },
                cropBoxVisible = new { type = "boolean", description = "Show/hide CropBox boundary." },
                cropMinMm = new { type = "object", description = "{ u, v } crop/callout min corner in mm." },
                cropMaxMm = new { type = "object", description = "{ u, v } crop/callout max corner in mm." },
                elementIds = new { type = "array", items = new { type = "integer" }, description = "Element IDs to frame for 'set_crop' or 'create_callout'." },
                marginMm = new { type = "number", description = "Margin around framed elements in mm (default 1000)." },
                startMm = new { type = "object", description = "{ x, y, z } section line start in mm." },
                endMm = new { type = "object", description = "{ x, y, z } section line end in mm." },
                depthMm = new { type = "number", description = "Section view depth in mm (default 3000)." },
                minZMm = new { type = "number", description = "Optional section bottom elevation in mm." },
                maxZMm = new { type = "number", description = "Optional section top elevation in mm." },
                flipDirection = new { type = "boolean", description = "Flip section viewing direction (default false)." },
                asDetail = new { type = "boolean", description = "Create Detail view instead of Section for 'create_section' (default false)." },
                viewFamilyTypeId = new { type = "integer", description = "Optional ViewFamilyType ID." },
                viewFamilyTypeName = new { type = "string", description = "Optional ViewFamilyType name." },
                isPerspective = new { type = "boolean", description = "Create perspective 3D view instead of isometric for 'create_3d_view' (default false)." },
                lockOrientation = new { type = "boolean", description = "Lock (true) or unlock (false) 3D view orientation. Required (true) in Revit before placing tags on a 3D view. Note: unlocking deletes existing 3D tags." },
                allowUnlockWithTags = new { type = "boolean", description = "Explicitly allow unlocking a locked 3D view that already contains tags (default false; Revit deletes all 3D tags on unlock). Omit camera fields to update only sectionBox or workPlaneElevationMm without unlocking." },
                sectionBoxActive = new { type = "boolean", description = "Enable or disable 3D SectionBox (can be updated without passing camera fields or unlocking)." },
                sectionBoxMinMm = new { type = "object", description = "{ x, y, z } 3D SectionBox min corner in mm." },
                sectionBoxMaxMm = new { type = "object", description = "{ x, y, z } 3D SectionBox max corner in mm." },
                cameraPreset = new { type = "string", description = "3D camera preset: 'iso_ne', 'iso_nw', 'iso_se', 'iso_sw', 'front', 'back', 'left', 'right', or 'top'.", @enum = new[] { "iso_ne", "iso_nw", "iso_se", "iso_sw", "front", "back", "left", "right", "top" } },
                eyeMm = new { type = "object", description = "{ x, y, z } custom 3D camera eye position in mm." },
                targetMm = new { type = "object", description = "{ x, y, z } custom 3D camera target position in mm." },
                upDirection = new { type = "object", description = "Optional { x, y, z } 3D camera up vector (auto-orthogonalized against forward)." },
                workPlaneElevationMm = new { type = "number", description = "Optional horizontal SketchPlane elevation Z in mm for 3D view dimensions (can be updated on a locked 3D view without passing camera fields or unlocking)." }
            },
            required = new[] { "actionSummary", "action" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<ManageSheetsRequest>(json, context.JsonOptions) ?? new ManageSheetsRequest();
            var result = await client.ManageSheetsAsync(req, cancellationToken).ConfigureAwait(false);
            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions), isError: !result.Success);
        }
    }
}
