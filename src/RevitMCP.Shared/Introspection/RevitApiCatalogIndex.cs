using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.Text;

namespace RevitMCP.Shared.Introspection
{
    internal sealed class RevitApiCatalogIndex
    {
        private readonly Assembly[] _assemblies;
        private readonly Action<string> _addWarning;
        private readonly Lazy<Type[]> _types;
        private readonly Lazy<Dictionary<string, List<Type>>> _byFullName;
        private readonly Lazy<Dictionary<string, List<Type>>> _bySimpleName;

        public RevitApiCatalogIndex(Assembly[] assemblies, Action<string> addWarning)
        {
            _assemblies = assemblies;
            _addWarning = addWarning;
            _types = new Lazy<Type[]>(BuildTypes, isThreadSafe: true);
            _byFullName = new Lazy<Dictionary<string, List<Type>>>(BuildFullNameMap, isThreadSafe: true);
            _bySimpleName = new Lazy<Dictionary<string, List<Type>>>(BuildSimpleNameMap, isThreadSafe: true);
        }

        public Type[] Types => _types.Value;

        public List<Type> ResolveTypes(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return new List<Type>();
            string key = name!.Trim().Replace('+', '.');
            if (_byFullName.Value.TryGetValue(key, out List<Type>? full) && full.Count > 0) return full;
            if (_bySimpleName.Value.TryGetValue(key, out List<Type>? simple) && simple.Count > 0) return simple;
            return new List<Type>();
        }

        public List<MemberInfo> GetMembers(Type type, bool includeInherited)
        {
            var result = new List<MemberInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Type? current = type;

            while (current != null && current.FullName != "System.Object")
            {
                MemberInfo[] declared;
                try
                {
                    declared = current.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
                }
                catch (Exception ex)
                {
                    _addWarning("Could not read members of " + RevitApiCatalogFormatter.DisplayType(current) + ": " + ex.Message);
                    break;
                }

                foreach (MemberInfo member in declared)
                {
                    if (member is Type) continue;
                    if (member is MethodInfo method && method.IsSpecialName) continue;
                    if (seen.Add(RevitApiCatalogFormatter.MemberKey(member))) result.Add(member);
                }

                if (!includeInherited) break;
                current = current.BaseType;
            }
            return result;
        }

        public static List<ApiEnumValue> ReadEnumValues(Type type)
        {
            var values = new List<ApiEnumValue>();
            try
            {
                foreach (FieldInfo field in type.GetFields(BindingFlags.Public | BindingFlags.Static))
                {
                    object? raw = field.GetRawConstantValue();
                    values.Add(new ApiEnumValue { Name = field.Name, Value = raw == null ? string.Empty : Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty });
                }
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("RevitApiCatalogIndex", caughtEx); }
            return values;
        }

        public static string? FindXmlDocFor(Assembly assembly)
        {
            try
            {
                string? location = assembly.Location;
                if (string.IsNullOrWhiteSpace(location)) return null;
                string candidate = Path.ChangeExtension(location, ".xml");
                return File.Exists(candidate) ? candidate : null;
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("RevitApiCatalogIndex", caughtEx); return null; }
        }

        public static string NormalizeKind(string? kind)
        {
            return (kind ?? "any").Trim().ToLowerInvariant() switch
            {
                "types" => "type",
                "methods" => "method",
                "properties" => "property",
                "fields" => "field",
                "events" => "event",
                "constructors" => "constructor",
                "members" => "member",
                "enums" => "enum",
                "any" or "type" or "enum" or "member" or "method" or "constructor" or "property" or "field" or "event" => (kind ?? "any").Trim().ToLowerInvariant(),
                _ => "any"
            };
        }

        public static bool KindAllowsType(string kind) => kind == "any" || kind == "type" || kind == "enum";

        public static bool KindAllowsMember(string kind)
            => kind == "any" || kind == "member" || kind == "method" || kind == "constructor" ||
               kind == "property" || kind == "field" || kind == "event";

        public static bool KindAllows(string kind, string entryKind)
        {
            if (kind == "any") return true;
            if (kind == "member") return entryKind is "method" or "constructor" or "property" or "field" or "event";
            if (kind == "type") return entryKind is "type" or "interface" or "struct" or "enum";
            return string.Equals(kind, entryKind, StringComparison.OrdinalIgnoreCase);
        }

        public static double ScoreText(string? text, string query)
        {
            if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(query)) return 0;
            string value = text!.ToLowerInvariant();
            string needle = query.ToLowerInvariant();

            if (value == needle) return 1.0;
            if (value.StartsWith(needle, StringComparison.Ordinal)) return 0.9;
            if (value.IndexOf(needle, StringComparison.Ordinal) >= 0) return 0.8;

