using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using RevitMCP.Shared.Diagnostics;

namespace RevitMCP.Shared.Introspection
{
    /// <summary>
    /// Read-only reflection catalog over the Revit API assemblies of the running process.
    /// Deliberately assembly-agnostic so it can be unit tested without Revit.
    /// </summary>
    public sealed class RevitApiCatalog
    {
        private const int MaxExceptionChars = 600;

        private readonly string[] _xmlDocPaths;
        private readonly string _revitVersion;
        private readonly ConcurrentBag<string> _warnings = new ConcurrentBag<string>();
        private readonly RevitApiCatalogIndex _index;
        private readonly Lazy<ApiXmlDocIndex> _docs;

        private sealed class ScoredEntry
        {
            public ScoredEntry(ApiEntry entry, double score) { Entry = entry; Score = score; }
            public ApiEntry Entry { get; }
            public double Score { get; }
        }

        public RevitApiCatalog(IEnumerable<Assembly> assemblies, IEnumerable<string>? xmlDocPaths, string revitVersion)
        {
            if (assemblies == null) throw new ArgumentNullException(nameof(assemblies));

            Assembly[] uniqueAssemblies = assemblies
                .Where(a => a != null)
                .GroupBy(a => a.FullName ?? a.GetName().Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToArray();

            _xmlDocPaths = (xmlDocPaths ?? Enumerable.Empty<string>())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            _revitVersion = revitVersion ?? string.Empty;
            _index = new RevitApiCatalogIndex(uniqueAssemblies, AddWarning);
            _docs = new Lazy<ApiXmlDocIndex>(() => RevitApiXmlDocReader.BuildDocs(_xmlDocPaths, AddWarning), isThreadSafe: true);

            Assemblies = uniqueAssemblies
                .Select(a => new ApiAssemblyInfo
                {
                    Name = a.GetName().Name ?? string.Empty,
                    Version = a.GetName().Version?.ToString() ?? string.Empty,
                    XmlDoc = RevitApiCatalogIndex.FindXmlDocFor(a) != null
                })
                .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            XmlDocsAvailable = _xmlDocPaths.Any(File.Exists);
        }

        public string RevitVersion => _revitVersion;
        public bool XmlDocsAvailable { get; }
        public List<ApiAssemblyInfo> Assemblies { get; }

        public ApiLookupResult Lookup(ApiLookupRequest request)
        {
            var sw = Stopwatch.StartNew();
            var result = new ApiLookupResult { RevitVersion = _revitVersion, Assemblies = Assemblies, XmlDocs = XmlDocsAvailable };

            if (request == null)
            {
                result.Warnings = new List<string> { "Request is empty." };
                result.ElapsedMs = sw.ElapsedMilliseconds;
                return result;
            }

            string kind = RevitApiCatalogIndex.NormalizeKind(request.Kind);
            string rawQuery = (request.Query ?? string.Empty).Trim();
            if (rawQuery.Length == 0)
            {
                result.Warnings = new List<string> { "Query is empty. Pass a type name, 'Type.Member', or API keywords." };
                result.ElapsedMs = sw.ElapsedMilliseconds;
                return result;
            }

            int limit = Math.Max(1, Math.Min(request.Limit <= 0 ? 10 : request.Limit, 100));
            int offset = Math.Max(0, request.Offset);

            int? requestedParamCount = null;
            List<string>? requestedParamTypes = null;
            string query = rawQuery;
            int paren = rawQuery.IndexOf('(');
            if (paren > 0)
            {
                requestedParamCount = RevitApiXmlDocReader.CountParameters(rawQuery.Substring(paren));
                requestedParamTypes = RevitApiXmlDocReader.ParseParameterTypes(rawQuery.Substring(paren));
                query = rawQuery.Substring(0, paren).Trim();
            }
            query = query.Trim().TrimEnd('.');

            var matches = new List<ApiEntry>();
            var candidates = new List<ApiCandidate>();
            var exactTypes = _index.ResolveTypes(query);

            if (exactTypes.Count == 1)
            {
                Type type = exactTypes[0];
                if (RevitApiCatalogIndex.KindAllowsType(kind)) matches.Add(CreateTypeEntry(type, request.IncludeDocs));
                if (kind != "any" && RevitApiCatalogIndex.KindAllowsMember(kind))
                    AddMembers(type, null, kind, requestedParamCount, requestedParamTypes, request.IncludeInherited, request.IncludeDocs, matches, candidates);
            }
            else if (exactTypes.Count > 1)
            {
                AddTypeCandidates(exactTypes, "ambiguous simple name; use the full name", candidates);
            }
            else
            {
                bool handled = false;
                int lastDot = query.LastIndexOf('.');
                if (lastDot > 0 && lastDot < query.Length - 1)
                {
                    var types = _index.ResolveTypes(query.Substring(0, lastDot));
                    if (types.Count == 1)
                    {
                        handled = true;
                        AddMembers(types[0], query.Substring(lastDot + 1), kind, requestedParamCount, requestedParamTypes, request.IncludeInherited, request.IncludeDocs, matches, candidates);
                    }
                    else if (types.Count > 1)
                    {
                        handled = true;
                        AddTypeCandidates(types, "ambiguous type name in 'Type.Member'; use the full type name", candidates);
                    }
                }
                if (!handled) Search(query, kind, request.IncludeInherited, request.IncludeDocs, matches, candidates);
            }

            if (!request.IncludeObsolete) matches.RemoveAll(m => !string.IsNullOrWhiteSpace(m.Obsolete));
            matches.RemoveAll(m => !RevitApiCatalogIndex.KindAllows(kind, m.Kind));

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            matches = matches.Where(m => seen.Add((m.Type ?? string.Empty) + "|" + (m.Member ?? string.Empty) + "|" + (m.Signature ?? string.Empty))).ToList();

            if (matches.Count == 0 && candidates.Count == 0)
                result.Warnings = new List<string> { "No match for '" + rawQuery + "'. Try the exact API name (for example 'Wall.Create') or a shorter type name." };

            result.Truncated = matches.Count > offset + limit;
            result.Matches = matches.Skip(offset).Take(limit).ToList();
            if (candidates.Count > 0)
                result.Candidates = candidates.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).Take(20).ToList();

            var warnings = _warnings.ToList();
            if (warnings.Count > 0)
                result.Warnings = (result.Warnings ?? new List<string>()).Concat(warnings).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            result.ElapsedMs = sw.ElapsedMilliseconds;
            return result;
        }

