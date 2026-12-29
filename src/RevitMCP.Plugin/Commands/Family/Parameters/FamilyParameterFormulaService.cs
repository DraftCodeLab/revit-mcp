using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.Formulas;

namespace RevitMCP.Plugin.Commands
{
    internal static class FamilyParameterFormulaService
    {
        private static readonly Lazy<IReadOnlyDictionary<string, string>> LocalizedUnitSymbols =
            new Lazy<IReadOnlyDictionary<string, string>>(BuildLocalizedUnitSymbols);

        private static IReadOnlyDictionary<string, string> BuildLocalizedUnitSymbols()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

#if REVIT_2019 || REVIT_2020 || REVIT_2021
            var specs = new (string Dimension, UnitType UnitType)[]
            {
                (FormulaDimensions.Length, UnitType.UT_Length),
                (FormulaDimensions.Area, UnitType.UT_Area),
                (FormulaDimensions.Volume, UnitType.UT_Volume),
                (FormulaDimensions.Angle, UnitType.UT_Angle)
            };

            foreach (var (dimension, unitType) in specs)
            {
                try
                {
                    foreach (DisplayUnitType dut in UnitUtils.GetValidDisplayUnits(unitType))
                    {
                        foreach (UnitSymbolType sym in FormatOptions.GetValidUnitSymbols(dut))
                        {
                            if (sym == UnitSymbolType.UST_NONE) continue;
                            try
                            {
                                string label = LabelUtils.GetLabelFor(sym);
                                TryRegisterUnitSymbol(map, label, dimension);
                            }
                            catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterFormulaService", caughtEx); }
                        }
                    }
                }
                catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterFormulaService", caughtEx); }
            }
#else
            var specs = new (string Dimension, ForgeTypeId Spec)[]
            {
                (FormulaDimensions.Length, SpecTypeId.Length),
                (FormulaDimensions.Area, SpecTypeId.Area),
                (FormulaDimensions.Volume, SpecTypeId.Volume),
                (FormulaDimensions.Angle, SpecTypeId.Angle)
            };

            foreach (var (dimension, spec) in specs)
            {
                try
                {
                    foreach (ForgeTypeId unit in UnitUtils.GetValidUnits(spec))
                    {
                        foreach (ForgeTypeId sym in FormatOptions.GetValidSymbols(unit))
                        {
                            if (sym == null || sym.Empty()) continue;
                            try
                            {
                                string label = LabelUtils.GetLabelForSymbol(sym);
                                TryRegisterUnitSymbol(map, label, dimension);
                            }
                            catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterFormulaService", caughtEx); }
                        }
                    }
                }
                catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterFormulaService", caughtEx); }
            }
#endif

            return map;
        }

