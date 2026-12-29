using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp.Tools
{
    public class InspectSchemaTool : RevitProxyToolBase<InspectSchemaRequest, InspectSchemaResult>
    {
        public override string Name => "inspect_schema";
        public override string Description => "Inspect project categories, family types, and parameter definitions without modifying the model.";
        public override object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new
                {
                    type = "string",
                    description = McpToolSchema.ActionSummaryDescription
                },
                category = new
                {
                    type = "string",
                    description = "Category name or BuiltInCategory (e.g. 'Walls', 'OST_Walls'). If omitted, lists active model categories."
                },
                family = new
                {
                    type = "string",
                    description = "Optional family name to filter types by."
                },
                includeParameters = new
                {
                    type = "boolean",
                    description = "Whether to inspect parameter definitions on types (default false)."
                },
                sections = new
                {
                    type = "array",
                    items = new
                    {
                        type = "string",
                        @enum = new[] { "categories", "project_info", "units", "coordinates", "grids_levels", "worksets", "links_imports", "shared_params", "warnings", "rooms", "all" }
                    },
                    description = "Optional list of schema sections to collect: 'categories' (default), 'project_info', 'units', 'coordinates', 'grids_levels', 'worksets', 'links_imports', 'shared_params', 'warnings', 'rooms'. Use 'all' for every section."
                }
            },
            required = new[] { "actionSummary" }
        };
    }

    public class QueryElementsTool : RevitProxyToolBase<QueryElementsRequest, QueryElementsResult>
    {
        public override string Name => "query_elements";
        public override string Description => "Query elements in active Revit document with category, level, spatial bounding box (mm), and parameter filters with pagination.";
        public override object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new
                {
                    type = "string",
                    description = McpToolSchema.ActionSummaryDescription
                },
                category = new
                {
                    type = "string",
                    description = "Category name (e.g. 'Walls', 'OST_Walls')."
                },
                level = new
                {
                    type = "string",
                    description = "Level name or Level ID."
                },
                boundingBox = new
                {
                    type = "object",
                    description = "Axis-aligned bounding box in millimeters, in PROJECT (world) coordinates (origin at the project base point, same frame as create_elements/transform_elements and inspect_element_geometry): { 'min': [x, y, z], 'max': [x, y, z] }. Selects elements whose bounding box intersects this box."
                },
                parameters = new
                {
                    type = "array",
                    description = "Parameter filters: array of { 'name': '...', 'operator': 'Equals|Contains|StartsWith|GreaterThan|LessThan', 'value': '...' }."
                },
                limit = new
                {
                    type = "integer",
                    description = "Maximum number of elements to return (default 50, max 2000 when includeParameters=false, max 500 when includeParameters=true)."
                },
                offset = new
                {
                    type = "integer",
                    description = "Offset for pagination (default 0)."
                },
                fields = new
                {
                    type = "array",
                    items = new
                    {
                        type = "string",
                        @enum = new[] { "boundingbox" }
                    },
                    description = "Optional extra fields to include. The only recognized token is 'boundingbox' (adds the element's mm bounding box in project coordinates). Identity fields (id, category, typeName, familyName, level) are always returned; parameters are controlled separately by includeParameters / parameterNames, not by this list. Omit or pass [] for the default (no bounding box)."
                },
                mode = new
                {
                    type = "string",
                    description = "'elements' (default, return element list) or 'summary' (no element list, only aggregations/grouping/parameter audit).",
                    @enum = new[] { "elements", "summary" }
                },
                groupBy = new
                {
                    type = "array",
                    items = new
                    {
                        type = "string",
                        @enum = new[] { "category", "level", "workset", "family", "type" }
                    },
                    description = "Optional grouping dimensions for exact per-group counts (without 200-element trimming): 'category', 'level', 'workset', 'family', 'type'."
                },
                includeParameters = new
                {
                    type = "boolean",
                    description = "Whether to serialize the full parameter dictionary of each element (default true). Set false to keep responses small."
                },
                parameterNames = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "Optional list of parameter names to return (instead of the full dictionary)."
                },
                includeTypeParameters = new
                {
                    type = "boolean",
                    description = "Whether parameter filters and fill-rate checks also look at element type parameters (default false)."
                },
                parameterAudit = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "List of parameter names to compute fill rate for (e.g. ['ADSK_Marka', 'ADSK_Position'])."
                },
                resolveLevelFallback = new
                {
                    type = "boolean",
                    description = "Whether to resolve element level via fallback built-in parameters when LevelId is invalid (default true)."
                },
                checkLevelQuality = new
                {
                    type = "boolean",
                    description = "Whether to report elements missing a level and multi-level walls/columns (default false)."
                }
            },
            required = new[] { "actionSummary" }
        };
    }
}