        private void AddMembers(
            Type type, string? memberName, string kind, int? requestedParamCount, List<string>? requestedParamTypes,
            bool includeInherited, bool includeDocs, List<ApiEntry> matches, List<ApiCandidate> candidates)
        {
            var members = _index.GetMembers(type, includeInherited);
            if (!string.IsNullOrWhiteSpace(memberName))
            {
                string requestedName = RevitApiCatalogFormatter.StripAccessorPrefix(memberName!);
                var exact = members.Where(m => string.Equals(RevitApiCatalogFormatter.MemberDisplayName(m), requestedName, StringComparison.OrdinalIgnoreCase)).ToList();
                if (exact.Count == 0) { SuggestMembers(members, requestedName, candidates); return; }
                members = exact;
            }

            foreach (var member in members)
            {
                if (!RevitApiCatalogIndex.KindAllows(kind, RevitApiCatalogFormatter.MemberKind(member))) continue;
                if (requestedParamCount.HasValue && RevitApiCatalogFormatter.GetParameterCount(member) != requestedParamCount.Value) continue;
                if (requestedParamTypes != null && requestedParamTypes.Count > 0 &&
                    !RevitApiXmlDocReader.ParameterTypesMatch(RevitApiCatalogFormatter.GetParameters(member), requestedParamTypes)) continue;

                matches.Add(CreateMemberEntry(type, member, member.DeclaringType != null && member.DeclaringType != type, includeDocs));
            }
        }

