using System;
using System.Linq;
using System.Text.Json.Nodes;

namespace RevitMCP.Shared.Setup
{
    internal sealed class McpServersJsonCodec : IMcpConfigFormatCodec
    {
        private readonly bool _isVsCode;
        private readonly string _containerKey;

        public McpServersJsonCodec(bool isVsCode)
        {
            _isVsCode = isVsCode;
            _containerKey = isVsCode ? "servers" : "mcpServers";
        }

        public bool TryFindExisting(string content, string serverName, out string? entryKey, out string? command)
        {
            entryKey = null;
            command = null;
            if (string.IsNullOrWhiteSpace(content)) return false;

            JsonObject root = McpConfigCodecHelpers.ParseJsonObjectOrEmpty(content);
            if (root[_containerKey] is not JsonObject servers) return false;
            foreach (var kv in servers)
            {
                string? cmd = (kv.Value as JsonObject)?["command"]?.GetValue<string>();
                if (McpConfigCodecHelpers.IsRevitMcpCommand(cmd) || McpConfigCodecHelpers.IsRevitMcpKey(kv.Key, serverName))
                {
                    entryKey = kv.Key;
                    command = cmd;
                    return true;
                }
            }
            return false;
        }

        public string Upsert(string existingContent, string serverName, string cliExecutablePath)
        {
            JsonObject root = McpConfigCodecHelpers.ParseJsonObjectOrEmpty(existingContent);
            if (root[_containerKey] is not JsonObject servers)
            {
                servers = new JsonObject();
                root[_containerKey] = servers;
            }

            string targetKey = serverName;
            foreach (var kv in servers.ToList())
            {
                string? cmd = (kv.Value as JsonObject)?["command"]?.GetValue<string>();
                if (McpConfigCodecHelpers.IsRevitMcpCommand(cmd) || McpConfigCodecHelpers.IsRevitMcpKey(kv.Key, serverName))
                {
                    targetKey = kv.Key;
                    break;
                }
            }

            var entry = new JsonObject();
            if (_isVsCode) entry["type"] = "stdio";
            entry["command"] = cliExecutablePath;
            entry["args"] = new JsonArray();

            servers[targetKey] = entry;
            return root.ToJsonString(McpConfigCodecHelpers.WriteJsonOptions) + Environment.NewLine;
        }

        public string Remove(string existingContent, string serverName)
        {
            JsonObject root = McpConfigCodecHelpers.ParseJsonObjectOrEmpty(existingContent);
            if (root[_containerKey] is JsonObject servers)
            {
                foreach (var kv in servers.ToList())
                {
                    string? cmd = (kv.Value as JsonObject)?["command"]?.GetValue<string>();
                    if (McpConfigCodecHelpers.IsRevitMcpCommand(cmd) || McpConfigCodecHelpers.IsRevitMcpKey(kv.Key, serverName))
                    {
                        servers.Remove(kv.Key);
                    }
                }
            }
            return root.ToJsonString(McpConfigCodecHelpers.WriteJsonOptions) + Environment.NewLine;
        }
    }

    internal sealed class OpenCodeJsonCodec : IMcpConfigFormatCodec
    {
        public bool TryFindExisting(string content, string serverName, out string? entryKey, out string? command)
        {
            entryKey = null;
            command = null;
            if (string.IsNullOrWhiteSpace(content)) return false;

            JsonObject root = McpConfigCodecHelpers.ParseJsonObjectOrEmpty(content);
            if (root["mcp"] is not JsonObject mcpObj) return false;
            JsonObject target = mcpObj["servers"] as JsonObject ?? mcpObj;
            foreach (var kv in target)
            {
                if (kv.Value is not JsonObject entry) continue;
                string? cmd = ExtractOpenCodeCommand(entry);
                if (McpConfigCodecHelpers.IsRevitMcpCommand(cmd) || McpConfigCodecHelpers.IsRevitMcpKey(kv.Key, serverName))
                {
                    entryKey = kv.Key;
                    command = cmd;
                    return true;
                }
            }
            return false;
        }

        public string Upsert(string existingContent, string serverName, string cliExecutablePath)
        {
            JsonObject root = McpConfigCodecHelpers.ParseJsonObjectOrEmpty(existingContent);
            if (root["mcp"] is not JsonObject mcpObj)
            {
                mcpObj = new JsonObject();
                root["mcp"] = mcpObj;
            }

            JsonObject target = mcpObj["servers"] as JsonObject ?? mcpObj;
            string targetKey = serverName;
            foreach (var kv in target.ToList())
            {
                if (kv.Value is not JsonObject existing) continue;
                string? cmd = ExtractOpenCodeCommand(existing);
                if (McpConfigCodecHelpers.IsRevitMcpCommand(cmd) || McpConfigCodecHelpers.IsRevitMcpKey(kv.Key, serverName))
                {
                    targetKey = kv.Key;
                    break;
                }
            }

            string normalizedPath = cliExecutablePath.Replace('\\', '/');
            target[targetKey] = new JsonObject
            {
                ["type"] = "local",
                ["command"] = new JsonArray(normalizedPath),
                ["enabled"] = true
            };
            return root.ToJsonString(McpConfigCodecHelpers.WriteJsonOptions) + Environment.NewLine;
        }

        public string Remove(string existingContent, string serverName)
        {
            JsonObject root = McpConfigCodecHelpers.ParseJsonObjectOrEmpty(existingContent);
            if (root["mcp"] is JsonObject mcpObj)
            {
                JsonObject target = mcpObj["servers"] as JsonObject ?? mcpObj;
                foreach (var kv in target.ToList())
                {
                    if (kv.Value is not JsonObject existing) continue;
                    string? cmd = ExtractOpenCodeCommand(existing);
                    if (McpConfigCodecHelpers.IsRevitMcpCommand(cmd) || McpConfigCodecHelpers.IsRevitMcpKey(kv.Key, serverName))
                    {
                        target.Remove(kv.Key);
                    }
                }
            }
            return root.ToJsonString(McpConfigCodecHelpers.WriteJsonOptions) + Environment.NewLine;
        }

        private static string? ExtractOpenCodeCommand(JsonObject entry)
        {
            if (entry["command"] is JsonArray cmdArr && cmdArr.Count > 0)
            {
                return cmdArr[0]?.GetValue<string>();
            }
            return entry["command"]?.GetValue<string>();
        }
    }
}
