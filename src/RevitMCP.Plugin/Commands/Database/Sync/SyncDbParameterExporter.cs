using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;

namespace RevitMCP.Plugin.Commands
{
    internal sealed class CachedParamDef
    {
        public long ParamId;
        public StorageType StorageType;
#if REVIT_2019 || REVIT_2020
        public DisplayUnitType? DisplayUnit;
#else
        public ForgeTypeId? UnitTypeId;
#endif
    }

    internal sealed class ParamExportContext
    {
        public readonly Dictionary<long, CachedParamDef> ParamDefs = new Dictionary<long, CachedParamDef>();
        public readonly Dictionary<string, long> GuidToParamId = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<long, bool> ParamIdAllowed = new Dictionary<long, bool>();
        public readonly HashSet<long> SeenOnElement = new HashSet<long>();
        public readonly List<Func<string, bool>>? NameMatchers;
        public int ParamDefCount;
        public int ParameterCount;

        public ParamExportContext(List<string>? normalizedPatterns)
        {
            NameMatchers = SyncDbParameterExporter.BuildWildcardMatchers(normalizedPatterns);
        }

        public bool IsParamAllowed(long effectiveParamId, string? name)
        {
            if (NameMatchers == null) return true;
            if (ParamIdAllowed.TryGetValue(effectiveParamId, out bool allowed)) return allowed;

            bool matched = SyncDbParameterExporter.MatchesAny(NameMatchers, name);
            ParamIdAllowed[effectiveParamId] = matched;
            return matched;
        }
    }

