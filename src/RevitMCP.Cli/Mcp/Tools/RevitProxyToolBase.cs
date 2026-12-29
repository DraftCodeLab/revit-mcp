using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Client;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp.Tools
{
    /// <summary>
    /// Base class for MCP tools that deserialize arguments into <typeparamref name="TRequest"/>,
    /// forward the call to Revit via <see cref="RevitMcpClient"/>, and format the response as MCP text.
    /// </summary>
    public abstract class RevitProxyToolBase<TRequest, TResult> : IMcpTool
        where TRequest : class, new()
        where TResult : class, new()
    {
        public abstract string Name { get; }
        public abstract string Description { get; }
        public abstract object InputSchema { get; }

        protected virtual bool ShouldReportError(TResult result) =>
            result is IRevitCommandResult commandResult && !commandResult.Success;

        protected virtual Task<TResult> InvokeAsync(
            RevitMcpClient client,
            TRequest request,
            CancellationToken cancellationToken)
        {
            return client.CallAsync<TResult>(Name, request, cancellationToken);
        }

        public virtual async Task<JsonRpcResponse> ExecuteAsync(
            McpToolContext context,
            object? idValue,
            JsonNode? arguments,
            CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<TRequest>(json, context.JsonOptions) ?? new TRequest();
            var res = await InvokeAsync(client, req, cancellationToken).ConfigureAwait(false);
            return context.FormatMcpTextResult(
                idValue,
                JsonSerializer.Serialize(res, context.JsonOptions),
                isError: ShouldReportError(res));
        }
    }
}
