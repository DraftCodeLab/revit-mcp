using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Cli.Mcp.Tools
{
    public class DescribeToolTool : IMcpTool
    {
        public const int MaxToolsPerCall = 5;

        public static readonly IReadOnlyDictionary<string, string[]> ToolGroups =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["family"] = new[] { "inspect_family", "family_parameters", "manage_family_geometry" },
                ["documentation"] = new[] { "manage_sheets", "manage_dimensions", "manage_tags", "manage_annotations", "visual_override" },
                ["modeling"] = new[] { "create_elements", "transform_elements", "manage_parameters", "check_intersections", "inspect_element_geometry" },
                ["schema"] = new[] { "inspect_schema", "query_elements", "manage_selection", "manage_project_parameters" },
                ["export"] = new[] { "export_model", "export_schedule", "export_view_dxf" }
            };

        private readonly McpToolRegistry _registry;

        public DescribeToolTool(McpToolRegistry registry)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        }

        public string Name => "describe_tool";
        public bool RequiresRevitInstance => false;
        public string Description =>
            "Return the description, full input schema, and C# 'Tools' facade hint (csharpFacade) of up to 5 Revit MCP tools per call (never truncated). " +
            "Pass 'group' to open a whole tool folder at once: " +
            "'family' (inspect_family, family_parameters, manage_family_geometry), " +
            "'documentation' (manage_sheets, manage_dimensions, manage_tags, manage_annotations, visual_override), " +
            "'modeling' (create_elements, transform_elements, manage_parameters, check_intersections, inspect_element_geometry), " +
            "'schema' (inspect_schema, query_elements, manage_selection, manage_project_parameters), " +
            "'export' (export_model, export_schedule, export_view_dxf). " +
            "Or pass 'name' / 'names'. Always inspect the relevant folder before writing raw Revit API in execute_csharp.";
        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                group = new
                {
                    type = "string",
                    description = "Tool folder to open at once (recommended): 'family', 'documentation', 'modeling', 'schema', or 'export'.",
                    @enum = new[] { "family", "documentation", "modeling", "schema", "export" }
                },
                name = new
                {
                    type = "string",
                    description = "Single tool name, e.g. 'family_parameters'."
                },
                names = new
                {
                    type = "array",
                    items = new { type = "string" },
                    maxItems = MaxToolsPerCall,
                    description = "Up to 5 tool names at once, e.g. ['inspect_family', 'family_parameters']. Split larger lookups into multiple calls."
                },
                includeRequestShape = new
                {
                    type = "boolean",
                    description = "Optional: include reflected C# request DTO shape (requestShape) in csharpFacade (default false — all request fields are already in inputSchema)."
                }
            }
        };

        public Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var requested = new List<string>();
            string? groupArg = arguments?["group"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(groupArg))
            {
                string gKey = groupArg!.Trim();
                if (!ToolGroups.TryGetValue(gKey, out string[]? groupTools))
                {
                    return Task.FromResult(context.FormatMcpErrorResult(
                        idValue,
                        $"Unknown group '{gKey}'. Supported groups: {string.Join(", ", ToolGroups.Keys)}."));
                }

                context.MarkGroupDescribed(gKey);
                requested.AddRange(groupTools);
            }

            string? single = arguments?["name"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(single))
            {
                requested.Add(single.Trim());
            }

            if (arguments?["names"] is JsonArray names)
            {
                foreach (JsonNode? node in names)
                {
                    string? value = node?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        requested.Add(value.Trim());
                    }
                }
            }

            if (requested.Count == 0)
            {
                return Task.FromResult(context.FormatMcpErrorResult(
                    idValue,
                    "Provide 'group' ('family'|'documentation'|'modeling'|'schema'), 'name', or 'names' with at least one tool name."));
            }

            var distinctRequested = requested.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (distinctRequested.Count > MaxToolsPerCall)
            {
                return Task.FromResult(context.FormatMcpErrorResult(
                    idValue,
                    $"describe_tool accepts at most {MaxToolsPerCall} tools per call (requested {distinctRequested.Count}). Split into smaller batches of up to {MaxToolsPerCall} tools."));
            }

            bool includeRequestShape = arguments?["includeRequestShape"]?.GetValue<bool>() ?? false;

            var tools = new JsonArray();
            var unknown = new List<string>();

            foreach (string name in distinctRequested)
            {
                JsonObject? schema = _registry.GetToolSchema(name);
                if (schema == null)
                {
                    unknown.Add(name);
                    continue;
                }

                context.MarkToolDescribed(name);

                if (ScriptToolCatalog.TryGet(name, out ScriptToolDescriptor? descriptor) && descriptor != null)
                {
                    var resultShape = new JsonObject();
                    foreach (var kv in ScriptDtoShapeFormatter.DescribeTypeGraph(descriptor.ResultType))
                    {
                        resultShape[kv.Key] = kv.Value;
                    }

                    var facade = new JsonObject
                    {
                        ["method"] = $"Tools.{descriptor.FacadeMethodName}",
                        ["callExample"] = descriptor.CSharpExample,
                        ["typedExample"] = $"Tools.{descriptor.FacadeMethodName}(new {descriptor.RequestType.Name} {{ ... }})",
                        ["requestType"] = descriptor.RequestType.Name,
                        ["resultType"] = descriptor.ResultType.Name,
                        ["resultShape"] = resultShape
                    };

                    if (includeRequestShape)
                    {
                        var requestShape = new JsonObject();
                        foreach (var kv in ScriptDtoShapeFormatter.DescribeTypeGraph(descriptor.RequestType))
                        {
                            requestShape[kv.Key] = kv.Value;
                        }
                        facade["requestShape"] = requestShape;
                    }

                    schema["csharpFacade"] = facade;
                }

                tools.Add(schema);
            }

            if (tools.Count == 0)
            {
                return Task.FromResult(context.FormatMcpErrorResult(
                    idValue,
                    $"Unknown tool(s): {string.Join(", ", unknown)}. Call tools/list to see available tools."));
            }

            var payload = new JsonObject { ["tools"] = tools };
            if (unknown.Count > 0)
            {
                var unknownArray = new JsonArray();
                foreach (string name in unknown)
                {
                    unknownArray.Add(name);
                }

                payload["unknown"] = unknownArray;
            }

            return Task.FromResult(context.FormatMcpTextResult(
                idValue,
                payload.ToJsonString(context.JsonOptions),
                bypassOutputGuard: true));
        }
    }
}
