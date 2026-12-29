using System;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RevitMCP.Shared.Setup
{
    public interface IMcpConfigFormatCodec
    {
        bool TryFindExisting(string content, string serverName, out string? entryKey, out string? command);
        string Upsert(string existingContent, string serverName, string cliExecutablePath);
        string Remove(string existingContent, string serverName);
    }

    internal static class McpConfigCodecHelpers
    {
        public static readonly JsonDocumentOptions LenientJsonDocOptions = new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        public static readonly JsonSerializerOptions WriteJsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public static bool IsRevitMcpCommand(string? command)
        {
            return !string.IsNullOrWhiteSpace(command) &&
                   command!.IndexOf("RevitMCP.Cli", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsRevitMcpKey(string key, string serverName)
        {
            return string.Equals(key, serverName, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(key, "Revit-MCP", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(key, "RevitMCP", StringComparison.OrdinalIgnoreCase);
        }

        public static JsonObject ParseJsonObjectOrEmpty(string content)
        {
            if (string.IsNullOrWhiteSpace(content)) return new JsonObject();
            JsonNode? parsed = JsonNode.Parse(content, null, LenientJsonDocOptions);
            return parsed as JsonObject ?? new JsonObject();
        }

        public static string[] SplitLines(string text) =>
            text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');

        public static int CountLeadingSpaces(string line)
        {
            int count = 0;
            while (count < line.Length && line[count] == ' ') count++;
            return count;
        }
    }
}
