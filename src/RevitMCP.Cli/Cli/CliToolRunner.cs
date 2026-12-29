using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Mcp;
using RevitMCP.Cli.Mcp.Tools;
using RevitMCP.Cli.Routing;
using RevitMCP.Shared.Knowledge;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Cli
{
    /// <summary>
    /// Direct CLI invocation mode for MCP tools so terminal agents (Claude Code, OpenCode, etc.)
    /// can discover and run tools on demand without loading all MCP tool schemas into context (#1).
    /// </summary>
    public sealed class CliToolRunner
    {
        private readonly McpToolRegistry _registry;
        private readonly RevitSessionRouter _router;
        private readonly McpToolContext _context;

        public CliToolRunner(
            McpToolRegistry? registry = null,
            RevitSessionRouter? router = null,
            McpToolContext? context = null)
        {
            _router = router ?? new RevitSessionRouter();
            var jobManager = new McpJobManager();
            _registry = registry ?? McpToolRegistry.CreateDefault(jobManager);
            _context = context ?? new McpToolContext(_router, new AgentKnowledgeManager(), McpJsonOptions.Compact);
        }

        public bool IsCliSubcommand(string[] args, out int commandIndex)
        {
            commandIndex = -1;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.IsNullOrEmpty(a)) continue;

                string lower = a.ToLowerInvariant();
                if (lower == "--mcp-name" || lower == "--name" || lower == "--profile" || lower == "--set-profile")
                {
                    i++;
                    continue;
                }

                if (a.StartsWith('-')) continue;

                commandIndex = i;
                return lower == "tools" || lower == "list" || lower == "call" || lower == "help" || TryResolveTool(a, out _);
            }

            return false;
        }

        public bool TryResolveTool(string name, out IMcpTool? tool)
        {
            if (_registry.TryGetTool(name, out tool) && tool != null) return true;
            if (_registry.TryGetTool(name.Replace('-', '_'), out tool) && tool != null) return true;
            tool = null;
            return false;
        }

        public static bool TryParseToolArguments(
            string[] args,
            JsonObject? toolSchema,
            TextReader stdin,
            out JsonObject result,
            out bool rawOutput,
            out string? error)
            => CliArgumentParser.TryParseToolArguments(args, toolSchema, stdin, out result, out rawOutput, out error);

        public async Task<int> RunAsync(
            string[] commandArgs,
            TextWriter stdout,
            TextWriter stderr,
            TextReader stdin,
            CancellationToken cancellationToken = default)
        {
            if (commandArgs == null || commandArgs.Length == 0)
            {
                CliHelpFormatter.PrintToolsList(_registry, stdout, asJson: false);
                return 0;
            }

            string lower = commandArgs[0].ToLowerInvariant();

            if (lower == "tools" || lower == "list")
            {
                bool asJson = commandArgs.Skip(1).Any(a => a.Equals("--json", StringComparison.OrdinalIgnoreCase));
                CliHelpFormatter.PrintToolsList(_registry, stdout, asJson);
                return 0;
            }

            if (lower == "help")
            {
                if (commandArgs.Length < 2)
                {
                    CliHelpFormatter.PrintToolsList(_registry, stdout, asJson: false);
                    return 0;
                }

                if (!TryResolveTool(commandArgs[1], out IMcpTool? helpTool) || helpTool == null)
                {
                    await stderr.WriteLineAsync($"Unknown tool '{commandArgs[1]}'. Run 'RevitMCP.Cli tools' to list available tools.").ConfigureAwait(false);
                    return 1;
                }

                bool asJson = commandArgs.Skip(2).Any(a => a.Equals("--json", StringComparison.OrdinalIgnoreCase));
                CliHelpFormatter.PrintToolHelp(_registry, helpTool, stdout, asJson);
                return 0;
            }

            string toolArg;
            int argStart;
            if (lower == "call")
            {
                if (commandArgs.Length < 2)
                {
                    await stderr.WriteLineAsync("Usage: RevitMCP.Cli call <tool-name> [--json <json|@file|->] [--param value ...]").ConfigureAwait(false);
                    return 1;
                }
                toolArg = commandArgs[1];
                argStart = 2;
            }
            else
            {
                toolArg = commandArgs[0];
                argStart = 1;
            }

            if (!TryResolveTool(toolArg, out IMcpTool? tool) || tool == null)
            {
                await stderr.WriteLineAsync($"Unknown tool '{toolArg}'. Run 'RevitMCP.Cli tools' to list available tools.").ConfigureAwait(false);
                return 1;
            }

            string[] rest = commandArgs.Skip(argStart).ToArray();
            if (rest.Any(a => a == "--help" || a == "-h"))
            {
                bool asJson = rest.Any(a => a.Equals("--json", StringComparison.OrdinalIgnoreCase));
                CliHelpFormatter.PrintToolHelp(_registry, tool, stdout, asJson);
                return 0;
            }

            JsonObject? schema = _registry.GetToolSchema(tool.Name);
            if (!CliArgumentParser.TryParseToolArguments(rest, schema, stdin, out JsonObject parsedArgs, out bool rawOutput, out string? parseError))
            {
                await stderr.WriteLineAsync(parseError ?? "Invalid arguments.").ConfigureAwait(false);
                return 1;
            }

            if (!McpProcessIdParser.TryParseProcessId(parsedArgs, out int? requestedPid, out string? pidError))
            {
                await stderr.WriteLineAsync(pidError).ConfigureAwait(false);
                return 1;
            }

            JsonRpcResponse response;
            try
            {
                using IDisposable toolScope = _context.PushToolName(tool.Name);
                using IDisposable? pidScope = requestedPid.HasValue ? _router.UseInstance(requestedPid.Value) : null;
                response = await tool.ExecuteAsync(_context, 1, parsedArgs, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await stderr.WriteLineAsync("Operation cancelled.").ConfigureAwait(false);
                return 130;
            }
            catch (Exception ex)
            {
                await stderr.WriteLineAsync($"Tool execution error: {ex.Message}").ConfigureAwait(false);
                return 1;
            }

            return await WriteResponseAsync(response, rawOutput, stdout, stderr).ConfigureAwait(false);
        }

        private static async Task<int> WriteResponseAsync(
            JsonRpcResponse response,
            bool rawOutput,
            TextWriter stdout,
            TextWriter stderr)
        {
            if (response.Error != null)
            {
                string errText = rawOutput
                    ? JsonSerializer.Serialize(response, McpJsonOptions.Indented)
                    : $"Error ({response.Error.Code}): {response.Error.Message}";
                await stderr.WriteLineAsync(errText).ConfigureAwait(false);
                return 1;
            }

            if (rawOutput)
            {
                await stdout.WriteLineAsync(JsonSerializer.Serialize(response, McpJsonOptions.Indented)).ConfigureAwait(false);
                return 0;
            }

            JsonNode? resultNode = response.Result != null
                ? JsonSerializer.SerializeToNode(response.Result, McpJsonOptions.Compact)
                : null;

            bool isError = resultNode?["isError"]?.GetValue<bool>() == true;
            if (resultNode?["content"] is JsonArray contentArr)
            {
                var sb = new StringBuilder();
                foreach (JsonNode? block in contentArr)
                {
                    string? blockType = block?["type"]?.GetValue<string>();
                    if (string.Equals(blockType, "text", StringComparison.OrdinalIgnoreCase))
                    {
                        string? text = block?["text"]?.GetValue<string>();
                        if (!string.IsNullOrEmpty(text))
                        {
                            if (sb.Length > 0) sb.AppendLine();
                            sb.Append(text);
                        }
                    }
                    else if (string.Equals(blockType, "image", StringComparison.OrdinalIgnoreCase))
                    {
                        string? mime = block?["mimeType"]?.GetValue<string>() ?? "image/png";
                        int len = block?["data"]?.GetValue<string>()?.Length ?? 0;
                        if (sb.Length > 0) sb.AppendLine();
                        sb.Append($"[image: {mime}, {len} base64 chars]");
                    }
                }

                string output = sb.ToString();
                if (isError)
                {
                    await stderr.WriteLineAsync(output).ConfigureAwait(false);
                    return 1;
                }

                await stdout.WriteLineAsync(output).ConfigureAwait(false);
                return 0;
            }

            string fallback = resultNode != null ? resultNode.ToJsonString(McpJsonOptions.Indented) : "{}";
            await stdout.WriteLineAsync(fallback).ConfigureAwait(false);
            return isError ? 1 : 0;
        }
    }
}