        private void Search(string query, string kind, bool includeInherited, bool includeDocs, List<ApiEntry> matches, List<ApiCandidate> candidates)
        {
            var scored = new List<ScoredEntry>();
            bool allowType = RevitApiCatalogIndex.KindAllowsType(kind);
            bool allowMember = RevitApiCatalogIndex.KindAllowsMember(kind);
            Type[] types = _index.Types;

            if (allowType)
            {
                foreach (Type type in types)
                {
                    double score = Math.Max(RevitApiCatalogIndex.ScoreText(type.Name, query), RevitApiCatalogIndex.ScoreText((type.FullName ?? type.Name).Replace('+', '.'), query) * 0.9);
                    if (score < 0.50) continue;
                    scored.Add(new ScoredEntry(CreateTypeEntry(type, includeDocs), score));
                    if (scored.Count >= 400) break;
                }
            }

            if (allowType && query.IndexOf('.') > 0)
            {
                string prefix = query + ".";
                foreach (Type type in types)
                {
                    if ((type.FullName ?? string.Empty).Replace('+', '.').StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        scored.Add(new ScoredEntry(CreateTypeEntry(type, includeDocs), 0.85));
                        if (scored.Count >= 400) break;
                    }
                }
            }

            if (allowMember)
            {
                foreach (Type type in types)
                {
                    if (!RevitApiCatalogIndex.HasTokenOverlap((type.FullName ?? type.Name).Replace('+', '.'), query) &&
                        !RevitApiCatalogIndex.HasTokenOverlap(type.Name, query)) continue;

                    foreach (MemberInfo member in _index.GetMembers(type, includeInherited))
                    {
                        if (!RevitApiCatalogIndex.KindAllows(kind, RevitApiCatalogFormatter.MemberKind(member))) continue;
                        double score = RevitApiCatalogIndex.ScoreName(RevitApiCatalogFormatter.MemberDisplayName(member), query);
                        if (score < 0.50) continue;
                        scored.Add(new ScoredEntry(CreateMemberEntry(type, member, member.DeclaringType != type, includeDocs), score * 0.95));
                        if (scored.Count >= 800) break;
                    }
                    if (scored.Count >= 800) break;
                }
            }

            if (includeDocs && allowMember && scored.Count < 20 && XmlDocsAvailable && query.IndexOf(' ') > 0)
            {
                foreach (ApiXmlDocEntry doc in _docs.Value.All)
                {
                    if (string.IsNullOrWhiteSpace(doc.Summary)) continue;
                    double score = RevitApiCatalogIndex.ScoreText(doc.Summary, query);
                    if (score < 0.55) continue;
                    foreach (ApiEntry entry in ResolveDocEntry(doc))
                        if (RevitApiCatalogIndex.KindAllows(kind, entry.Kind)) scored.Add(new ScoredEntry(entry, score * 0.9));
                    if (scored.Count >= 200) break;
                }
            }

            foreach (ScoredEntry entry in scored.OrderByDescending(s => s.Score).ThenBy(s => s.Entry.Type, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Entry.Member, StringComparer.OrdinalIgnoreCase))
                matches.Add(entry.Entry);

            if (matches.Count == 0) SuggestSimilarNames(query, types, candidates);
        }

        private IEnumerable<ApiEntry> ResolveDocEntry(ApiXmlDocEntry doc)
        {
            string lookup = doc.LookupName;
            if (lookup.Length < 3 || lookup[1] != ':') yield break;

            char kind = lookup[0];
            string rest = lookup.Substring(2);
            string typeName, memberName = string.Empty;

            if (kind == 'T') typeName = rest;
            else
            {
                int dot = rest.LastIndexOf('.');
                if (dot <= 0) yield break;
                typeName = rest.Substring(0, dot);
                memberName = rest.Substring(dot + 1);
            }

            var types = _index.ResolveTypes(typeName);
            if (types.Count != 1) yield break;

            Type type = types[0];
            if (kind == 'T') { yield return CreateTypeEntry(type); yield break; }

            foreach (MemberInfo member in _index.GetMembers(type, includeInherited: true))
            {
                if (!string.Equals(RevitApiCatalogFormatter.MemberDisplayName(member), memberName, StringComparison.OrdinalIgnoreCase)) continue;
                if (doc.ParameterCount.HasValue && RevitApiCatalogFormatter.GetParameterCount(member) != doc.ParameterCount.Value) continue;
                yield return CreateMemberEntry(type, member, member.DeclaringType != type);
            }
        }

        private ApiEntry CreateTypeEntry(Type type, bool includeDocs = true)
        {
            ApiXmlDocEntry? doc = includeDocs && XmlDocsAvailable ? RevitApiXmlDocReader.FindDoc(_docs.Value, type) : null;
            var entry = new ApiEntry
            {
                Type = RevitApiCatalogFormatter.DisplayType(type),
                Kind = RevitApiCatalogFormatter.TypeKind(type),
                Signature = RevitApiCatalogFormatter.FormatTypeDeclaration(type),
                Summary = doc?.Summary,
                Remarks = doc?.Remarks,
                Obsolete = RevitApiCatalogFormatter.GetObsolete(type),
                Documented = doc != null,
                BaseType = type.BaseType != null && type.BaseType.FullName != "System.Object" ? RevitApiCatalogFormatter.TypeName(type.BaseType) : null
            };

            try
            {
                var interfaces = type.GetInterfaces().Where(i => i != null).Select(RevitApiCatalogFormatter.TypeName).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList();
                if (interfaces.Count > 0) entry.Interfaces = interfaces;
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("RevitApiCatalog", caughtEx); }

            if (type.IsEnum)
            {
                List<ApiEnumValue> values = RevitApiCatalogIndex.ReadEnumValues(type);
                entry.EnumValues = values.Count > 100 ? values.Take(100).ToList() : values;
                entry.EnumValuesTruncated = values.Count > 100;
            }
            return entry;
        }

