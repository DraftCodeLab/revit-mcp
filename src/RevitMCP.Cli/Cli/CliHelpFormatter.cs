using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using RevitMCP.Cli.Mcp;
using RevitMCP.Cli.Mcp.Tools;

namespace RevitMCP.Cli.Cli
{
    public static class CliHelpFormatter
    {
        public static void PrintToolsList(McpToolRegistry registry, TextWriter stdout, bool asJson)
        {
            var ordered = registry.GetAllTools()
                .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (asJson)
            {
                var arr = new JsonArray();
                foreach (IMcpTool t in ordered)
                {
                    arr.Add(new JsonObject
                    {
                        ["name"] = t.Name,
                        ["cliName"] = t.Name.Replace('_', '-'),
                        ["summary"] = ExtractFirstSentence(t.Description)
                    });
                }
                stdout.WriteLine(arr.ToJsonString(McpJsonOptions.Indented));
                return;
            }

            stdout.WriteLine($"Available tools ({ordered.Count}):");
            stdout.WriteLine("Run 'RevitMCP.Cli <tool-name> --help' for parameters and usage.");
            stdout.WriteLine();
            int pad = ordered.Count > 0 ? ordered.Max(t => t.Name.Length) + 2 : 24;
            foreach (IMcpTool t in ordered)
            {
                stdout.WriteLine($"  {t.Name.PadRight(pad)}{ExtractFirstSentence(t.Description)}");
            }
        }

        public static void PrintToolHelp(McpToolRegistry registry, IMcpTool tool, TextWriter stdout, bool asJson)
        {
            JsonObject? schema = registry.GetToolSchema(tool.Name);
            if (asJson)
            {
                stdout.WriteLine((schema ?? new JsonObject { ["name"] = tool.Name }).ToJsonString(McpJsonOptions.Indented));
                return;
            }

            stdout.WriteLine($"{tool.Name} (alias: {tool.Name.Replace('_', '-')})");
            stdout.WriteLine();
            stdout.WriteLine(tool.Description);
            stdout.WriteLine();
            stdout.WriteLine($"Usage: RevitMCP.Cli {tool.Name} [--param value ...] [--json '<object>'|@file|-] [--raw]");

            JsonObject? inputSchema = schema?["inputSchema"] as JsonObject;
            JsonObject? props = inputSchema?["properties"] as JsonObject;
            var requiredSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (inputSchema?["required"] is JsonArray reqArr)
            {
                foreach (JsonNode? n in reqArr)
                {
                    string? r = n?.GetValue<string>();
                    if (!string.IsNullOrEmpty(r)) requiredSet.Add(r!);
                }
            }

            if (props != null && props.Count > 0)
            {
                stdout.WriteLine();
                stdout.WriteLine("Parameters:");
                foreach (var kv in props)
                {
                    JsonObject? propObj = kv.Value as JsonObject;
                    string typeName = propObj?["type"]?.GetValue<string>() ?? "any";
                    string reqMark = requiredSet.Contains(kv.Key) ? " (required)" : string.Empty;
                    string enumPart = string.Empty;
                    if (propObj?["enum"] is JsonArray enumArr && enumArr.Count > 0)
                    {
                        enumPart = " [" + string.Join("|", enumArr.Select(e => e?.ToString())) + "]";
                    }
                    string desc = propObj?["description"]?.GetValue<string>() ?? string.Empty;
                    stdout.WriteLine($"  --{kv.Key} <{typeName}>{reqMark}{enumPart}");
                    if (!string.IsNullOrWhiteSpace(desc))
                    {
                        stdout.WriteLine($"      {desc}");
                    }
                }
            }
        }

        private static string ExtractFirstSentence(string? description)
        {
            if (string.IsNullOrWhiteSpace(description)) return string.Empty;
            string singleLine = description!.Replace("\r", " ").Replace("\n", " ").Trim();
            int dot = singleLine.IndexOf(". ", StringComparison.Ordinal);
            if (dot > 0 && dot < 120) return singleLine.Substring(0, dot + 1);
            return singleLine.Length <= 120 ? singleLine : string.Concat(singleLine.AsSpan(0, 117), "...");
        }
    }
}
