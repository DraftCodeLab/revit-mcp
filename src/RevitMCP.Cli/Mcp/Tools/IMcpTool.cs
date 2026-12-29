using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp.Tools
{
    public static class McpToolSchema
    {
        public const string ActionSummaryDescription =
            "REQUIRED. Brief human-readable summary of this action in the user's language (3-8 words, plain language for the Revit user — no SQL, table names, code, or API identifiers; e.g. 'Проверяю параметры стен' or 'Updating wall parameters'). Displayed live in the Revit Activity Pane.";
    }

    public interface IMcpTool
    {
        string Name { get; }
        string Description { get; }
        object InputSchema { get; }

        /// <summary>Whether this tool targets a running Revit instance and accepts a per-call processId.</summary>
        bool RequiresRevitInstance => true;

        /// <summary>Whether this tool runs directly without wrapping in a background MCP job.</summary>
        bool BypassJobWrapper => false;

        /// <summary>Whether this tool is hidden from tools/list when the Code profile is active.</summary>
        bool HiddenInCodeProfile => McpToolRegistry.IsHiddenInCodeProfile(Name);

        Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken);
    }
}
