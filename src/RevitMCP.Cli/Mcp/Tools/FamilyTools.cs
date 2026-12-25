using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp.Tools
{
    public class InspectFamilyTool : IMcpTool
    {
        public string Name => "inspect_family";

        public string Description =>
            "Read-only structured snapshot of the active family document (.rfa in the Family Editor). " +
            "One call instead of hand-written execute_csharp dump scripts. Sections: 'info' (always), " +
            "'parameters' (data type, instance/reporting, formula, group, shared GUID, current value), " +
            "'types', 'dimensions' (shape, value with units, label parameter, references resolved to " +
            "element/refType and flagged isGeometric), 'ref_planes', 'ref_points' (adaptive/placement/" +
            "shape-handle flags), 'curve_elements' (reference lines with their point ids, arc radius) and " +
            "'forms' (profile count, volume m3). " +
            "Notes: 'isGeometric' is false when a dimension reference is not real geometry (reference point) - " +
            "such a dimension cannot be labelled or turned into a reporting parameter usable in formulas. " +
            "'labelableHeuristic' is a heuristic (single segment, all references geometric), not a guarantee; " +
            "unlabelled dimensions have no 'labelParamName'. Use it before editing a family: it replaces the " +
            "guess-and-dump loop for parameters, adaptive points, reference lines and forms.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new
                {
                    type = "string",
                    description = McpToolSchema.ActionSummaryDescription
                },
                sections = new
                {
                    type = "array",
                    items = new
                    {
                        type = "string",
                        @enum = new[] { "info", "parameters", "types", "dimensions", "ref_planes", "ref_points", "curve_elements", "forms", "lookup_tables", "all" }
                    },
                    description = "Sections to collect. Omit or pass 'all' for every section. 'info' is always included."
                },
                elementIds = new
                {
                    type = "array",
                    items = new { type = "integer" },
                    description = "Optional element id filter applied to every collection section (dimensions, planes, points, curves, forms)."
                },
                limit = new
                {
                    type = "integer",
                    description = "Maximum items per section (default 500, max 5000). Truncated sections are listed in 'truncated'."
                },
                offset = new
                {
                    type = "integer",
                    description = "Items to skip per section for pagination (default 0)."
                },
                includeTypeValues = new
                {
                    type = "boolean",
                    description = "Include parameter values for the current family type (default true)."
                }
            },
            required = new[] { "actionSummary" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<InspectFamilyRequest>(json, context.JsonOptions) ?? new InspectFamilyRequest();
            var result = await client.InspectFamilyAsync(req, cancellationToken).ConfigureAwait(false);
            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions));
        }
    }

    public class FamilyParametersTool : IMcpTool
    {
        public string Name => "family_parameters";

        public string Description =>
            "Batch CRUD for parameters of the active family document (.rfa in the Family Editor). " +
            "Every action takes an 'items' array and runs the whole batch in ONE transaction, so adding, " +
            "renaming or retyping 30 parameters is one call, not 30. " +
            "Actions: 'list' (snapshot, optional 'names' filter), 'add' (name, dataType, instance, group, " +
            "value/values, or shared:{guid|name} from the project shared parameter file), 'update' " +
            "(value for the current type or values:{\"Type name\": value} for several types), 'rename' " +
            "(name -> newName; shared parameters cannot be renamed), 'set_formula' (formula; an empty string " +
            "clears it; validated statically and then by Revit itself), 'remove' (name|id; returns the formulas " +
            "and labelled dimensions that depend on it and blocks unless force=true - Revit drops dependent " +
            "formulas automatically), 'copy' (import every parameter definition from another family in one " +
            "transaction: copy:{from:{path|document}, matchBy:'guid'|'name', include, exclude, includeFormulas}), " +
            "'list_lookup_tables' / 'import_lookup_table' (csvPath, tableName?, overwrite?, createNameParameter?) / 'export_lookup_table' / 'remove_lookup_table' (FamilySizeTableManager CSV lookup tables for size_lookup), " +
            "'flex_test' (flexCases:[{label, values:{...}}] or testAllTypes=true, checkParameters:[...]; tests all cases inside a rolled-back TransactionGroup and reports pass/fail + computed values). " +
            "Values: numbers are converted with 'unit' (mm, cm, m, m2, m3, deg); without 'unit' the number is " +
            "in Revit internal units (feet/radians). Yes/No parameters accept true/false or 1/0. " +
            "Formulas and reporting parameters are read-only for 'update' - use 'set_formula' or change the dimension. " +
            "'set_formula' checks parameter names, function names, arity, operators and dimensions first, then asks " +
            "Revit itself (SetFormula); a Revit rejection is localized to the smallest rejected subexpression when possible. " +
            "Safety: onError='rollback' (default) is all-or-nothing and names the failing item; onError='continue' " +
            "keeps successful items; 'copy' defaults to 'continue' because it is a best-effort port. dryRun=true " +
            "applies everything and always rolls back, returning statuses " +
            "'would_apply' plus 'warnings'; in dry-run mode onError defaults to 'continue' so every item is " +
            "validated (pass onError='rollback' to stop at the first failure). " +
            "dataType accepts the label from inspect_family parameters[].dataType or the raw " +
            "dataTypeId/ParameterType name; call action='list' with includeDataTypes=true to see every value " +
            "accepted by the running Revit version.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                action = new
                {
                    type = "string",
                    @enum = new[] { "list", "add", "remove", "update", "rename", "set_formula", "copy", "list_lookup_tables", "import_lookup_table", "export_lookup_table", "remove_lookup_table", "flex_test" },
                    description = "Operation to run."
                },
                items = new
                {
                    type = "array",
                    description = "Batch items, applied in order in one transaction.",
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            name = new { type = "string", description = "Existing parameter name, or the new name for 'add'." },
                            id = new { type = "integer", description = "Existing parameter id; alternative to 'name' for remove/update/rename." },
                            newName = new { type = "string", description = "'rename' only: the new name." },
                            dataType = new { type = "string", description = "'add' only: data type label, spec TypeId or ParameterType name (e.g. 'Length', 'Text', 'YesNo')." },
                            instance = new { type = "boolean", description = "'add' only: true for an instance parameter, false (default) for a type parameter." },
                            group = new { type = "string", description = "'add' only: parameter group, e.g. 'Data' (default), 'Geometry', 'IdentityData'." },
                            shared = new
                            {
                                type = "object",
                                description = "'add' only: use a definition from the project shared parameter file.",
                                properties = new
                                {
                                    guid = new { type = "string", description = "Shared parameter GUID (preferred)." },
                                    name = new { type = "string", description = "Shared parameter name; defaults to the item name." }
                                }
                            },
                            value = new
                            {
                                description = "Value for the current family type (number, string, boolean). Numbers use 'unit' when given.",
                                type = new[] { "number", "string", "boolean" }
                            },
                            unit = new { type = "string", description = "Unit for numeric values: mm, cm, m, m2, m3, deg. Omit for internal units." },
                            formula = new { type = "string", description = "'set_formula' only: the formula. An empty string clears the formula." },
                            values = new
                            {
                                type = "object",
                                description = "Per-type values: { \"Type name\": value }. Only the named types are changed."
                            },
                            force = new { type = "boolean", description = "'remove' only: remove even when formulas/dimensions depend on the parameter." }
                        }
                    }
                },
                copy = new
                {
                    type = "object",
                    description = "'copy' only: source family and filters. Built-in parameters are always skipped.",
                    properties = new
                    {
                        from = new
                        {
                            type = "object",
                            description = "Source family: an open document or a saved .rfa.",
                            properties = new
                            {
                                path = new { type = "string", description = "Path to a saved .rfa; opened for reading and closed after it is read." },
                                document = new { type = "string", description = "Title (or path) of an already open family document." }
                            }
                        },
                        matchBy = new
                        {
                            type = "string",
                            @enum = new[] { "guid", "name" },
                            description = "How to detect a destination parameter that already exists: guid (default; shared by GUID, regular by name) or name."
                        },
                        include = new
                        {
                            type = "array",
                            items = new { type = "string" },
                            description = "Copy only these names; omitted means everything. Supports * and ? wildcards."
                        },
                        exclude = new
                        {
                            type = "array",
                            items = new { type = "string" },
                            description = "Never copy these names; wins over include. Supports * and ? wildcards."
                        },
                        includeFormulas = new
                        {
                            type = "boolean",
                            description = "Copy formulas too (default true). A formula that cannot be applied leaves the parameter copied with a warning."
                        }
                    }
                },
                names = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "'list' only: return just these parameter names (case-insensitive)."
                },
                includeDataTypes = new
                {
                    type = "boolean",
                    description = "'list' only: include every accepted dataType name for the running Revit version."
                },
                csvPath = new
                {
                    type = "string",
                    description = "For 'import_lookup_table' / 'export_lookup_table': path to the CSV lookup table file."
                },
                tableName = new
                {
                    type = "string",
                    description = "For lookup table actions: table name inside the family (defaults to CSV filename without extension on import)."
                },
                overwrite = new
                {
                    type = "boolean",
                    description = "For 'import_lookup_table': replace existing table with the same name (default true)."
                },
                createNameParameter = new
                {
                    type = "string",
                    description = "For 'import_lookup_table': optional Text parameter name to create/set to the table name (for size_lookup)."
                },
                flexCases = new
                {
                    type = "array",
                    items = new { type = "object" },
                    description = "For 'flex_test': [{ label, values: { \"ParamName\": value } }]. Numeric Length values in mm, Angle in deg. All cases run in a rolled-back TransactionGroup."
                },
                checkParameters = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "For 'flex_test': parameter names whose computed values are read back after regeneration for each case."
                },
                testAllTypes = new
                {
                    type = "boolean",
                    description = "For 'flex_test': when true and flexCases is empty, tests all existing FamilyTypes in the family."
                },
                onError = new
                {
                    type = "string",
                    @enum = new[] { "rollback", "continue" },
                    description = "rollback (default): one failure rolls back the whole batch; continue: keep successful items."
                },
                dryRun = new
                {
                    type = "boolean",
                    description = "Apply the batch, then roll it back. Use to validate formulas, types and units without changing the family."
                },
                transactionName = new
                {
                    type = "string",
                    description = "Undo-stack transaction name in the user's language (e.g. 'Добавление параметров семейства')."
                },
                actionSummary = new
                {
                    type = "string",
                    description = McpToolSchema.ActionSummaryDescription
                }
            },
            required = new[] { "actionSummary", "action" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<FamilyParametersRequest>(json, context.JsonOptions) ?? new FamilyParametersRequest();
            var result = await client.FamilyParametersAsync(req, cancellationToken).ConfigureAwait(false);
            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions));
        }
    }

    public class ManageFamilyGeometryTool : IMcpTool
    {
        public string Name => "manage_family_geometry";

        public string Description =>
            "Create and constrain geometry inside the active Family Editor document (.rfa). All coordinates and lengths are in mm, angles in degrees. " +
            "Actions: 'create_reference_planes' (batch NewReferencePlane + optional symmetricPairs with EQ and labelled overall dimensions), " +
            "'create_sketch' (2D profile/detail/model/symbolic loops with line & bulge arc segments in mm), " +
            "'create_form' ('extrusion', 'sweep' via loaded profileSymbolId/profileFamilyName or profileLoops + pathPointsMm, 'blend', 'revolve'; solid or void + optional material/visibility parameter association), " +
            "'add_constraint' ('linear', 'radial', 'angular', 'eq' dimension with optional labelParameter & lock), " +
            "'align_and_lock' (batch NewAlignment between reference planes and sketch curves or form faces), " +
            "'associate_parameter' (link nested family/form parameters to host family parameters), " +
            "'delete_elements' (delete elements in family by ID).";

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
                    @enum = new[] { "create_reference_planes", "create_sketch", "create_form", "add_constraint", "align_and_lock", "associate_parameter", "delete_elements" },
                    description = "Family geometry action to execute."
                },
                viewId = new { type = "integer", description = "Optional view ID in the family." },
                workPlaneName = new { type = "string", description = "Optional ReferencePlane name to use as SketchPlane." },
                planes = new
                {
                    type = "array",
                    items = new { type = "object" },
                    description = "For 'create_reference_planes': [{ name, bubbleEndMm:{x,y,z}, freeEndMm:{x,y,z}, cutVecMm?, isReference?, pin? }]."
                },
                symmetricPairs = new
                {
                    type = "array",
                    items = new { type = "object" },
                    description = "For 'create_reference_planes': [{ firstPlane, centerPlane, secondPlane, equal?, overallLabelParameter?, lineOffsetMm? }]."
                },
                curveKind = new
                {
                    type = "string",
                    @enum = new[] { "detail", "model", "symbolic" },
                    description = "For 'create_sketch': 'detail' (default, for profiles), 'model', or 'symbolic'."
                },
                loops = new
                {
                    type = "array",
                    items = new { type = "array", items = new { type = "object" } },
                    description = "For 'create_sketch': array of 2D vertex loops [{ x, y, bulge?, midPoint? }] in mm."
                },
                closeLoops = new { type = "boolean", description = "For 'create_sketch': close each loop automatically (default true)." },
                subcategory = new { type = "string", description = "Optional family subcategory name for sketch curves or forms." },
                formKind = new
                {
                    type = "string",
                    @enum = new[] { "extrusion", "sweep", "blend", "revolve" },
                    description = "For 'create_form': form type."
                },
                isSolid = new { type = "boolean", description = "For 'create_form': true for solid (default), false for void." },
                profileLoops = new
                {
                    type = "array",
                    items = new { type = "array", items = new { type = "object" } },
                    description = "For 'create_form': 2D profile vertex loops [{ x, y, bulge?, midPoint? }] in mm."
                },
                topProfileLoops = new
                {
                    type = "array",
                    items = new { type = "array", items = new { type = "object" } },
                    description = "For 'create_form' (blend): top profile 2D loop in mm."
                },
                profileFamilyName = new { type = "string", description = "For 'create_form' (sweep): loaded profile family/type name." },
                profileSymbolId = new { type = "integer", description = "For 'create_form' (sweep): loaded profile FamilySymbol ID." },
                pathPointsMm = new
                {
                    type = "array",
                    items = new { type = "object" },
                    description = "For 'create_form' (sweep): 3D path points [{ x, y, z }] in mm."
                },
                startMm = new { type = "number", description = "For 'create_form' (extrusion/blend): start offset in mm (default 0)." },
                endMm = new { type = "number", description = "For 'create_form' (extrusion/blend): end offset in mm (default 1000)." },
                axisStartMm = new { type = "object", description = "For 'create_form' (revolve): axis start { x, y, z } in mm." },
                axisEndMm = new { type = "object", description = "For 'create_form' (revolve): axis end { x, y, z } in mm." },
                startAngleDeg = new { type = "number", description = "For 'create_form' (revolve): start angle in degrees (default 0)." },
                endAngleDeg = new { type = "number", description = "For 'create_form' (revolve): end angle in degrees (default 360)." },
                materialParameter = new { type = "string", description = "For 'create_form': host family Material parameter name to associate." },
                visibilityParameter = new { type = "string", description = "For 'create_form': host family Yes/No parameter name to associate." },
                constraintKind = new
                {
                    type = "string",
                    @enum = new[] { "linear", "radial", "angular", "eq" },
                    description = "For 'add_constraint': constraint dimension type."
                },
                references = new
                {
                    type = "array",
                    items = new { type = "object" },
                    description = "For 'add_constraint': [{ refPlaneName?, elementId?, refPart?: 'curve'|'center'|'start'|'end'|'face', faceNormal? }]."
                },
                lineOffsetMm = new { type = "number", description = "For 'add_constraint': dimension line offset in mm (default 200)." },
                labelParameter = new { type = "string", description = "For 'add_constraint': family parameter name to bind as FamilyLabel." },
                @lock = new { type = "boolean", description = "For 'add_constraint': lock the created dimension (default false)." },
                alignments = new
                {
                    type = "array",
                    items = new { type = "object" },
                    description = "For 'align_and_lock': [{ viewId?, targetRefPlaneName?, targetElementId?, targetFaceNormal?, sourceElementId, sourceRefPart?, sourceFaceNormal?, lock?: true }]."
                },
                associations = new
                {
                    type = "array",
                    items = new { type = "object" },
                    description = "For 'associate_parameter': [{ elementId, elementParameterName, familyParameterName }]."
                },
                elementIds = new
                {
                    type = "array",
                    items = new { type = "integer" },
                    description = "For 'delete_elements': element IDs to delete in the family."
                }
            },
            required = new[] { "actionSummary", "action" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<ManageFamilyGeometryRequest>(json, context.JsonOptions) ?? new ManageFamilyGeometryRequest();
            var result = await client.ManageFamilyGeometryAsync(req, cancellationToken).ConfigureAwait(false);
            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions), isError: !result.Success);
        }
    }
}
