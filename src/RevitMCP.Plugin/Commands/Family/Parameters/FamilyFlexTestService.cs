using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Failures;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Plugin.Commands
{
    internal static class FamilyFlexTestService
    {
        public static void ExecuteFlexTest(Document doc, FamilyManager familyManager, FamilyParametersRequest request, FamilyParametersResult result)
        {
            var cases = request.FlexCases ?? new List<FlexTestCaseSpec>();
            bool testAllTypes = request.TestAllTypes || cases.Count == 0;

            var checkNames = request.CheckParameters != null && request.CheckParameters.Count > 0
                ? request.CheckParameters
                : familyManager.Parameters.Cast<FamilyParameter>()
                    .Where(p => !FamilyParameterHelpers.IsBuiltInParameter(p) && p.Definition != null)
                    .Select(p => p.Definition.Name)
                    .Take(25)
                    .ToList();

            var flexResults = new List<FlexTestCaseResult>();
            int passed = 0;
            int failed = 0;

            using (var tg = new TransactionGroup(doc, "Flex test (auto-rollback)"))
            {
                tg.Start();
                try
                {
                    if (testAllTypes && cases.Count == 0)
                    {
                        var types = familyManager.Types.Cast<FamilyType>()
                            .Where(t => !string.IsNullOrWhiteSpace(t.Name))
                            .ToList();

                        if (types.Count == 0)
                        {
                            tg.RollBack();
                            result.Success = false;
                            result.ErrorMessage = "No flexCases provided and no named FamilyTypes exist to test.";
                            return;
                        }

                        foreach (FamilyType ft in types)
                        {
                            FlexTestCaseResult caseRes = RunSingleFlexCase(doc, familyManager, checkNames, ft.Name, () => familyManager.CurrentType = ft, isTypeSwitch: true);
                            if (caseRes.Passed) passed++; else failed++;
                            flexResults.Add(caseRes);
                        }
                    }
                    else
                    {
                        if (familyManager.CurrentType == null)
                        {
                            using (var initTx = RevitTransactionHandle.Start(doc, "Ensure temporary family type"))
                            {
                                FamilyParameterHelpers.EnsureCurrentFamilyType(familyManager);
                                initTx.Commit();
                            }
                        }

                        int idx = 0;
                        foreach (FlexTestCaseSpec spec in cases)
                        {
                            idx++;
                            string label = !string.IsNullOrWhiteSpace(spec.Label) ? spec.Label! : $"case_{idx}";
                            FlexTestCaseResult caseRes = RunSingleFlexCase(doc, familyManager, checkNames, label, () =>
                            {
                                if (spec.Values == null) return;
                                foreach (var kv in spec.Values)
                                {
                                    FamilyParameter? fp = familyManager.get_Parameter(kv.Key);
                                    if (fp == null) throw new ArgumentException($"Parameter '{kv.Key}' not found in family.");
                                    if (fp.IsDeterminedByFormula || fp.IsReporting)
                                        throw new InvalidOperationException($"Parameter '{kv.Key}' is formula-driven or reporting and cannot be set directly.");
                                    SetFamilyParamForFlex(familyManager, fp, kv.Value);
                                }
                            }, isTypeSwitch: false);
                            if (caseRes.Passed) passed++; else failed++;
                            flexResults.Add(caseRes);
                        }
                    }
                }
                finally
                {
                    if (tg.HasStarted() && !tg.HasEnded()) tg.RollBack();
                }
            }

            result.FlexResults = flexResults;
            result.TotalApplied = passed;
            result.TotalFailed = failed;
            result.DryRun = true;
            result.Success = failed == 0;
            result.Message = $"Flex test finished (all changes rolled back): {passed}/{flexResults.Count} passed, {failed} failed.";
            if (failed > 0)
            {
                result.ErrorMessage = $"{failed} flex case(s) failed — inspect flexResults[] for details.";
            }
        }

        private static FlexTestCaseResult RunSingleFlexCase(
            Document doc, FamilyManager familyManager, List<string> checkNames, string label, Action applyValues, bool isTypeSwitch)
        {
            var caseRes = new FlexTestCaseResult { Label = label };
            string txName = isTypeSwitch ? $"Flex type '{label}'" : $"Flex '{label}'";
            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                try
                {
                    applyValues();
                    doc.Regenerate();
                    caseRes.ComputedValues = ReadCheckParameters(familyManager, checkNames);
                    if (tx.CapturedWarnings.Count > 0)
                    {
                        caseRes.Warnings = tx.CapturedWarnings.Select(w => w.Message).Where(m => !string.IsNullOrEmpty(m)).ToList()!;
                    }
                    TransactionStatus st = tx.Commit();
                    caseRes.Passed = st == TransactionStatus.Committed;
                    if (!caseRes.Passed)
                    {
                        caseRes.Error = isTypeSwitch
                            ? $"Transaction ended with status {st}."
                            : $"Transaction ended with status {st} (geometry/constraints failed).";
                    }
                }
                catch (Exception ex)
                {
                    if (tx.HasStarted() && !tx.HasEnded()) tx.RollBack();
                    caseRes.Passed = false;
                    caseRes.Error = $"{ex.GetType().Name}: {ex.Message}";
                }
            }
            return caseRes;
        }

        private static void SetFamilyParamForFlex(FamilyManager fm, FamilyParameter fp, object? rawVal)
        {
            string strVal = rawVal is JsonElement je
                ? (je.ValueKind == JsonValueKind.String ? je.GetString() ?? "" : je.ToString())
                : (rawVal?.ToString() ?? "");

            switch (fp.StorageType)
            {
                case StorageType.String:
                    fm.Set(fp, strVal);
                    break;
                case StorageType.Integer:
                    if (bool.TryParse(strVal, out bool bVal)) fm.Set(fp, bVal ? 1 : 0);
                    else if (int.TryParse(strVal, NumberStyles.Any, CultureInfo.InvariantCulture, out int iVal)) fm.Set(fp, iVal);
                    else throw new ArgumentException($"Cannot parse '{strVal}' as integer/boolean for '{fp.Definition?.Name}'.");
                    break;
                case StorageType.Double:
                    if (!double.TryParse(strVal, NumberStyles.Any, CultureInfo.InvariantCulture, out double dVal))
                        throw new ArgumentException($"Cannot parse '{strVal}' as number for '{fp.Definition?.Name}'.");
                    fm.Set(fp, ConvertFlexInputToInternal(fp, dVal));
                    break;
                case StorageType.ElementId:
                    if (long.TryParse(strVal, out long eid)) fm.Set(fp, ElementIdExtensions.FromLongId(eid));
                    else throw new ArgumentException($"Cannot parse '{strVal}' as ElementId for '{fp.Definition?.Name}'.");
                    break;
            }
        }

        private static Dictionary<string, object?> ReadCheckParameters(FamilyManager fm, List<string> names)
        {
            var dict = new Dictionary<string, object?>();
            FamilyType? ct = fm.CurrentType;
            if (ct == null) return dict;

            foreach (string name in names)
            {
                FamilyParameter? fp = fm.get_Parameter(name);
                if (fp == null || !ct.HasValue(fp)) continue;

                switch (fp.StorageType)
                {
                    case StorageType.String: dict[name] = ct.AsString(fp); break;
                    case StorageType.Integer: dict[name] = ct.AsInteger(fp); break;
                    case StorageType.Double:
                        double? raw = ct.AsDouble(fp);
                        if (raw.HasValue) dict[name] = Math.Round(ConvertFlexInternalToDisplay(fp, raw.Value), 3);
                        break;
                    case StorageType.ElementId: dict[name] = ct.AsElementId(fp)?.ToLongId(); break;
                }
            }
            return dict;
        }

        private static double ConvertFlexInputToInternal(FamilyParameter fp, double val)
        {
#if REVIT_2019 || REVIT_2020 || REVIT_2021
            ParameterType pt = fp.Definition?.ParameterType ?? ParameterType.Invalid;
            if (pt == ParameterType.Length) return val / 304.8;
            if (pt == ParameterType.Angle) return val * (Math.PI / 180.0);
            if (pt == ParameterType.Area) return val / RevitMCP.Shared.Units.RevitUnitConverter.SqFeetToSqMetersRatio;
            if (pt == ParameterType.Volume) return val / RevitMCP.Shared.Units.RevitUnitConverter.CuFeetToCuMetersRatio;
            return val;
#else
            ForgeTypeId? dt = fp.Definition?.GetDataType();
            if (dt == SpecTypeId.Length) return val / 304.8;
            if (dt == SpecTypeId.Angle) return val * (Math.PI / 180.0);
            if (dt == SpecTypeId.Area) return val / RevitMCP.Shared.Units.RevitUnitConverter.SqFeetToSqMetersRatio;
            if (dt == SpecTypeId.Volume) return val / RevitMCP.Shared.Units.RevitUnitConverter.CuFeetToCuMetersRatio;
            return val;
#endif
        }

        private static double ConvertFlexInternalToDisplay(FamilyParameter fp, double internalVal)
        {
#if REVIT_2019 || REVIT_2020 || REVIT_2021
            ParameterType pt = fp.Definition?.ParameterType ?? ParameterType.Invalid;
            if (pt == ParameterType.Length) return internalVal * 304.8;
            if (pt == ParameterType.Angle) return internalVal * (180.0 / Math.PI);
            if (pt == ParameterType.Area) return internalVal * RevitMCP.Shared.Units.RevitUnitConverter.SqFeetToSqMetersRatio;
            if (pt == ParameterType.Volume) return internalVal * RevitMCP.Shared.Units.RevitUnitConverter.CuFeetToCuMetersRatio;
            return internalVal;
#else
            ForgeTypeId? dt = fp.Definition?.GetDataType();
            if (dt == SpecTypeId.Length) return internalVal * 304.8;
            if (dt == SpecTypeId.Angle) return internalVal * (180.0 / Math.PI);
            if (dt == SpecTypeId.Area) return internalVal * RevitMCP.Shared.Units.RevitUnitConverter.SqFeetToSqMetersRatio;
            if (dt == SpecTypeId.Volume) return internalVal * RevitMCP.Shared.Units.RevitUnitConverter.CuFeetToCuMetersRatio;
            return internalVal;
#endif
        }
    }
}
