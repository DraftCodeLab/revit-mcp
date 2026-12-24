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
        private readonly McpToolRegistry _registry;

        public DescribeToolTool(McpToolRegistry registry)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        }

        public string Name => "describe_tool";
        public string Description =>
            "Return the description, full input schema, and C# 'Tools' facade hint (csharpFacade) of up to 5 Revit MCP tools per call (never truncated). " +
            "Works for all registered tools — including model tools hidden from tools/list in 'code' profile (--profile code). " +
            "Use it before writing execute_csharp chains when parameter names or DTO shapes are unclear.";
        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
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
                    "Provide 'name' or 'names' with at least one tool name. Call tools/list to see available tools."));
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
