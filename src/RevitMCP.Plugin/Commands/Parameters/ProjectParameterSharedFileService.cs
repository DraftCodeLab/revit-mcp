using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;

namespace RevitMCP.Plugin.Commands
{
    internal static class ProjectParameterSharedFileService
    {
        public static ManageProjectParametersResult InspectSharedFile(
            Document doc,
            Application app,
            ManageProjectParametersRequest req,
            ManageProjectParametersResult result)
        {
            var spById = CollectSharedParameterElementsById(doc);
            var projectGuids = new HashSet<Guid>(spById.Values.Select(e => e.GuidValue));
            var boundGuids = CollectBoundSharedGuids(doc, spById);

            Guid? filterGuid = TryParseGuid(req.Guid);
            string? groupFilter = string.IsNullOrWhiteSpace(req.GroupFilter) ? null : req.GroupFilter!.Trim();
            string? nameFilter = string.IsNullOrWhiteSpace(req.NameFilter) ? null : req.NameFilter!.Trim();

            return WithSharedParameterFileReadOnly(app, req.SharedParametersFile, (defFile, effectivePath) =>
            {
                result.SharedParametersFile = effectivePath;
                if (defFile == null)
                {
                    return Fail(result, $"Shared parameters file could not be opened: '{effectivePath}'.");
                }

                var groups = new List<string>();
                var defs = new List<SharedFileDefinitionInfo>();

                foreach (DefinitionGroup group in defFile.Groups)
                {
                    groups.Add(group.Name);
                    if (groupFilter != null && !MatchesFilter(group.Name, groupFilter)) continue;

                    foreach (Definition d in group.Definitions)
                    {
                        if (d is not ExternalDefinition ed) continue;
                        if (filterGuid.HasValue && ed.GUID != filterGuid.Value) continue;
                        if (nameFilter != null && !MatchesFilter(ed.Name, nameFilter)) continue;

                        defs.Add(new SharedFileDefinitionInfo
                        {
                            Name = ed.Name,
                            GroupName = group.Name,
                            Guid = ed.GUID.ToString(),
                            DataType = ProjectParameterBindingHelpers.FormatDataType(ed),
                            Description = string.IsNullOrEmpty(ed.Description) ? null : ed.Description,
                            Visible = ed.Visible,
                            UserModifiable = ed.UserModifiable,
                            AlreadyInProject = projectGuids.Contains(ed.GUID),
                            AlreadyBound = boundGuids.Contains(ed.GUID)
                        });
                    }
                }

                groups.Sort(StringComparer.OrdinalIgnoreCase);
                defs.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

                int limit = req.Limit <= 0 ? 200 : Math.Min(req.Limit, 1000);
                result.SharedFileGroups = groups;
                result.TotalCount = defs.Count;
                result.Truncated = defs.Count > limit;
                result.SharedFileDefinitions = result.Truncated ? defs.Take(limit).ToList() : defs;
                result.ReturnedCount = result.SharedFileDefinitions.Count;
                result.Success = true;
                result.Message = $"Read {result.TotalCount} shared parameter definition(s) across {groups.Count} group(s) from '{Path.GetFileName(effectivePath)}'.";
                return result;
            });
        }

        public static ManageProjectParametersResult WithSharedParameterFileReadOnly(
            Application app,
            string? overridePath,
            Func<DefinitionFile?, string?, ManageProjectParametersResult> body)
        {
            string? prevPath = app.SharedParametersFilename;
            bool changed = false;
            string effectivePath = !string.IsNullOrWhiteSpace(overridePath) ? overridePath!.Trim() : (prevPath ?? string.Empty);

            if (string.IsNullOrWhiteSpace(effectivePath) || !File.Exists(effectivePath))
            {
                return body(null, effectivePath);
            }

            try
            {
                if (!string.IsNullOrWhiteSpace(overridePath) &&
                    !string.Equals(prevPath, effectivePath, StringComparison.OrdinalIgnoreCase))
                {
                    app.SharedParametersFilename = effectivePath;
                    changed = true;
                }

                DefinitionFile? defFile = app.OpenSharedParameterFile();
                return body(defFile, effectivePath);
            }
            finally
            {
                if (changed)
                {
                    try { app.SharedParametersFilename = prevPath ?? string.Empty; }
                    catch (Exception caughtEx) { ExceptionTrace.Log("ProjectParameterSharedFileService", caughtEx); }
                }
            }
        }

        public static ExternalDefinition? FindInSharedFile(
            DefinitionFile defFile,
            string? guidStr,
            string? name,
            string? groupName,
            out string? error)
        {
            error = null;
            Guid? targetGuid = TryParseGuid(guidStr);
            var matches = new List<ExternalDefinition>();

            foreach (DefinitionGroup g in defFile.Groups)
            {
                if (!string.IsNullOrWhiteSpace(groupName) &&
                    !string.Equals(g.Name, groupName!.Trim(), StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (Definition d in g.Definitions)
                {
                    if (d is not ExternalDefinition ed) continue;
                    if (targetGuid.HasValue)
                    {
                        if (ed.GUID == targetGuid.Value) return ed;
                    }
                    else if (!string.IsNullOrWhiteSpace(name) &&
                             string.Equals(ed.Name, name!.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        matches.Add(ed);
                    }
                }
            }

            if (matches.Count == 1) return matches[0];
            if (matches.Count > 1)
            {
                error = $"Multiple shared parameters named '{name}' found in FOP ({matches.Count} matches). Disambiguate with 'guid' or 'groupName'.";
            }
            return null;
        }

        public static Dictionary<long, SharedParameterElement> CollectSharedParameterElementsById(Document doc)
        {
            var dict = new Dictionary<long, SharedParameterElement>();
            foreach (SharedParameterElement sp in new FilteredElementCollector(doc).OfClass(typeof(SharedParameterElement)).Cast<SharedParameterElement>())
            {
                dict[sp.Id.ToLongId()] = sp;
            }
            return dict;
        }

        public static HashSet<Guid> CollectBoundSharedGuids(Document doc, Dictionary<long, SharedParameterElement> spById)
        {
            var bound = new HashSet<Guid>();
            var iter = doc.ParameterBindings.ForwardIterator();
            iter.Reset();
            while (iter.MoveNext())
            {
                if (iter.Key is InternalDefinition idef && spById.TryGetValue(idef.Id.ToLongId(), out var sp))
                    bound.Add(sp.GuidValue);
            }
            return bound;
        }

        public static Guid? TryParseGuid(string? raw)
            => string.IsNullOrWhiteSpace(raw) ? (Guid?)null : (Guid.TryParse(raw!.Trim(), out Guid g) ? g : null);

        public static bool MatchesFilter(string value, string filter)
        {
            if (string.IsNullOrEmpty(value)) return false;
            string f = filter.Trim();
            if (f.Contains("*"))
            {
                string pattern = "^" + Regex.Escape(f).Replace("\\*", ".*") + "$";
                return Regex.IsMatch(value, pattern, RegexOptions.IgnoreCase);
            }
            return value.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static ManageProjectParametersResult Fail(ManageProjectParametersResult result, string message)
        {
            result.Success = false;
            result.ErrorMessage = message;
            return result;
        }
    }
}
