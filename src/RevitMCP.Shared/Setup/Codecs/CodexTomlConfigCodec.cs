using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitMCP.Shared.Setup
{
    internal sealed class CodexTomlConfigCodec : IMcpConfigFormatCodec
    {
        public bool TryFindExisting(string content, string serverName, out string? entryKey, out string? command)
        {
            entryKey = null;
            command = null;
            if (string.IsNullOrWhiteSpace(content)) return false;

            string[] lines = McpConfigCodecHelpers.SplitLines(content);
            string? currentSection = null;
            foreach (string line in lines)
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal))
                {
                    currentSection = trimmed.Substring(1, trimmed.Length - 2).Trim();
                    continue;
                }

                if (currentSection != null && currentSection.StartsWith("mcp_servers.", StringComparison.OrdinalIgnoreCase))
                {
                    string key = currentSection.Substring("mcp_servers.".Length).Trim('"', '\'');
                    if (trimmed.StartsWith("command", StringComparison.OrdinalIgnoreCase) && trimmed.Contains("="))
                    {
                        string val = trimmed.Substring(trimmed.IndexOf('=') + 1).Trim().Trim('"', '\'');
                        if (McpConfigCodecHelpers.IsRevitMcpCommand(val) || McpConfigCodecHelpers.IsRevitMcpKey(key, serverName))
                        {
                            entryKey = key;
                            command = val;
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        public string Upsert(string existingContent, string serverName, string cliExecutablePath)
        {
            string cleaned = Remove(existingContent, serverName).TrimEnd();
            string escapedPath = cliExecutablePath.Replace("\\", "\\\\").Replace("\"", "\\\"");
            string section = $"[mcp_servers.\"{serverName}\"]\ncommand = \"{escapedPath}\"\nargs = []\n";
            return string.IsNullOrEmpty(cleaned) ? section : cleaned + "\n\n" + section;
        }

        public string Remove(string existingContent, string serverName)
        {
            if (string.IsNullOrWhiteSpace(existingContent)) return string.Empty;

            string[] lines = McpConfigCodecHelpers.SplitLines(existingContent);
            var blocks = new List<(string? Section, List<string> Lines)>();
            string? currentSection = null;
            var currentLines = new List<string>();

            foreach (string line in lines)
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal))
                {
                    blocks.Add((currentSection, currentLines));
                    currentSection = trimmed.Substring(1, trimmed.Length - 2).Trim();
                    currentLines = new List<string> { line };
                }
                else
                {
                    currentLines.Add(line);
                }
            }
            blocks.Add((currentSection, currentLines));

            var kept = new List<string>();
            foreach (var block in blocks)
            {
                bool isTarget = false;
                if (block.Section != null && block.Section.StartsWith("mcp_servers.", StringComparison.OrdinalIgnoreCase))
                {
                    string key = block.Section.Substring("mcp_servers.".Length).Trim('"', '\'');
                    if (McpConfigCodecHelpers.IsRevitMcpKey(key, serverName) || block.Lines.Any(McpConfigCodecHelpers.IsRevitMcpCommand))
                    {
                        isTarget = true;
                    }
                }

                if (!isTarget) kept.AddRange(block.Lines);
            }

            return string.Join("\n", kept).TrimEnd() + (kept.Count > 0 ? "\n" : string.Empty);
        }
    }
}
