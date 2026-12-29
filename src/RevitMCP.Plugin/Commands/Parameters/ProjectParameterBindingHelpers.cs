using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Plugin.Commands
{
    internal sealed class ExistingBindingEntry
    {
        public Definition Definition { get; set; } = null!;
        public ElementBinding Binding { get; set; } = null!;
        public string BindingKind { get; set; } = string.Empty;
        public Guid? Guid { get; set; }
    }

    internal sealed class ExistingBindingsSnapshot
    {
        public Dictionary<long, ExistingBindingEntry> ByDefId { get; } = new Dictionary<long, ExistingBindingEntry>();
        public Dictionary<Guid, ExistingBindingEntry> ByGuid { get; } = new Dictionary<Guid, ExistingBindingEntry>();
        public Dictionary<string, ExistingBindingEntry> ByName { get; } = new Dictionary<string, ExistingBindingEntry>(StringComparer.OrdinalIgnoreCase);

        public void Add(ExistingBindingEntry entry, long defId)
        {
            if (defId > 0) ByDefId[defId] = entry;
            if (entry.Guid.HasValue) ByGuid[entry.Guid.Value] = entry;
            if (!string.IsNullOrWhiteSpace(entry.Definition.Name) && !ByName.ContainsKey(entry.Definition.Name))
                ByName[entry.Definition.Name] = entry;
        }
    }

    internal static class ProjectParameterBindingHelpers
    {
        public static bool InsertBinding(Document doc, Definition def, ElementBinding binding, string? parameterGroup)
        {
#if REVIT_2024_OR_GREATER
            ForgeTypeId groupId = ResolveGroupTypeId(parameterGroup) ?? GroupTypeId.Data;
            return doc.ParameterBindings.Insert(def, binding, groupId);
#else
            BuiltInParameterGroup group = ResolveBuiltInParameterGroup(parameterGroup) ?? BuiltInParameterGroup.PG_DATA;
            return doc.ParameterBindings.Insert(def, binding, group);
#endif
        }

        public static bool ReInsertBinding(Document doc, Definition def, ElementBinding binding, string? parameterGroup)
        {
#if REVIT_2024_OR_GREATER
            ForgeTypeId groupId = !string.IsNullOrWhiteSpace(parameterGroup)
                ? (ResolveGroupTypeId(parameterGroup) ?? def.GetGroupTypeId())
                : def.GetGroupTypeId();
            return doc.ParameterBindings.ReInsert(def, binding, groupId);
#else
            BuiltInParameterGroup group = !string.IsNullOrWhiteSpace(parameterGroup)
                ? (ResolveBuiltInParameterGroup(parameterGroup) ?? def.ParameterGroup)
                : def.ParameterGroup;
            return doc.ParameterBindings.ReInsert(def, binding, group);
#endif
        }

        public static string? FormatParameterGroup(Definition def)
        {
#if REVIT_2024_OR_GREATER
            ForgeTypeId? gid = def.GetGroupTypeId();
            if (gid == null || gid.Empty()) return null;
            return GroupTypeIdToName.TryGetValue(gid.TypeId, out string? shortName) ? shortName : gid.TypeId;
#else
            return def.ParameterGroup.ToString();
#endif
        }

        public static string? FormatDataType(Definition def)
        {
#if REVIT_2019 || REVIT_2020 || REVIT_2021
            return def.ParameterType.ToString();
#else
            return def.GetDataType()?.TypeId;
#endif
        }

#if REVIT_2024_OR_GREATER
        private static readonly (Dictionary<string, ForgeTypeId> ByName, Dictionary<string, string> ByTypeId) GroupTypeIdMaps = BuildGroupTypeIdMaps();
        private static Dictionary<string, ForgeTypeId> NameToGroupTypeId => GroupTypeIdMaps.ByName;
        private static Dictionary<string, string> GroupTypeIdToName => GroupTypeIdMaps.ByTypeId;

        private static (Dictionary<string, ForgeTypeId> ByName, Dictionary<string, string> ByTypeId) BuildGroupTypeIdMaps()
        {
            var byName = new Dictionary<string, ForgeTypeId>(StringComparer.OrdinalIgnoreCase);
            var byTypeId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (PropertyInfo prop in typeof(GroupTypeId).GetProperties(BindingFlags.Public | BindingFlags.Static))
            {
                if (prop.PropertyType != typeof(ForgeTypeId)) continue;
                if (prop.GetValue(null) is not ForgeTypeId fti || fti.Empty()) continue;
                byName[prop.Name] = fti;
                if (!byTypeId.ContainsKey(fti.TypeId)) byTypeId[fti.TypeId] = prop.Name;
            }
            return (byName, byTypeId);
        }

        private static ForgeTypeId? ResolveGroupTypeId(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string s = raw!.Trim();
            if (NameToGroupTypeId.TryGetValue(s, out ForgeTypeId? direct)) return direct;
            if (s.IndexOf(':') > 0)
            {
                var custom = new ForgeTypeId(s);
                return custom.Empty() ? null : custom;
            }
            string normalized = s.StartsWith("PG_", StringComparison.OrdinalIgnoreCase) ? s.Substring(3) : s;
            normalized = normalized.Replace("_", string.Empty).Replace(" ", string.Empty);
            return NameToGroupTypeId.TryGetValue(normalized, out ForgeTypeId? fromPg) ? fromPg : null;
        }
#else
        private static BuiltInParameterGroup? ResolveBuiltInParameterGroup(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string s = raw!.Trim();
            if (Enum.TryParse(s, ignoreCase: true, out BuiltInParameterGroup parsed)) return parsed;
            if (s.IndexOf(':') > 0)
            {
                int colon = s.IndexOf(':');
                int dash = s.IndexOf('-', colon + 1);
                s = dash > colon ? s.Substring(colon + 1, dash - colon - 1) : s.Substring(colon + 1);
            }
            string snake = ToUpperSnakeCase(s);
            string pgCandidate = snake.StartsWith("PG_", StringComparison.Ordinal) ? snake : "PG_" + snake;
            return Enum.TryParse(pgCandidate, ignoreCase: true, out BuiltInParameterGroup fromShort) ? fromShort : (BuiltInParameterGroup?)null;
        }

        private static string ToUpperSnakeCase(string input)
        {
            var sb = new StringBuilder(input.Length + 8);
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if (c == ' ' || c == '-') { sb.Append('_'); continue; }
                if (i > 0 && char.IsUpper(c) && !char.IsUpper(input[i - 1]) && input[i - 1] != '_') sb.Append('_');
                sb.Append(char.ToUpperInvariant(c));
            }
            return sb.ToString();
        }
#endif

        public static List<Category> ResolveCategories(Document doc, List<string>? specs, List<WarningRecord> warnings)
        {
            var result = new List<Category>();
            if (specs == null || specs.Count == 0) return result;

            var seen = new HashSet<long>();
            foreach (string raw in specs)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string s = raw.Trim();

                if (string.Equals(s, "all_model", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (Category c in doc.Settings.Categories)
                    {
                        if (c != null && c.AllowsBoundParameters && c.CategoryType == CategoryType.Model && seen.Add(c.Id.ToLongId()))
                            result.Add(c);
                    }
                    continue;
                }

                Category? cat = TryResolveBindableCategory(doc, s);
                if (cat == null)
                {
                    warnings.Add(new WarningRecord
                    {
                        Severity = "Warning",
                        Message = $"Category '{s}' was not found or does not allow bound parameters (AllowsBoundParameters=false) — skipped."
                    });
                    continue;
                }

                if (seen.Add(cat.Id.ToLongId())) result.Add(cat);
            }

            return result;
        }

        public static Category? TryResolveBindableCategory(Document doc, string spec)
        {
            string s = spec.Trim();
            if (long.TryParse(s, out long rawId))
            {
                var bic = (BuiltInCategory)rawId;
                if (Enum.IsDefined(typeof(BuiltInCategory), bic))
                {
                    Category? c = Category.GetCategory(doc, bic);
                    if (c != null && c.AllowsBoundParameters) return c;
                }
            }

            if (Enum.TryParse(s, ignoreCase: true, out BuiltInCategory exactBic))
            {
                Category? c = Category.GetCategory(doc, exactBic);
                if (c != null && c.AllowsBoundParameters) return c;
            }
            if (!s.StartsWith("OST_", StringComparison.OrdinalIgnoreCase) &&
                Enum.TryParse("OST_" + s.Replace(" ", string.Empty), ignoreCase: true, out BuiltInCategory prefixedBic))
            {
                Category? c = Category.GetCategory(doc, prefixedBic);
                if (c != null && c.AllowsBoundParameters) return c;
            }

            foreach (Category c in doc.Settings.Categories)
            {
                if (c != null && c.AllowsBoundParameters && string.Equals(c.Name, s, StringComparison.OrdinalIgnoreCase))
                    return c;
            }
            return null;
        }

        public static ProjectCategoryRef ToCategoryRef(Category c)
        {
            long rawId = c.Id.ToLongId();
            var bic = (BuiltInCategory)rawId;
            return new ProjectCategoryRef
            {
                CategoryId = rawId,
                Name = c.Name ?? string.Empty,
                BuiltInCategory = Enum.IsDefined(typeof(BuiltInCategory), bic) ? bic.ToString() : null
            };
        }

        public static ExistingBindingsSnapshot SnapshotExistingBindings(Document doc, Dictionary<long, SharedParameterElement> spById)
        {
            var snap = new ExistingBindingsSnapshot();
            var iter = doc.ParameterBindings.ForwardIterator();
            iter.Reset();
            while (iter.MoveNext())
            {
                if (iter.Key is not Definition def || iter.Current is not ElementBinding b) continue;
                long defId = def is InternalDefinition idef ? idef.Id.ToLongId() : -1L;
                spById.TryGetValue(defId, out var sp);
                snap.Add(new ExistingBindingEntry { Definition = def, Binding = b, BindingKind = b is InstanceBinding ? "instance" : "type", Guid = sp?.GuidValue }, defId);
            }
            return snap;
        }

        public static bool TryFindExistingBinding(ExistingBindingsSnapshot snap, string? guidStr, string? name, out ExistingBindingEntry? entry)
        {
            Guid? g = ProjectParameterSharedFileService.TryParseGuid(guidStr);
            if (g.HasValue && snap.ByGuid.TryGetValue(g.Value, out entry)) return true;
            if (!string.IsNullOrWhiteSpace(name) && snap.ByName.TryGetValue(name!.Trim(), out entry)) return true;
            entry = null;
            return false;
        }

        public static bool TryFindUnboundShared(
            Dictionary<Guid, SharedParameterElement> byGuid, Dictionary<string, SharedParameterElement> byName,
            string? guidStr, string? name, out SharedParameterElement? sp)
        {
            Guid? g = ProjectParameterSharedFileService.TryParseGuid(guidStr);
            if (g.HasValue && byGuid.TryGetValue(g.Value, out sp)) return true;
            if (!string.IsNullOrWhiteSpace(name) && byName.TryGetValue(name!.Trim(), out sp)) return true;
            sp = null;
            return false;
        }

        public static InternalDefinition? FindInternalDefinitionByName(Document doc, string name)
        {
            var iter = doc.ParameterBindings.ForwardIterator();
            iter.Reset();
            while (iter.MoveNext())
            {
                if (iter.Key is InternalDefinition idef && string.Equals(idef.Name, name, StringComparison.OrdinalIgnoreCase))
                    return idef;
            }
            return null;
        }

        public static CategorySet CopyCategorySet(Application app, CategorySet source, out HashSet<long> ids)
        {
            var copy = app.Create.NewCategorySet();
            ids = new HashSet<long>();
            foreach (Category c in source)
            {
                if (c != null && ids.Add(c.Id.ToLongId())) copy.Insert(c);
            }
            return copy;
        }

        public static bool TrySetVariesAcrossGroups(Document doc, InternalDefinition idef, bool value, List<WarningRecord> warnings)
        {
            try
            {
                if (idef.VariesAcrossGroups == value) return false;
                idef.SetAllowVaryBetweenGroups(doc, value);
                return true;
            }
            catch (Exception ex)
            {
                warnings.Add(new WarningRecord { Severity = "Warning", Message = $"Could not set VariesAcrossGroups={value} on '{idef.Name}': {ex.Message}" });
                return false;
            }
        }

        public static List<ProjectParameterBindingItem> BuildItemList(ManageProjectParametersRequest req)
        {
            if (req.Items != null && req.Items.Count > 0) return req.Items;
            if (!string.IsNullOrWhiteSpace(req.Name) || !string.IsNullOrWhiteSpace(req.Guid))
            {
                return new List<ProjectParameterBindingItem>
                {
                    new ProjectParameterBindingItem
                    {
                        Name = req.Name, Guid = req.Guid, GroupName = req.GroupName, BindingKind = req.BindingKind,
                        Categories = req.Categories, AddCategories = req.AddCategories, RemoveCategories = req.RemoveCategories,
                        SetCategories = req.SetCategories, ParameterGroup = req.ParameterGroup,
                        VariesAcrossGroups = req.VariesAcrossGroups, MergeCategories = req.MergeCategories
                    }
                };
            }
            return new List<ProjectParameterBindingItem>();
        }

        public static string? NormalizeBindingKind(string raw)
        {
            string s = raw.Trim().ToLowerInvariant();
            if (s == "instance" || s == "экземпляр") return "instance";
            if (s == "type" || s == "тип") return "type";
            return null;
        }
    }
}
