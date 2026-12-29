using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RevitMCP.Shared.Introspection
{
    internal sealed class ApiXmlDocEntry
    {
        public string RawKey { get; set; } = string.Empty;
        public string LookupName { get; set; } = string.Empty;
        public int? ParameterCount { get; set; }
        public string? Summary { get; set; }
        public string? Remarks { get; set; }
        public string? Returns { get; set; }
        public string? Value { get; set; }
        public string? Example { get; set; }
        public Dictionary<string, string?> Parameters { get; } = new Dictionary<string, string?>(StringComparer.Ordinal);
        public Dictionary<string, string?> Exceptions { get; } = new Dictionary<string, string?>(StringComparer.Ordinal);
    }

    internal sealed class ApiXmlDocIndex
    {
        public Dictionary<string, ApiXmlDocEntry> ByKey { get; } = new Dictionary<string, ApiXmlDocEntry>(StringComparer.Ordinal);
        public Dictionary<string, List<ApiXmlDocEntry>> ByNameAndCount { get; } = new Dictionary<string, List<ApiXmlDocEntry>>(StringComparer.Ordinal);
        public Dictionary<string, List<ApiXmlDocEntry>> ByName { get; } = new Dictionary<string, List<ApiXmlDocEntry>>(StringComparer.Ordinal);
        public List<ApiXmlDocEntry> All { get; } = new List<ApiXmlDocEntry>();

        public void Add(ApiXmlDocEntry entry)
        {
            All.Add(entry);
            if (!string.IsNullOrWhiteSpace(entry.RawKey) && !ByKey.ContainsKey(entry.RawKey)) ByKey[entry.RawKey] = entry;
            AddToMap(ByName, entry.LookupName, entry);
            if (entry.ParameterCount.HasValue)
                AddToMap(ByNameAndCount, entry.LookupName + "|" + entry.ParameterCount.Value.ToString(CultureInfo.InvariantCulture), entry);
        }

        private static void AddToMap(Dictionary<string, List<ApiXmlDocEntry>> map, string key, ApiXmlDocEntry entry)
        {
            if (!map.TryGetValue(key, out List<ApiXmlDocEntry>? list)) { list = new List<ApiXmlDocEntry>(); map[key] = list; }
            list.Add(entry);
        }
    }

    internal static class RevitApiXmlDocReader
    {
        public static ApiXmlDocIndex BuildDocs(IEnumerable<string> xmlDocPaths, Action<string> addWarning)
        {
            var index = new ApiXmlDocIndex();
            foreach (string path in xmlDocPaths)
            {
                if (!File.Exists(path)) continue;
                try
                {
                    XDocument document = XDocument.Load(path);
                    XElement? members = document.Root?.Descendants().FirstOrDefault(e => e.Name.LocalName == "members");
                    if (members == null) { addWarning("No <members> in XML documentation: " + path); continue; }

                    foreach (XElement member in members.Elements())
                    {
                        if (member.Name.LocalName != "member") continue;
                        string? rawKey = member.Attribute("name")?.Value;
                        if (string.IsNullOrWhiteSpace(rawKey)) continue;
                        index.Add(ParseDocEntry(rawKey!, member));
                    }
                }
                catch (Exception ex) { addWarning("Could not read XML documentation " + path + ": " + ex.Message); }
            }
            return index;
        }

        public static ApiXmlDocEntry? FindDoc(ApiXmlDocIndex index, MemberInfo member)
        {
            string? exactKey = BuildXmlKey(member);
            if (!string.IsNullOrWhiteSpace(exactKey) && index.ByKey.TryGetValue(exactKey!, out ApiXmlDocEntry? exact)) return exact;

            string lookupName = BuildLookupName(member);
            int parameterCount = RevitApiCatalogFormatter.GetParameterCount(member);
            if (index.ByNameAndCount.TryGetValue(lookupName + "|" + parameterCount.ToString(CultureInfo.InvariantCulture), out List<ApiXmlDocEntry>? byCount) && byCount.Count > 0)
                return byCount[0];

            if (index.ByName.TryGetValue(lookupName, out List<ApiXmlDocEntry>? byName) && byName.Count > 0)
                return byName[0];

            return null;
        }

        public static List<string> ParseParameterTypes(string parenthesized)
        {
            var result = new List<string>();
            foreach (string rawPart in SplitParameterList(parenthesized))
            {
                string value = rawPart.Trim();
                if (value.Length == 0) continue;

                if (value.StartsWith("params ", StringComparison.Ordinal)) value = value.Substring(7).Trim();
                else if (value.StartsWith("ref ", StringComparison.Ordinal)) value = value.Substring(4).Trim();
                else if (value.StartsWith("out ", StringComparison.Ordinal)) value = value.Substring(4).Trim();

                int space = value.IndexOf(' ');
                if (space > 0) value = value.Substring(0, space);
                result.Add(value);
            }
            return result;
        }

        public static bool ParameterTypesMatch(ParameterInfo[] actual, List<string> expected)
        {
            if (actual.Length != expected.Count) return false;
            for (int i = 0; i < actual.Length; i++)
            {
                string a = NormalizeTypeForCompare(RevitApiCatalogFormatter.TypeName(actual[i].ParameterType));
                string e = NormalizeTypeForCompare(expected[i]);
                if (a.Length == 0 || e.Length == 0) continue;
                if (a.Equals(e, StringComparison.OrdinalIgnoreCase) ||
                    a.EndsWith("." + e, StringComparison.OrdinalIgnoreCase) ||
                    e.EndsWith("." + a, StringComparison.OrdinalIgnoreCase)) continue;
                return false;
            }
            return true;
        }

        public static int CountParameters(string parenthesized)
        {
            int open = parenthesized.IndexOf('(');
            if (open < 0) return 0;
            int close = parenthesized.LastIndexOf(')');
            string body = close > open ? parenthesized.Substring(open + 1, close - open - 1) : parenthesized.Substring(open + 1);
            if (string.IsNullOrWhiteSpace(body)) return 0;

            int depth = 0, count = 1;
            foreach (char ch in body)
            {
                if (ch == '{' || ch == '[' || ch == '(') depth++;
                else if (ch == '}' || ch == ']' || ch == ')') depth--;
                else if (ch == ',' && depth == 0) count++;
            }
            return count;
        }

        private static ApiXmlDocEntry ParseDocEntry(string rawKey, XElement element)
        {
            var entry = new ApiXmlDocEntry
            {
                RawKey = rawKey,
                LookupName = BuildLookupName(rawKey),
                ParameterCount = rawKey.IndexOf('(') is int p && p >= 0 ? CountParameters(rawKey.Substring(p)) : (int?)null,
                Summary = Clean(element.Elements().FirstOrDefault(e => e.Name.LocalName == "summary")),
                Remarks = Clean(element.Elements().FirstOrDefault(e => e.Name.LocalName == "remarks")),
                Returns = Clean(element.Elements().FirstOrDefault(e => e.Name.LocalName == "returns")),
                Value = Clean(element.Elements().FirstOrDefault(e => e.Name.LocalName == "value")),
                Example = Clean(element.Elements().FirstOrDefault(e => e.Name.LocalName == "example"))
            };

            foreach (XElement param in element.Elements().Where(e => e.Name.LocalName == "param"))
            {
                string? name = param.Attribute("name")?.Value;
                if (!string.IsNullOrWhiteSpace(name)) entry.Parameters[name!] = Clean(param);
            }
            foreach (XElement ex in element.Elements().Where(e => e.Name.LocalName == "exception"))
            {
                string? cref = ex.Attribute("cref")?.Value;
                if (!string.IsNullOrWhiteSpace(cref)) entry.Exceptions[cref!] = Clean(ex);
            }
            return entry;
        }

        private static string BuildLookupName(MemberInfo member)
        {
            Type? declaring = member.DeclaringType;
            if (declaring == null) return string.Empty;
            if (member is Type type) return "T:" + RevitApiCatalogFormatter.DisplayType(type);

            string typeName = RevitApiCatalogFormatter.DisplayType(declaring);
            return RevitApiCatalogFormatter.MemberKind(member).Substring(0, 1).ToUpperInvariant() switch
            {
                "C" => "M:" + typeName + ".#ctor",
                "M" => "M:" + typeName + "." + member.Name,
                "P" => "P:" + typeName + "." + member.Name,
                "F" => "F:" + typeName + "." + member.Name,
                "E" => "E:" + typeName + "." + member.Name,
                _ => "M:" + typeName + "." + member.Name
            };
        }

        private static string BuildLookupName(string rawKey)
        {
            if (rawKey.Length < 3 || rawKey[1] != ':') return rawKey;
            char kind = rawKey[0];
            string rest = rawKey.Substring(2);
            int paren = rest.IndexOf('(');
            if (paren >= 0) rest = rest.Substring(0, paren);
            if (kind == 'T') return "T:" + rest;
            int dot = rest.LastIndexOf('.');
            return dot <= 0 ? rawKey : kind + ":" + rest.Substring(0, dot) + "." + rest.Substring(dot + 1);
        }

        private static string? BuildXmlKey(MemberInfo member)
        {
            if (member is Type type) return "T:" + XmlTypeName(type);
            Type? declaring = member.DeclaringType;
            if (declaring == null) return null;
            string typeName = XmlTypeName(declaring);

            if (member is ConstructorInfo ctor) return "M:" + typeName + ".#ctor(" + XmlParameterList(ctor.GetParameters()) + ")";
            if (member is MethodInfo m)
            {
                string generic = m.IsGenericMethodDefinition ? "``" + m.GetGenericArguments().Length : string.Empty;
                return "M:" + typeName + "." + m.Name + generic + "(" + XmlParameterList(m.GetParameters()) + ")";
            }
            if (member is PropertyInfo p)
            {
                ParameterInfo[] idx = p.GetIndexParameters();
                return idx.Length > 0 ? "P:" + typeName + "." + p.Name + "(" + XmlParameterList(idx) + ")" : "P:" + typeName + "." + p.Name;
            }
            if (member is FieldInfo f) return "F:" + typeName + "." + f.Name;
            if (member is EventInfo ev) return "E:" + typeName + "." + ev.Name;
            return null;
        }

        private static string XmlParameterList(ParameterInfo[] parameters) => string.Join(",", parameters.Select(p => XmlTypeName(p.ParameterType)));

        private static string XmlTypeName(Type type)
        {
            if (type.IsByRef) return XmlTypeName(type.GetElementType() ?? type) + "@";
            if (type.IsPointer) return XmlTypeName(type.GetElementType() ?? type) + "*";
            if (type.IsArray) return XmlTypeName(type.GetElementType() ?? type) + "[" + new string(',', Math.Max(0, type.GetArrayRank() - 1)) + "]";
            if (type.IsGenericParameter) return (type.DeclaringMethod != null ? "``" : "`") + type.GenericParameterPosition.ToString(CultureInfo.InvariantCulture);
            if (type.IsGenericType && !type.IsGenericTypeDefinition)
            {
                Type def = type.GetGenericTypeDefinition();
                string baseName = Regex.Replace((def.FullName ?? def.Name).Replace('+', '.'), "`\\d+", string.Empty);
                return baseName + "{" + string.Join(",", type.GetGenericArguments().Select(XmlTypeName)) + "}";
            }
            return (type.FullName ?? type.Name).Replace('+', '.');
        }

        private static List<string> SplitParameterList(string parenthesized)
        {
            var result = new List<string>();
            int open = parenthesized.IndexOf('(');
            int close = parenthesized.LastIndexOf(')');
            string body = close > open ? parenthesized.Substring(open + 1, close - open - 1) : (open >= 0 ? parenthesized.Substring(open + 1) : parenthesized);
            if (string.IsNullOrWhiteSpace(body)) return result;

            int depth = 0, start = 0;
            for (int i = 0; i < body.Length; i++)
            {
                char ch = body[i];
                if (ch == '{' || ch == '[' || ch == '(') depth++;
                else if (ch == '}' || ch == ']' || ch == ')') depth--;
                else if (ch == ',' && depth == 0) { result.Add(body.Substring(start, i - start)); start = i + 1; }
            }
            result.Add(body.Substring(start));
            return result;
        }

        private static string NormalizeTypeForCompare(string value)
            => (value ?? string.Empty).Replace("?", string.Empty).Replace("&", string.Empty).Replace(" ", string.Empty);

        private static string? Clean(XElement? element)
        {
            if (element == null) return null;
            var sb = new StringBuilder();
            AppendText(element, sb);
            string text = NormalizeWhitespace(sb.ToString());
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        private static void AppendText(XElement element, StringBuilder sb)
        {
            foreach (XNode node in element.Nodes())
            {
                if (node is XText text) { sb.Append(text.Value); continue; }
                if (node is not XElement child) continue;

                switch (child.Name.LocalName)
                {
                    case "see":
                    case "seealso":
                        string? cref = child.Attribute("cref")?.Value;
                        if (!string.IsNullOrWhiteSpace(cref)) sb.Append(RevitApiCatalogFormatter.ShortCref(cref!));
                        else AppendText(child, sb);
                        break;
                    case "paramref":
                    case "typeparamref":
                        sb.Append(child.Attribute("name")?.Value ?? string.Empty);
                        break;
                    case "br":
                        sb.Append('\n');
                        break;
                    case "para":
                        AppendText(child, sb);
                        sb.Append('\n');
                        break;
                    default:
                        AppendText(child, sb);
                        break;
                }
            }
        }

        private static string NormalizeWhitespace(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            var result = new StringBuilder();
            int blank = 0;
            foreach (string rawLine in value.Replace("\r", string.Empty).Split('\n'))
            {
                string line = Regex.Replace(rawLine, "[ \t]+", " ").Trim();
                if (line.Length == 0) { blank++; continue; }
                if (result.Length > 0) result.Append(blank > 0 ? "\n\n" : "\n");
                result.Append(line);
                blank = 0;
            }
            return result.ToString().Trim();
        }
    }
}