        private static void TryRegisterUnitSymbol(Dictionary<string, string> map, string? rawLabel, string dimension)
        {
            if (string.IsNullOrWhiteSpace(rawLabel)) return;
            string label = rawLabel!.Trim();
            // Skip multi-word labels or operator-bearing symbols ('ярд^3', 'кв. фт', etc.);
            // single-token identifier symbols (мм, м², м³, рад, ...) are matched directly after numbers.
            for (int i = 0; i < label.Length; i++)
            {
                char c = label[i];
                if (char.IsWhiteSpace(c) || c == '^' || c == '/' || c == '\'' || c == '"' || c == '°') return;
            }

            if (!map.ContainsKey(label)) map[label] = dimension;
        }
        public static void ApplySetFormula(
            Document doc,
            FamilyManager familyManager,
            FamilyParameterEditItem item,
            FamilyParameterEditResult itemResult)
        {
            FamilyParameter? parameter = FamilyParameterHelpers.FindParameter(familyManager, item.Name, item.Id);
            if (parameter == null)
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusNotFound,
                    $"Family parameter '{FamilyParameterHelpers.DescribeTarget(item)}' was not found.");
                return;
            }

            itemResult.ParameterId = parameter.Id.ToLongId();
            itemResult.Name = parameter.Definition?.Name ?? itemResult.Name;
            InspectFamilyHandler.DescribeDataType(parameter, out string? dataTypeLabel, out string? _);
            itemResult.DataType = dataTypeLabel;

            string? formula = item.Formula == null ? null : item.Formula!.Trim();
            if (formula != null && formula.Length == 0) formula = null;
            itemResult.Formula = formula;

            if (FamilyParameterHelpers.IsBuiltInParameter(parameter))
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusBlocked, "Built-in parameters cannot have formulas.");
                return;
            }

            if (FamilyParameterHelpers.SafeIsReporting(parameter))
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusBlocked,
                    "A reporting parameter is driven by its dimension. Remove the dimension label before assigning a formula.");
                return;
            }

            if (parameter.StorageType == StorageType.ElementId)
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusBlocked, "FamilyType/ElementId parameters cannot have formulas.");
                return;
            }

            if (familyManager.CurrentType == null)
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusBlocked,
                    "The family has no type; create a type before assigning a formula (Revit requires one).");
                return;
            }

            if (formula == null)
            {
                try
                {
                    familyManager.SetFormula(parameter, null);
                }
                catch (Exception ex)
                {
                    FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusFailed, $"Could not clear the formula: {ex.Message}");
                    return;
                }

                itemResult.Status = FamilyParameterHelpers.StatusApplied;
                itemResult.Message = "Formula cleared.";
                return;
            }

            string targetDimension = DimensionOf(parameter);
            List<FormulaParameterInfo> parameters = BuildFormulaParameterList(familyManager);
            string parameterName = parameter.Definition?.Name ?? string.Empty;

            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                formula, targetDimension, parameters, parameterName, LocalizedUnitSymbols.Value);
            itemResult.FormulaType = analysis.ResultDimension;
            AddAnalysisWarnings(itemResult, analysis);

            if (analysis.HasBlockingIssues)
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusFailed,
                    BuildIssueMessage("Revit will reject the formula", analysis.PrimaryIssue));
                return;
            }

            if (!FamilyParameterHelpers.SafeIsInstance(parameter))
            {
                List<string> instanceRefs = analysis.ReferencedParameters
                    .Where(p => p.IsInstance)
                    .Select(p => p.Name)
                    .ToList();

                if (instanceRefs.Count > 0)
                {
                    FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusBlocked,
                        $"A type parameter's formula cannot reference instance parameter(s): {string.Join(", ", instanceRefs)}. " +
                        $"Set 'instance: true' on '{parameterName}', or reference type parameters only.");
                    return;
                }
            }

            try
            {
                familyManager.SetFormula(parameter, formula);
            }
            catch (Exception ex)
            {
                string message = $"Revit rejected the formula: {ex.Message}";
                string? culprit = ProbeFragments(doc, familyManager, parameter, analysis, parameters, targetDimension);
                if (culprit != null)
                {
                    message += $" The subexpression '{culprit}' is rejected too.";
                }
                else if (analysis.Warnings.Count == 0)
                {
                    message += " Check that every referenced parameter has the expected data type and that no parameter forms a cycle.";
                }

                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusFailed, message);
                return;
            }

            itemResult.Status = FamilyParameterHelpers.StatusApplied;
            itemResult.Message = analysis.ResultDimension == null
                ? "Formula set."
                : $"Formula set; the result is {DescribeDimension(analysis.ResultDimension)}.";
        }

        private static string? ProbeFragments(
            Document doc,
            FamilyManager familyManager,
            FamilyParameter target,
            FormulaAnalysis analysis,
            List<FormulaParameterInfo> parameters,
            string targetDimension)
        {
            if (analysis.Fragments.Count == 0) return null;

            var probes = new SubTransaction(doc);
            try
            {
                if (probes.Start() != TransactionStatus.Started) return null;

                FamilyParameter? scratch = TryAddScratchParameter(familyManager, target);
                if (scratch == null)
                {
                    probes.RollBack();
                    return null;
                }

                string? culprit = null;
                int attempts = 0;
                foreach (FormulaFragment fragment in analysis.Fragments)
                {
                    if (attempts++ >= 12) break;
                    if (string.IsNullOrWhiteSpace(fragment.Text)) continue;

                    FormulaAnalysis check = FamilyFormulaAnalyzer.Analyze(
                        fragment.Text, targetDimension, parameters, null, LocalizedUnitSymbols.Value);
                    if (check.HasBlockingIssues || check.Warnings.Count > 0) continue;

                    try
                    {
                        familyManager.SetFormula(scratch, fragment.Text);
                    }
                    catch (Exception caughtEx)
                    {
                        ExceptionTrace.Log("FamilyParameterFormulaService", caughtEx);
                        culprit = fragment.Text;
                        break;
                    }
                }

                probes.RollBack();
                return culprit;
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("FamilyParameterFormulaService", caughtEx);
                try
                {
                    if (probes.GetStatus() == TransactionStatus.Started) probes.RollBack();
                }
                catch (Exception innerCaughtEx)
                {
                    ExceptionTrace.Log("FamilyParameterFormulaService", innerCaughtEx);
                }

                return null;
            }
        }

        private static FamilyParameter? TryAddScratchParameter(FamilyManager familyManager, FamilyParameter target)
        {
            string name = "__formula_probe";
            int suffix = 0;
            while (FamilyParameterHelpers.FindParameter(familyManager, name, null) != null)
            {
                suffix++;
                name = "__formula_probe_" + suffix.ToString(CultureInfo.InvariantCulture);
            }

            try
            {
#if REVIT_2019 || REVIT_2020 || REVIT_2021
                ParameterType parameterType = target.Definition.ParameterType;
                return familyManager.AddParameter(name, BuiltInParameterGroup.PG_DATA, parameterType, false);
#else
                ForgeTypeId specTypeId = target.Definition.GetDataType();
                return familyManager.AddParameter(name, GroupTypeId.Data, specTypeId, false);
#endif
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("FamilyParameterFormulaService", caughtEx);
                return null;
            }
        }

        private static List<FormulaParameterInfo> BuildFormulaParameterList(FamilyManager familyManager)
        {
            var list = new List<FormulaParameterInfo>();
            foreach (FamilyParameter parameter in familyManager.Parameters)
            {
                string? name = parameter.Definition?.Name;
                if (string.IsNullOrEmpty(name)) continue;

                list.Add(new FormulaParameterInfo
                {
                    Name = name!,
                    Dimension = DimensionOf(parameter),
                    IsReporting = FamilyParameterHelpers.SafeIsReporting(parameter),
                    IsInstance = FamilyParameterHelpers.SafeIsInstance(parameter)
                });
            }
            return list;
        }

        private static string DimensionOf(FamilyParameter parameter)
        {
            InspectFamilyHandler.DescribeDataType(parameter, out string? label, out string? raw);
            return FormulaDimensions.FromSpec(raw, label);
        }

        private static void AddAnalysisWarnings(FamilyParameterEditResult itemResult, FormulaAnalysis analysis)
        {
            foreach (FormulaIssue warning in analysis.Warnings)
            {
                string text = warning.Message;
                if (!string.IsNullOrEmpty(warning.Node)) text += $" (at '{warning.Node}')";
                FamilyParameterHelpers.AddWarning(itemResult, text);
            }
        }

        private static string BuildIssueMessage(string prefix, FormulaIssue? issue)
        {
            if (issue == null) return prefix + ".";
            string text = prefix + ": " + issue.Message;
            if (!string.IsNullOrEmpty(issue.Node)) text += $" (at '{issue.Node}')";
            return text;
        }

        private static string DescribeDimension(string dimension)
        {
            return dimension switch
            {
                FormulaDimensions.Number => "a unitless Number",
                FormulaDimensions.Length => "a Length",
                FormulaDimensions.Area => "an Area",
                FormulaDimensions.Volume => "a Volume",
                FormulaDimensions.Angle => "an Angle",
                FormulaDimensions.Boolean => "Yes/No",
                FormulaDimensions.Text => "Text",
                _ => "an unknown type"
            };
        }
    }
}
