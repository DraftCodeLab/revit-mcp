using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitMCP.Shared.Setup
{
    internal sealed class DshCordisYamlConfigCodec : IMcpConfigFormatCodec
    {
        public bool TryFindExisting(string content, string serverName, out string? entryKey, out string? command)
        {
            entryKey = null;
            command = null;
            if (string.IsNullOrWhiteSpace(content)) return false;

            string[] lines = McpConfigCodecHelpers.SplitLines(content);
            if (!TryFindDshServersRange(lines, out int serversStart, out int serversEnd, out int serversIndent))
            {
                return false;
            }

            int entryIndent = -1;
            string? currentKey = null;
            for (int i = serversStart; i < serversEnd; i++)
            {
                string line = lines[i];
                if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("#", StringComparison.Ordinal)) continue;

                int indent = McpConfigCodecHelpers.CountLeadingSpaces(line);
                string trimmed = line.Trim();
                if (entryIndent < 0 && indent > serversIndent) entryIndent = indent;

                if (indent == entryIndent && trimmed.EndsWith(":", StringComparison.Ordinal))
                {
                    currentKey = trimmed.Substring(0, trimmed.Length - 1).Trim('"', '\'');
                    continue;
                }

                if (currentKey != null && indent > entryIndent && trimmed.StartsWith("command:", StringComparison.OrdinalIgnoreCase))
                {
                    string val = trimmed.Substring("command:".Length).Trim().Trim('"', '\'');
                    if (McpConfigCodecHelpers.IsRevitMcpCommand(val) || McpConfigCodecHelpers.IsRevitMcpKey(currentKey, serverName))
                    {
                        entryKey = currentKey;
                        command = val;
                        return true;
                    }
                }
            }
            return false;
        }

        public string Upsert(string existingContent, string serverName, string cliExecutablePath)
        {
            string cleaned = Remove(existingContent, serverName);
            string[] lines = string.IsNullOrEmpty(cleaned) ? Array.Empty<string>() : McpConfigCodecHelpers.SplitLines(cleaned);

            if (TryFindDshServersRange(lines, out _, out int serversEnd, out int serversIndent))
            {
                int entryIndent = serversIndent + 2;
                string pad = new string(' ', entryIndent);
                string propPad = new string(' ', entryIndent + 2);
                var insertLines = new List<string>
                {
                    $"{pad}{serverName}:",
                    $"{propPad}transport: stdio",
                    $"{propPad}command: {cliExecutablePath}",
                    $"{propPad}args: []",
                    $"{propPad}enabled: true",
                    $"{propPad}startupTimeoutMs: 60000",
                    $"{propPad}toolLoading: on-demand"
                };

                var output = new List<string>(lines.Length + insertLines.Count);
                output.AddRange(lines.Take(serversEnd));
                output.AddRange(insertLines);
                output.AddRange(lines.Skip(serversEnd));
                return string.Join("\n", output).TrimEnd() + "\n";
            }

            string block =
                "- id: mcp-manager\n" +
                "  name: \"@deepseek-ai/dsh-mcp-manager\"\n" +
                "  config:\n" +
                "    servers:\n" +
                $"      {serverName}:\n" +
                "        transport: stdio\n" +
                $"        command: {cliExecutablePath}\n" +
                "        args: []\n" +
                "        enabled: true\n" +
                "        startupTimeoutMs: 60000\n" +
                "        toolLoading: on-demand\n";

            string trimmed = cleaned.TrimEnd();
            return string.IsNullOrEmpty(trimmed) ? block : trimmed + "\n" + block;
        }

        public string Remove(string existingContent, string serverName)
        {
            if (string.IsNullOrWhiteSpace(existingContent)) return string.Empty;

            string[] lines = McpConfigCodecHelpers.SplitLines(existingContent);
            if (!TryFindDshServersRange(lines, out int serversStart, out int serversEnd, out int serversIndent))
            {
                return existingContent;
            }

            var output = new List<string>(lines.Length);
            output.AddRange(lines.Take(serversStart));

            int i = serversStart;
            int entryIndent = -1;
            while (i < serversEnd)
            {
                string line = lines[i];
                if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("#", StringComparison.Ordinal))
                {
                    output.Add(line);
                    i++;
                    continue;
                }

                int indent = McpConfigCodecHelpers.CountLeadingSpaces(line);
                if (entryIndent < 0 && indent > serversIndent) entryIndent = indent;

                string trimmed = line.Trim();
                if (indent == entryIndent && trimmed.EndsWith(":", StringComparison.Ordinal))
                {
                    string key = trimmed.Substring(0, trimmed.Length - 1).Trim('"', '\'');
                    int blockEnd = i + 1;
                    bool hasRevitCmd = false;
                    while (blockEnd < serversEnd)
                    {
                        string nextLine = lines[blockEnd];
                        if (!string.IsNullOrWhiteSpace(nextLine) &&
                            !nextLine.TrimStart().StartsWith("#", StringComparison.Ordinal) &&
                            McpConfigCodecHelpers.CountLeadingSpaces(nextLine) <= entryIndent)
                        {
                            break;
                        }
                        if (McpConfigCodecHelpers.IsRevitMcpCommand(nextLine)) hasRevitCmd = true;
                        blockEnd++;
                    }

                    if (!McpConfigCodecHelpers.IsRevitMcpKey(key, serverName) && !hasRevitCmd)
                    {
                        for (int j = i; j < blockEnd; j++) output.Add(lines[j]);
                    }

                    i = blockEnd;
                    continue;
                }

                output.Add(line);
                i++;
            }

            output.AddRange(lines.Skip(serversEnd));
            return string.Join("\n", output).TrimEnd() + "\n";
        }

        private static bool TryFindDshServersRange(string[] lines, out int serversStart, out int serversEnd, out int serversIndent)
        {
            serversStart = -1;
            serversEnd = -1;
            serversIndent = -1;

            int managerIdx = -1;
            int managerIndent = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed == "- id: mcp-manager" || trimmed == "id: mcp-manager")
                {
                    managerIdx = i;
                    managerIndent = McpConfigCodecHelpers.CountLeadingSpaces(lines[i]);
                    break;
                }
            }

            if (managerIdx < 0) return false;

            int managerEnd = lines.Length;
            for (int i = managerIdx + 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("#", StringComparison.Ordinal)) continue;
                if (McpConfigCodecHelpers.CountLeadingSpaces(line) <= managerIndent && line.TrimStart().StartsWith("-", StringComparison.Ordinal))
                {
                    managerEnd = i;
                    break;
                }
            }

            for (int i = managerIdx + 1; i < managerEnd; i++)
            {
                if (lines[i].Trim() == "servers:")
                {
                    serversIndent = McpConfigCodecHelpers.CountLeadingSpaces(lines[i]);
                    serversStart = i + 1;
                    serversEnd = managerEnd;
                    for (int j = serversStart; j < managerEnd; j++)
                    {
                        string nextLine = lines[j];
                        if (string.IsNullOrWhiteSpace(nextLine) || nextLine.TrimStart().StartsWith("#", StringComparison.Ordinal)) continue;
                        if (McpConfigCodecHelpers.CountLeadingSpaces(nextLine) <= serversIndent)
                        {
                            serversEnd = j;
                            break;
                        }
                    }
                    return true;
                }
            }

            return false;
        }
    }
}