    internal static class SyncDbParameterExporter
    {
        public static List<Func<string, bool>>? BuildWildcardMatchers(List<string>? patterns)
        {
            if (patterns == null || patterns.Count == 0) return null;
            var matchers = new List<Func<string, bool>>(patterns.Count);
            foreach (string pattern in patterns)
            {
                if (pattern.IndexOf('*') >= 0 || pattern.IndexOf('?') >= 0)
                {
                    string regexPattern = "^" + Regex.Escape(pattern)
                        .Replace("\\*", ".*")
                        .Replace("\\?", ".") + "$";
                    var regex = new Regex(regexPattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
                    matchers.Add(name => regex.IsMatch(name));
                }
                else
                {
                    string exact = pattern;
                    matchers.Add(name => string.Equals(name, exact, StringComparison.OrdinalIgnoreCase));
                }
            }
            return matchers;
        }

        public static bool MatchesAny(List<Func<string, bool>>? matchers, string? value)
        {
            if (matchers == null) return true;
            if (string.IsNullOrEmpty(value)) return false;
            for (int i = 0; i < matchers.Count; i++)
            {
                if (matchers[i](value!)) return true;
            }
            return false;
        }

        public static void ExportElementParameters(
            Element elem,
            Units docUnits,
            int linkOrdinal,
            StreamWriter writer,
            JsonSerializerOptions jsonOptions,
            ParamExportContext ctx)
        {
            // PropertySetElement (Material Assets) can trigger native AccessViolationException
            // on Parameter.StorageType in Revit 2019-2020 (issue #38).
            if (elem is PropertySetElement) return;

            ctx.SeenOnElement.Clear();

            ParameterSet? paramSet;
            try
            {
                paramSet = elem.Parameters;
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("SyncDbParameterExporter", caughtEx);
                return;
            }

            if (paramSet == null) return;

            foreach (Parameter param in paramSet)
            {
                if (param == null) continue;
                try
                {
                    StorageType st = param.StorageType;
                    if (st == StorageType.None) continue;

                    Definition? def = param.Definition;
                    if (def == null) continue;

                    long rawParamId = param.Id.ToLongId();
                    long paramId = rawParamId;
                    string? sharedGuid = null;

                    if (linkOrdinal > 0 && rawParamId > 0)
                    {
                        if (param.IsShared)
                        {
                            try { sharedGuid = param.GUID.ToString("D"); } catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbParameterExporter", caughtEx); }
                        }

                        if (!string.IsNullOrEmpty(sharedGuid) && ctx.GuidToParamId.TryGetValue(sharedGuid!, out long existingId))
                        {
                            paramId = existingId;
                        }
                        else
                        {
                            // Avoid positive local Parameter.Id collisions between host and linked RVT documents
                            paramId = ((long)linkOrdinal << 32) | (uint)rawParamId;
                        }
                    }

                    if (!ctx.SeenOnElement.Add(paramId)) continue;

                    if (!ctx.IsParamAllowed(paramId, def.Name)) continue;

                    if (!ctx.ParamDefs.TryGetValue(paramId, out CachedParamDef? cachedDef))
                    {
                        cachedDef = EmitParamDef(param, def, paramId, sharedGuid, st, docUnits, writer, jsonOptions, ctx);
                        ctx.ParamDefs[paramId] = cachedDef;
                    }

                    string? valueText = null;
                    double? valueNum = null;
                    long? valueElementId = null;
                    bool hasValue = param.HasValue;

                    switch (st)
                    {
                        case StorageType.String:
                            if (hasValue)
                            {
                                valueText = param.AsString();
                                if (valueText == null)
                                {
                                    valueText = SafeAsValueString(param);
                                }
                            }
                            break;

                        case StorageType.Integer:
                            if (hasValue)
                            {
                                int intVal = param.AsInteger();
                                valueNum = intVal;
                                valueText = SafeAsValueString(param) ?? intVal.ToString(CultureInfo.InvariantCulture);
                            }
                            break;

                        case StorageType.Double:
                            if (hasValue)
                            {
                                double rawVal = param.AsDouble();
                                double converted = ConvertFromInternal(rawVal, cachedDef);
                                if (!double.IsNaN(converted) && !double.IsInfinity(converted))
                                {
                                    valueNum = converted;
                                }
                                valueText = SafeAsValueString(param);
                            }
                            break;

                        case StorageType.ElementId:
                            if (hasValue)
                            {
                                ElementId eid = param.AsElementId();
                                long idLong = eid != null ? eid.ToLongId() : -1L;
                                if (idLong != -1L)
                                {
                                    valueElementId = idLong;
                                }
                                valueText = SafeAsValueString(param);
                            }
                            break;
                    }

                    // UniqueId omitted intentionally: record attaches to the immediately preceding "el" record.
                    var pRec = new ModelDbDumpRecord
                    {
                        Kind = "p",
                        ParamId = paramId,
                        ValueText = valueText,
                        ValueNum = valueNum,
                        ValueElementId = valueElementId,
                        IsReadOnly = param.IsReadOnly
                    };
                    writer.WriteLine(JsonSerializer.Serialize(pRec, jsonOptions));
                    ctx.ParameterCount++;
                }
                catch (Exception caughtEx)
                {
                    ExceptionTrace.Log("SyncDbParameterExporter", caughtEx);
                    // Skip broken individual parameters rather than aborting the whole DB export.
                }
            }
        }

        private static CachedParamDef EmitParamDef(
            Parameter param,
            Definition def,
            long paramId,
            string? precomputedGuid,
            StorageType st,
            Units docUnits,
            StreamWriter writer,
            JsonSerializerOptions jsonOptions,
            ParamExportContext ctx)
        {
            var cached = new CachedParamDef
            {
                ParamId = paramId,
                StorageType = st
            };

            string? guid = precomputedGuid;
            if (guid == null && param.IsShared)
            {
                try
                {
                    guid = param.GUID.ToString("D");
                }
                catch (Exception caughtEx)
                {
                    ExceptionTrace.Log("SyncDbParameterExporter", caughtEx);
                    // Non-fatal
                }
            }

            if (!string.IsNullOrEmpty(guid) && !ctx.GuidToParamId.ContainsKey(guid!))
            {
                ctx.GuidToParamId[guid!] = paramId;
            }

            string? builtInParam = null;
            if (def is InternalDefinition intDef && intDef.BuiltInParameter != BuiltInParameter.INVALID)
            {
                builtInParam = intDef.BuiltInParameter.ToString();
            }

            string? specTypeId = null;
            string? unitTypeId = null;
            string? unitSymbol = null;

#if REVIT_2019 || REVIT_2020
            try
            {
                specTypeId = def.ParameterType.ToString();
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbParameterExporter", caughtEx); }

            if (st == StorageType.Double)
            {
                try
                {
                    DisplayUnitType dut = param.DisplayUnitType;
                    cached.DisplayUnit = dut;
                    unitTypeId = dut.ToString();
                    try { unitSymbol = LabelUtils.GetLabelFor(dut); } catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbParameterExporter", caughtEx); }
                }
                catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbParameterExporter", caughtEx); }
            }
#elif REVIT_2021
            try
            {
                specTypeId = def.ParameterType.ToString();
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbParameterExporter", caughtEx); }

            if (st == StorageType.Double)
            {
                try
                {
                    ForgeTypeId utId = param.GetUnitTypeId();
                    if (utId != null && !utId.Empty())
                    {
                        cached.UnitTypeId = utId;
                        unitTypeId = utId.TypeId;
                        try { unitSymbol = LabelUtils.GetLabelForUnit(utId); } catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbParameterExporter", caughtEx); }
                    }
                }
                catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbParameterExporter", caughtEx); }
            }
#else
            ForgeTypeId? dataType = null;
            try
            {
                dataType = def.GetDataType();
                if (dataType != null && !dataType.Empty())
                {
                    specTypeId = dataType.TypeId;
                }
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbParameterExporter", caughtEx); }

            if (st == StorageType.Double && dataType != null && !dataType.Empty())
            {
                try
                {
                    if (UnitUtils.IsMeasurableSpec(dataType))
                    {
                        FormatOptions fo = docUnits.GetFormatOptions(dataType);
                        ForgeTypeId utId = fo.GetUnitTypeId();
                        if (utId != null && !utId.Empty())
                        {
                            cached.UnitTypeId = utId;
                            unitTypeId = utId.TypeId;

                            try
                            {
                                ForgeTypeId symId = fo.GetSymbolTypeId();
                                if (symId != null && !symId.Empty())
                                {
                                    unitSymbol = LabelUtils.GetLabelForSymbol(symId);
                                }
                            }
                            catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbParameterExporter", caughtEx); }

                            if (string.IsNullOrEmpty(unitSymbol))
                            {
                                try { unitSymbol = LabelUtils.GetLabelForUnit(utId); } catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbParameterExporter", caughtEx); }
                            }
                        }
                    }
                }
                catch (Exception caughtEx) { ExceptionTrace.Log("SyncDbParameterExporter", caughtEx); }
            }
#endif

            var pDefRec = new ModelDbDumpRecord
            {
                Kind = "pdef",
                ParamId = paramId,
                Name = def.Name ?? string.Empty,
                Guid = guid,
                BuiltInParam = builtInParam,
                StorageType = st.ToString(),
                SpecTypeId = specTypeId,
                UnitTypeId = unitTypeId,
                UnitSymbol = unitSymbol
            };
            writer.WriteLine(JsonSerializer.Serialize(pDefRec, jsonOptions));
            ctx.ParamDefCount++;

            return cached;
        }

        private static double ConvertFromInternal(double rawValue, CachedParamDef cached)
        {
#if REVIT_2019 || REVIT_2020
            if (cached.DisplayUnit.HasValue)
            {
                try
                {
                    return UnitUtils.ConvertFromInternalUnits(rawValue, cached.DisplayUnit.Value);
                }
                catch (Exception caughtEx)
                {
                    ExceptionTrace.Log("SyncDbParameterExporter", caughtEx);
                    return rawValue;
                }
            }
            return rawValue;
#else
            if (cached.UnitTypeId != null)
            {
                try
                {
                    return UnitUtils.ConvertFromInternalUnits(rawValue, cached.UnitTypeId);
                }
                catch (Exception caughtEx)
                {
                    ExceptionTrace.Log("SyncDbParameterExporter", caughtEx);
                    return rawValue;
                }
            }
            return rawValue;
#endif
        }

        private static string? SafeAsValueString(Parameter param)
        {
            try
            {
                return param.AsValueString();
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("SyncDbParameterExporter", caughtEx);
                return null;
            }
        }
    }
}
