using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.Units;

namespace RevitMCP.Plugin.Commands
{
    internal static class FamilyParameterHelpers
    {
        public const string StatusApplied = "applied";
        public const string StatusWouldApply = "would_apply";
        public const string StatusRolledBack = "rolled_back";
        public const string StatusFailed = "failed";
        public const string StatusSkipped = "skipped";
        public const string StatusBlocked = "blocked";
        public const string StatusNotFound = "not_found";
        public const string StatusNotProcessed = "not_processed";

        public static bool IsFailure(string status)
            => status == StatusFailed || status == StatusBlocked || status == StatusNotFound;

        public static void Summarize(List<FamilyParameterEditResult> items, FamilyParametersResult result)
        {
            result.TotalApplied = items.Count(i => i.Status == StatusApplied || i.Status == StatusWouldApply);
            result.TotalFailed = items.Count(i => IsFailure(i.Status));
            result.TotalSkipped = items.Count - result.TotalApplied - result.TotalFailed;
        }

        public static ExternalDefinition? FindSharedDefinition(Application app, string? guidText, string name)
        {
            DefinitionFile? file;
            try { file = app.OpenSharedParameterFile(); }
            catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterHelpers", caughtEx); return null; }

            if (file == null) return null;

            Guid? guid = null;
            if (!string.IsNullOrWhiteSpace(guidText) && Guid.TryParse(guidText, out Guid parsed))
            {
                guid = parsed;
            }

            foreach (DefinitionGroup group in file.Groups)
            {
                foreach (Definition definition in group.Definitions)
                {
                    if (definition is not ExternalDefinition external) continue;

                    if (guid.HasValue)
                    {
                        if (external.GUID == guid.Value) return external;
                    }
                    else if (string.Equals(external.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return external;
                    }
                }
            }

            return null;
        }

        public static void ApplyItemValues(
            FamilyManager familyManager,
            FamilyParameter parameter,
            FamilyParameterEditItem item)
        {
            bool hasSingle = item.Value != null;
            bool hasPerType = item.Values != null && item.Values.Count > 0;
            if (!hasSingle && !hasPerType) return;

            if (familyManager.CurrentType == null)
            {
                throw new InvalidOperationException(
                    "The family has no type; create a type before setting parameter values.");
            }

            var resolved = new List<KeyValuePair<FamilyType, object?>>();
            if (hasPerType)
            {
                var missing = new List<string>();
                foreach (KeyValuePair<string, object?> entry in item.Values!)
                {
                    FamilyType? type = FindType(familyManager, entry.Key);
                    if (type == null)
                    {
                        missing.Add(entry.Key);
                        continue;
                    }
                    resolved.Add(new KeyValuePair<FamilyType, object?>(type, entry.Value));
                }

                if (missing.Count > 0)
                {
                    throw new InvalidOperationException(
                        $"Unknown family type(s): {string.Join(", ", missing)}. " +
                        $"Available types: {DescribeTypes(familyManager)}.");
                }
            }

            FamilyType? originalType = familyManager.CurrentType;
            try
            {
                if (hasSingle)
                {
                    SetValue(familyManager, parameter, item.Value, item.Unit);
                }

                foreach (KeyValuePair<FamilyType, object?> entry in resolved)
                {
                    familyManager.CurrentType = entry.Key;
                    SetValue(familyManager, parameter, entry.Value, item.Unit);
                }
            }
            finally
            {
                if (originalType != null)
                {
                    try { familyManager.CurrentType = originalType; }
                    catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterHelpers", caughtEx); }
                }
            }
        }

        public static void SetValue(FamilyManager familyManager, FamilyParameter parameter, object? rawValue, string? unit)
        {
            switch (parameter.StorageType)
            {
                case StorageType.Double:
                    double value = ToDouble(rawValue);
                    string? normalizedUnit = ValidateUnit(unit);
                    familyManager.Set(parameter, RevitUnitConverter.ConvertToInternal(value, normalizedUnit));
                    break;
                case StorageType.Integer:
                    RejectUnit(unit);
                    familyManager.Set(parameter, ToInt(rawValue));
                    break;
                case StorageType.String:
                    RejectUnit(unit);
                    familyManager.Set(parameter, ToText(rawValue));
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Storage type {parameter.StorageType} is not supported by family_parameters.");
            }
        }

        private static string? ValidateUnit(string? unit)
        {
            if (string.IsNullOrWhiteSpace(unit)) return null;
            string norm = unit!.Trim().ToLowerInvariant();
            switch (norm)
            {
                case "mm":
                case "cm":
                case "m":
                case "in":
                case "ft":
                case "m2":
                case "mm2":
                case "m3":
                case "deg":
                case "rad":
                    return norm;
                default:
                    throw new ArgumentException(
                        $"Unknown unit '{unit}'. Use mm, cm, m, in, ft, m2, mm2, m3, deg or rad. " +
                        "Omit 'unit' to pass a value in Revit internal units.");
            }
        }

        private static void RejectUnit(string? unit)
        {
            if (!string.IsNullOrWhiteSpace(unit))
            {
                throw new ArgumentException("'unit' is only supported for numeric (double) parameters.");
            }
        }

        private static double ToDouble(object? value)
        {
            if (value is JsonElement element)
            {
                switch (element.ValueKind)
                {
                    case JsonValueKind.Number:
                        return element.GetDouble();
                    case JsonValueKind.String:
                        string? text = element.GetString();
                        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                            return parsed;
                        throw new ArgumentException(
                            $"'{text}' is not a number. Pass the number in 'value' and the unit in 'unit' (e.g. value=17300, unit=\"mm\").");
                    case JsonValueKind.True:
                        return 1;
                    case JsonValueKind.False:
                        return 0;
                    default:
                        throw new ArgumentException($"Unsupported JSON value '{element.ValueKind}' for a numeric parameter.");
                }
            }

            if (value is bool flag) return flag ? 1 : 0;
            if (value == null) throw new ArgumentException("Value is null.");
            return Convert.ToDouble(value, CultureInfo.InvariantCulture);
        }

        private static int ToInt(object? value) => (int)Math.Round(ToDouble(value), MidpointRounding.AwayFromZero);

        private static string ToText(object? value)
        {
            if (value is JsonElement element)
            {
                return element.ValueKind == JsonValueKind.String ? element.GetString() ?? string.Empty : element.ToString();
            }
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }

        public static FamilyParameter? FindParameter(FamilyManager familyManager, string? name, long? id)
        {
            if (id.HasValue)
            {
                foreach (FamilyParameter parameter in familyManager.Parameters)
                {
                    if (parameter.Id.ToLongId() == id.Value) return parameter;
                }
            }

            string? normalized = Normalize(name);
            if (normalized == null) return null;

            foreach (FamilyParameter parameter in familyManager.Parameters)
            {
                if (string.Equals(parameter.Definition?.Name, normalized, StringComparison.OrdinalIgnoreCase))
                    return parameter;
            }

            return null;
        }

        public static FamilyType? FindType(FamilyManager familyManager, string name)
        {
            foreach (FamilyType type in familyManager.Types)
            {
                string? typeName;
                try { typeName = type.Name; }
                catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterHelpers", caughtEx); continue; }
                if (string.Equals(typeName, name, StringComparison.OrdinalIgnoreCase)) return type;
            }
            return null;
        }

        public static bool SameParameter(FamilyParameter? left, FamilyParameter right)
        {
            if (left == null) return false;
            try { return left.Id.ToLongId() == right.Id.ToLongId(); }
            catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterHelpers", caughtEx); return false; }
        }

        public static string DescribeTypes(FamilyManager familyManager)
        {
            var names = new List<string>();
            foreach (FamilyType type in familyManager.Types)
            {
                try { names.Add(type.Name); }
                catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterHelpers", caughtEx); }
            }

            if (names.Count == 0) return "(none)";
            if (names.Count <= 20) return string.Join(", ", names);
            return string.Join(", ", names.Take(20)) + $", ... ({names.Count} total)";
        }

        public static string DescribeTarget(FamilyParameterEditItem item)
        {
            if (!string.IsNullOrWhiteSpace(item.Name)) return item.Name!;
            return item.Id.HasValue ? $"id {item.Id.Value}" : "(unnamed)";
        }

        public static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value!.Trim();

        public static void SetStatus(FamilyParameterEditResult itemResult, string status, string message)
        {
            itemResult.Status = status;
            itemResult.Message = message;
        }

        public static void AddWarning(FamilyParameterEditResult itemResult, string message)
        {
            itemResult.Warnings ??= new List<string>();
            itemResult.Warnings.Add(message);
        }

        public static void EnsureCurrentFamilyType(FamilyManager familyManager)
        {
            if (familyManager.CurrentType != null) return;
            FamilyType? first = familyManager.Types.Cast<FamilyType>().FirstOrDefault();
            familyManager.CurrentType = first ?? familyManager.NewType("Default");
        }

        public static bool IsDeterminedByFormula(FamilyParameter parameter, out string? formula)
        {
            formula = null;
            try { if (!parameter.IsDeterminedByFormula) return false; }
            catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterHelpers", caughtEx); return false; }
            formula = SafeFormula(parameter);
            return true;
        }

        public static string? SafeFormula(FamilyParameter parameter)
        {
            try
            {
                string? formula = parameter.Formula;
                return string.IsNullOrWhiteSpace(formula) ? null : formula;
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterHelpers", caughtEx); return null; }
        }

        public static bool SafeIsReporting(FamilyParameter parameter)
        {
            try { return parameter.IsReporting; }
            catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterHelpers", caughtEx); return false; }
        }

        public static bool SafeIsShared(FamilyParameter parameter)
        {
            try { return parameter.IsShared; }
            catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterHelpers", caughtEx); return false; }
        }

        public static bool SafeIsInstance(FamilyParameter parameter)
        {
            try { return parameter.IsInstance; }
            catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterHelpers", caughtEx); return false; }
        }

        public static string? SafeSharedGuid(FamilyParameter parameter)
        {
            try
            {
                if (!parameter.IsShared) return null;
                return (parameter.Definition as ExternalDefinition)?.GUID.ToString("D");
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterHelpers", caughtEx); return null; }
        }

        public static bool IsBuiltInParameter(FamilyParameter parameter)
        {
            try
            {
                InternalDefinition? definition = parameter.Definition as InternalDefinition;
                return definition != null && definition.BuiltInParameter != BuiltInParameter.INVALID;
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterHelpers", caughtEx); return false; }
        }
    }
}
