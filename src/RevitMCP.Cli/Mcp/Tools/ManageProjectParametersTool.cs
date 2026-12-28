using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp.Tools
{
    public class ManageProjectParametersTool : IMcpTool
    {
        public string Name => "manage_project_parameters";
        public string Description =>
            "Inspect and manage Revit project parameter bindings and read the Shared Parameters File (FOP / SharedParametersFilename) across Revit 2019-2027. " +
            "Actions: 'inspect_bindings' (list Document.ParameterBindings with IsShared/GUID via SharedParameterElement, bindingKind, parameterGroup, categories, plus optional unboundShared and bindableCategories), " +
            "'inspect_shared_file' (read-only inspection of SharedParametersFilename or an explicit sharedParametersFile without modifying it), " +
            "'bind' (bind one or batch items[] shared parameters from unbound project SharedParameterElement or FOP into InstanceBinding/TypeBinding; idempotent mergeCategories=true by default), " +
            "'update_binding' (add/remove/set categories, change parameterGroup or variesAcrossGroups on existing bindings without needing FOP; Instance <-> Type change is forbidden to prevent data loss), " +
            "'remove_binding' (delete a binding; requires confirmDelete: true). " +
            "NEVER creates or modifies the Shared Parameters .txt file.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new { type = "string", description = McpToolSchema.ActionSummaryDescription },
                agentName = new { type = "string", description = "Optional name of the calling agent." },
                transactionName = new { type = "string", description = "Optional Revit Undo transaction name." },
                action = new
                {
                    type = "string",
                    description = "Operation: 'inspect_bindings', 'inspect_shared_file', 'bind', 'update_binding', or 'remove_binding'.",
                    @enum = new[] { "inspect_bindings", "inspect_shared_file", "bind", "update_binding", "remove_binding" }
                },
                sharedParametersFile = new { type = "string", description = "Optional path to a Shared Parameters .txt file (strictly read-only; original Application.SharedParametersFilename is restored automatically)." },
                nameFilter = new { type = "string", description = "Substring or wildcard ('ADSK_*') filter for inspect_bindings / inspect_shared_file." },
                groupFilter = new { type = "string", description = "FOP group name substring/wildcard filter for inspect_shared_file." },
                guid = new { type = "string", description = "Exact Shared Parameter GUID (filter or target for bind/update_binding/remove_binding)." },
                category = new { type = "string", description = "Filter inspect_bindings by category (BuiltInCategory, localized name, or numeric ID)." },
                sharedOnly = new { type = "boolean", description = "For inspect_bindings: return only shared parameters (default false)." },
                includeUnboundShared = new { type = "boolean", description = "For inspect_bindings: also return SharedParameterElements already in the project that are not yet bound (default false)." },
                includeBindableCategories = new { type = "boolean", description = "For inspect_bindings: also return all document categories with AllowsBoundParameters=true (default false)." },
                limit = new { type = "integer", description = "Max items returned for inspect actions (default 200, max 1000)." },
                name = new { type = "string", description = "Target parameter name for single-item bind / update_binding / remove_binding." },
                groupName = new { type = "string", description = "Optional FOP group name to disambiguate duplicate names during 'bind'." },
                bindingKind = new { type = "string", description = "For 'bind': 'instance' or 'type'. (Changing bindingKind on existing bindings in 'update_binding' is forbidden.)", @enum = new[] { "instance", "type" } },
                categories = new { type = "array", items = new { type = "string" }, description = "For 'bind': categories (e.g. ['OST_Walls', 'Перекрытия', '-2000011'] or ['all_model'])." },
                addCategories = new { type = "array", items = new { type = "string" }, description = "For 'update_binding': categories to add." },
                removeCategories = new { type = "array", items = new { type = "string" }, description = "For 'update_binding': categories to remove." },
                setCategories = new { type = "array", items = new { type = "string" }, description = "For 'update_binding': replace the entire CategorySet with these categories." },
                parameterGroup = new { type = "string", description = "Parameter group (e.g. 'Data', 'IdentityData', 'Text', 'Constraints', 'PG_DATA', or ForgeTypeId). Automatically mapped across Revit 2019-2027." },
                variesAcrossGroups = new { type = "boolean", description = "Allow value to vary by group instance (InstanceBinding only)." },
                mergeCategories = new { type = "boolean", description = "For 'bind': if already bound with the same bindingKind, merge missing categories via ReInsert (default true)." },
                confirmDelete = new { type = "boolean", description = "Required true for 'remove_binding' because removing a binding permanently deletes stored parameter values." },
                items = new
                {
                    type = "array",
                    items = new { type = "object" },
                    description = "Batch items for 'bind' or 'update_binding' executed in ONE transaction: [{ name?, guid?, groupName?, bindingKind?, categories?, addCategories?, removeCategories?, setCategories?, parameterGroup?, variesAcrossGroups?, mergeCategories? }]."
                }
            },
            required = new[] { "actionSummary", "action" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<ManageProjectParametersRequest>(json, context.JsonOptions) ?? new ManageProjectParametersRequest();
            var result = await client.ManageProjectParametersAsync(req, cancellationToken).ConfigureAwait(false);
            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions), isError: !result.Success);
        }
    }
}