            var queryTokens = Tokenize(needle);
            if (queryTokens.Count == 0) return 0;
            var valueTokens = Tokenize(value);
            int covered = queryTokens.Count(q => valueTokens.Any(v => v.StartsWith(q, StringComparison.Ordinal) || v.IndexOf(q, StringComparison.Ordinal) >= 0));
            return covered == 0 ? 0 : 0.4 + (0.4 * covered / queryTokens.Count);
        }

        public static double ScoreName(string? name, string query)
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(query)) return 0;
            string value = name!.ToLowerInvariant();
            string needle = query.ToLowerInvariant();

            if (value == needle) return 1.0;
            if (value.StartsWith(needle, StringComparison.Ordinal)) return 0.9;

            var queryTokens = Tokenize(needle);
            var valueTokens = Tokenize(value);
            if (queryTokens.Count > 0)
            {
                int covered = queryTokens.Count(q => valueTokens.Any(v => v.StartsWith(q, StringComparison.Ordinal)));
                if (covered > 0) return 0.5 + (0.3 * covered / queryTokens.Count);
            }

            double similarity = Similarity(value, needle);
            return similarity >= 0.60 ? similarity * 0.8 : 0;
        }

        public static bool HasTokenOverlap(string? text, string query)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            var queryTokens = Tokenize(query.ToLowerInvariant());
            if (queryTokens.Count == 0) return false;
            var valueTokens = Tokenize(text!.ToLowerInvariant());
            return queryTokens.Any(q => valueTokens.Any(v => v.StartsWith(q, StringComparison.Ordinal) || v.IndexOf(q, StringComparison.Ordinal) >= 0));
        }

        public static double Similarity(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return 0;
            int distance = StringDistance.Levenshtein(left.ToLowerInvariant(), right.ToLowerInvariant());
            int max = Math.Max(left.Length, right.Length);
            return max == 0 ? 1.0 : 1.0 - ((double)distance / max);
        }

        private static List<string> Tokenize(string value)
        {
            string spaced = Regex.Replace(value ?? string.Empty, "([a-z0-9])([A-Z])", "$1 $2");
            return Regex.Split(spaced.ToLowerInvariant(), "[^a-z0-9]+").Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        }

        private Type[] BuildTypes()
        {
            var types = new List<Type>();
            foreach (Assembly assembly in _assemblies)
            {
                try { types.AddRange(assembly.GetTypes().Where(IsPublicType)); }
                catch (ReflectionTypeLoadException ex)
                {
                    types.AddRange(ex.Types.OfType<Type>().Where(IsPublicType));
                    string details = string.Join(" | ", ex.LoaderExceptions.Where(e => e != null).Select(e => e!.Message).Distinct(StringComparer.OrdinalIgnoreCase).Take(2));
                    _addWarning("Some types in " + (assembly.GetName().Name ?? "assembly") + " could not be loaded" + (details.Length > 0 ? ": " + details : "."));
                }
                catch (Exception ex) { _addWarning("Could not read types from " + (assembly.GetName().Name ?? "assembly") + ": " + ex.Message); }
            }

            return types.Where(t => t.FullName != null).GroupBy(t => t.FullName!, StringComparer.Ordinal).Select(g => g.First()).OrderBy(t => t.FullName, StringComparer.Ordinal).ToArray();
        }

        private static bool IsPublicType(Type type)
        {
            try { return type.IsPublic || type.IsNestedPublic; }
            catch (Exception caughtEx) { ExceptionTrace.Log("RevitApiCatalogIndex", caughtEx); return false; }
        }

        private Dictionary<string, List<Type>> BuildFullNameMap()
        {
            var map = new Dictionary<string, List<Type>>(StringComparer.OrdinalIgnoreCase);
            foreach (Type type in _types.Value)
            {
                if (type.FullName == null) continue;
                AddToMap(map, type.FullName, type);
                AddToMap(map, type.FullName.Replace('+', '.'), type);
            }
            return map;
        }

        private Dictionary<string, List<Type>> BuildSimpleNameMap()
        {
            var map = new Dictionary<string, List<Type>>(StringComparer.OrdinalIgnoreCase);
            foreach (Type type in _types.Value)
            {
                AddToMap(map, type.Name, type);
                int tick = type.Name.IndexOf('`');
                if (tick > 0) AddToMap(map, type.Name.Substring(0, tick), type);
            }
            return map;
        }

        private static void AddToMap(Dictionary<string, List<Type>> map, string key, Type type)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            if (!map.TryGetValue(key, out List<Type>? list)) { list = new List<Type>(); map[key] = list; }
            if (!list.Contains(type)) list.Add(type);
        }
    }
}