        private ApiEntry CreateMemberEntry(Type owner, MemberInfo member, bool inherited, bool includeDocs = true)
        {
            ApiXmlDocEntry? doc = includeDocs && XmlDocsAvailable ? RevitApiXmlDocReader.FindDoc(_docs.Value, member) : null;
            var entry = new ApiEntry
            {
                Type = RevitApiCatalogFormatter.DisplayType(owner),
                Member = RevitApiCatalogFormatter.MemberDisplayName(member),
                Kind = RevitApiCatalogFormatter.MemberKind(member),
                Signature = RevitApiCatalogFormatter.FormatMember(member),
                Summary = doc?.Summary,
                Remarks = doc?.Remarks,
                Obsolete = RevitApiCatalogFormatter.GetObsolete(member),
                Documented = doc != null,
                Inherited = inherited
            };

            ParameterInfo[] parameters = RevitApiCatalogFormatter.GetParameters(member);
            if (parameters.Length > 0)
            {
                entry.Parameters = parameters.Select(p =>
                {
                    var apiParam = new ApiParameter
                    {
                        Name = p.Name ?? string.Empty,
                        Type = RevitApiCatalogFormatter.TypeName(p.ParameterType),
                        Optional = p.IsOptional,
                        Params = RevitApiCatalogFormatter.IsParamArray(p),
                        Out = p.IsOut,
                        Ref = p.ParameterType.IsByRef && !p.IsOut,
                        Default = p.HasDefaultValue ? RevitApiCatalogFormatter.FormatDefaultValue(p.DefaultValue) : null
                    };
                    if (doc != null && !string.IsNullOrWhiteSpace(p.Name) && doc.Parameters.TryGetValue(p.Name!, out string? desc))
                        apiParam.Description = RevitApiCatalogFormatter.Truncate(desc, 300);
                    return apiParam;
                }).ToList();
            }

            if (member is MethodInfo && doc != null && !string.IsNullOrWhiteSpace(doc.Returns)) entry.Returns = doc.Returns;
            else if (member is PropertyInfo && doc != null)
                entry.Returns = !string.IsNullOrWhiteSpace(doc.Returns) ? doc.Returns : (!string.IsNullOrWhiteSpace(doc.Value) ? doc.Value : null);

            if (doc != null && doc.Exceptions.Count > 0)
                entry.Exceptions = doc.Exceptions.Select(e => new ApiExceptionDoc { Type = RevitApiCatalogFormatter.ShortCref(e.Key), When = RevitApiCatalogFormatter.Truncate(e.Value, MaxExceptionChars) }).ToList();

            return entry;
        }

        private static void SuggestMembers(IEnumerable<MemberInfo> members, string requested, List<ApiCandidate> candidates)
        {
            foreach (var member in members)
            {
                string name = RevitApiCatalogFormatter.MemberDisplayName(member);
                if (RevitApiCatalogIndex.Similarity(name, requested) < 0.60) continue;
                candidates.Add(new ApiCandidate
                {
                    Name = (member.DeclaringType != null ? RevitApiCatalogFormatter.DisplayType(member.DeclaringType) + "." : string.Empty) + name,
                    Kind = RevitApiCatalogFormatter.MemberKind(member),
                    Reason = "member not found; did you mean '" + name + "'?"
                });
            }
        }

        private static void AddTypeCandidates(IEnumerable<Type> types, string reason, List<ApiCandidate> candidates)
        {
            foreach (Type type in types.Take(30))
                candidates.Add(new ApiCandidate { Name = RevitApiCatalogFormatter.DisplayType(type), Kind = RevitApiCatalogFormatter.TypeKind(type), Reason = reason });
        }

        private static void SuggestSimilarNames(string query, IEnumerable<Type> types, List<ApiCandidate> candidates)
        {
            int added = 0;
            foreach (Type type in types)
            {
                if (RevitApiCatalogIndex.Similarity(type.Name, query) < 0.60) continue;
                candidates.Add(new ApiCandidate { Name = RevitApiCatalogFormatter.DisplayType(type), Kind = RevitApiCatalogFormatter.TypeKind(type), Reason = "no exact match; similar type name" });
                if (++added >= 10) return;
            }
        }

        private void AddWarning(string message) { if (!string.IsNullOrWhiteSpace(message)) _warnings.Add(message); }
    }
}
