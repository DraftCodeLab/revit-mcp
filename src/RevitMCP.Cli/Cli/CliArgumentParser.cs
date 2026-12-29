using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace RevitMCP.Cli.Cli
{
    public static class CliArgumentParser
    {
        public static bool TryParseToolArguments(
            string[] args,
            JsonObject? toolSchema,
            TextReader stdin,
            out JsonObject result,
            out bool rawOutput,
            out string? error)
        {
            result = new JsonObject();
            rawOutput = false;
            error = null;

            JsonObject? properties = (toolSchema?["inputSchema"] as JsonObject)?["properties"] as JsonObject;
            var canonicalNames = new Dictionary<string, (string Canonical, JsonObject? PropSchema)>(StringComparer.OrdinalIgnoreCase);
            if (properties != null)
            {
                foreach (var kv in properties)
                {
                    var propSchema = kv.Value as JsonObject;
                    canonicalNames[kv.Key] = (kv.Key, propSchema);
                    canonicalNames[NormalizeKey(kv.Key)] = (kv.Key, propSchema);
                }
            }

            for (int i = 0; i < args.Length; i++)
            {
                string token = args[i];
                if (token == "--raw")
                {
                    rawOutput = true;
                    continue;
                }

                if (token == "--json" || token == "-j" || token.StartsWith("--json=", StringComparison.Ordinal))
                {
                    string jsonInput;
                    if (token.StartsWith("--json=", StringComparison.Ordinal))
                    {
                        jsonInput = token.Substring("--json=".Length);
                    }
                    else
                    {
                        if (i + 1 >= args.Length)
                        {
                            error = "Missing value for --json.";
                            return false;
                        }
                        jsonInput = args[++i];
                    }

                    if (!TryLoadJsonObject(jsonInput, stdin, out JsonObject? loaded, out error))
                    {
                        return false;
                    }

                    if (loaded != null)
                    {
                        foreach (var kv in loaded)
                        {
                            result[kv.Key] = kv.Value?.DeepClone();
                        }
                    }
                    continue;
                }

                if (!token.StartsWith("--", StringComparison.Ordinal))
                {
                    error = $"Unexpected positional argument '{token}'. Use --<param> <value> or --json '{{...}}'.";
                    return false;
                }

                string rawKey;
                string? inlineVal = null;
                int eqIdx = token.IndexOf('=');
                if (eqIdx > 2)
                {
                    rawKey = token.Substring(2, eqIdx - 2);
                    inlineVal = token.Substring(eqIdx + 1);
                }
                else
                {
                    rawKey = token.Substring(2);
                }

                if (string.IsNullOrWhiteSpace(rawKey))
                {
                    error = $"Invalid flag '{token}'.";
                    return false;
                }

                string canonicalKey = rawKey;
                JsonObject? propSchema = null;
                if (canonicalNames.TryGetValue(rawKey, out var exact))
                {
                    canonicalKey = exact.Canonical;
                    propSchema = exact.PropSchema;
                }
                else if (canonicalNames.TryGetValue(NormalizeKey(rawKey), out var norm))
                {
                    canonicalKey = norm.Canonical;
                    propSchema = norm.PropSchema;
                }

                string? schemaType = propSchema?["type"]?.GetValue<string>();
                string? rawValue = inlineVal;

                if (rawValue == null)
                {
                    bool isBool = string.Equals(schemaType, "boolean", StringComparison.OrdinalIgnoreCase);
                    bool nextIsValue = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal);

                    if (isBool)
                    {
                        if (nextIsValue && bool.TryParse(args[i + 1], out _))
                        {
                            rawValue = args[++i];
                        }
                        else
                        {
                            result[canonicalKey] = JsonValue.Create(true);
                            continue;
                        }
                    }
                    else
                    {
                        if (i + 1 >= args.Length)
                        {
                            error = $"Missing value for --{rawKey}.";
                            return false;
                        }
                        rawValue = args[++i];
                    }
                }

                if (!TryConvertValue(rawValue, schemaType, propSchema, out JsonNode? converted, out string? convErr))
                {
                    error = $"Invalid value for --{canonicalKey}: {convErr}";
                    return false;
                }

                if (string.Equals(schemaType, "array", StringComparison.OrdinalIgnoreCase) &&
                    result[canonicalKey] is JsonArray existingArr &&
                    converted is JsonArray newArr)
                {
                    foreach (JsonNode? item in newArr)
                    {
                        existingArr.Add(item?.DeepClone());
                    }
                }
                else
                {
                    result[canonicalKey] = converted;
                }
            }

            return true;
        }

        private static bool TryLoadJsonObject(string source, TextReader stdin, out JsonObject? obj, out string? error)
        {
            obj = null;
            error = null;
            string raw;
            try
            {
                if (source == "-")
                {
                    raw = stdin.ReadToEnd();
                }
                else if (source.StartsWith('@') && source.Length > 1)
                {
                    string filePath = source.Substring(1);
                    if (!File.Exists(filePath))
                    {
                        error = $"JSON argument file not found: {filePath}";
                        return false;
                    }
                    raw = File.ReadAllText(filePath, Encoding.UTF8);
                }
                else
                {
                    raw = source;
                }

                JsonNode? parsed = JsonNode.Parse(raw);
                if (parsed is not JsonObject jsonObj)
                {
                    error = "--json payload must be a JSON object.";
                    return false;
                }

                obj = jsonObj;
                return true;
            }
            catch (Exception ex)
            {
                error = $"Failed to parse --json payload: {ex.Message}";
                return false;
            }
        }

        private static bool TryConvertValue(
            string rawValue,
            string? schemaType,
            JsonObject? propSchema,
            out JsonNode? node,
            out string? error)
        {
            node = null;
            error = null;

            switch (schemaType?.ToLowerInvariant())
            {
                case "boolean":
                    if (bool.TryParse(rawValue, out bool b))
                    {
                        node = JsonValue.Create(b);
                        return true;
                    }
                    error = $"expected boolean ('true' or 'false'), got '{rawValue}'.";
                    return false;

                case "integer":
                    if (long.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
                    {
                        node = JsonValue.Create(l);
                        return true;
                    }
                    error = $"expected integer, got '{rawValue}'.";
                    return false;

                case "number":
                    if (double.TryParse(rawValue, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out double d))
                    {
                        node = JsonValue.Create(d);
                        return true;
                    }
                    error = $"expected number, got '{rawValue}'.";
                    return false;

                case "array":
                    string trimmed = rawValue.Trim();
                    if (trimmed.StartsWith('['))
                    {
                        try
                        {
                            if (JsonNode.Parse(trimmed) is JsonArray arr)
                            {
                                node = arr;
                                return true;
                            }
                        }
                        catch (Exception ex)
                        {
                            error = $"invalid JSON array: {ex.Message}";
                            return false;
                        }
                    }

                    string? itemType = (propSchema?["items"] as JsonObject)?["type"]?.GetValue<string>();
                    var resultArr = new JsonArray();
                    foreach (string part in rawValue.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (!TryConvertValue(part.Trim(), itemType ?? "string", null, out JsonNode? itemNode, out error))
                        {
                            return false;
                        }
                        resultArr.Add(itemNode);
                    }
                    node = resultArr;
                    return true;

                case "object":
                    try
                    {
                        if (JsonNode.Parse(rawValue) is JsonObject obj)
                        {
                            node = obj;
                            return true;
                        }
                        error = "expected JSON object.";
                        return false;
                    }
                    catch (Exception ex)
                    {
                        error = $"invalid JSON object: {ex.Message}";
                        return false;
                    }

                default:
                    node = JsonValue.Create(rawValue);
                    return true;
            }
        }

        private static string NormalizeKey(string key)
        {
            var sb = new StringBuilder(key.Length);
            foreach (char c in key)
            {
                if (c != '-' && c != '_') sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }
    }
}
