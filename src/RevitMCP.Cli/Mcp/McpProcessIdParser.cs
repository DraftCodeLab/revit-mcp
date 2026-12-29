using System.Text.Json.Nodes;

namespace RevitMCP.Cli.Mcp
{
    internal static class McpProcessIdParser
    {
        public static bool TryParseProcessId(JsonNode? arguments, out int? processId, out string? errorMessage)
        {
            processId = null;
            errorMessage = null;

            if (arguments is not JsonObject obj || !obj.TryGetPropertyValue("processId", out JsonNode? pidNode) || pidNode == null)
            {
                return true;
            }

            if (pidNode is JsonValue val && val.TryGetValue<int>(out int parsed) && parsed > 0)
            {
                processId = parsed;
                return true;
            }

            if (pidNode is JsonValue strVal && strVal.TryGetValue<string>(out string? raw) && int.TryParse(raw, out int parsedStr) && parsedStr > 0)
            {
                processId = parsedStr;
                return true;
            }

            errorMessage = "Invalid 'processId': expected a positive integer Revit process ID.";
            return false;
        }
    }
}
