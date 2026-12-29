using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Failures;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.Scripting;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Commands
{
    internal static class FamilyParameterCrudService
    {
        public static void ExecuteList(FamilyManager familyManager, FamilyParametersRequest request, FamilyParametersResult result)
        {
            List<FamilyParameterInfo> parameters = InspectFamilyHandler.BuildParameters(familyManager, true);

            if (request.Names != null && request.Names.Count > 0)
            {
                var wanted = new HashSet<string>(
                    request.Names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!),
                    StringComparer.OrdinalIgnoreCase);
                parameters = parameters.Where(p => wanted.Contains(p.Name)).ToList();
            }

            result.Parameters = parameters;
            if (request.IncludeDataTypes)
            {
                result.AvailableDataTypes = FamilyDataTypeCatalog.ListCanonicalNames();
            }

            result.Success = true;
        }

        public static void ExecuteBatch(
            UIApplication app,
            Document doc,
            FamilyManager familyManager,
            FamilyParametersRequest request,
            string action,
            List<FamilyParameterEditItem> items,
            bool continueOnError,
            FamilyParametersResult result,
            Action<int, FamilyParameterEditResult>? applyOverride = null,
            Action<List<FamilyParameterEditResult>>? afterLoop = null)
        {
            var itemResults = new List<FamilyParameterEditResult>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                itemResults.Add(new FamilyParameterEditResult
                {
                    Index = i,
                    Name = items[i] == null ? null : items[i].Name,
                    Status = FamilyParameterHelpers.StatusNotProcessed
                });
            }
            result.Items = itemResults;

            var warningContext = new WarningCollectorContext();
            int firstFailureIndex = -1;
            bool transactionEndedByRevit = false;

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName, action, "family parameters");

            using (var trans = RevitTransactionHandle.Start(doc, txName, warningContext))
            {
                for (int i = 0; i < items.Count; i++)
                {
                    FamilyParameterEditResult itemResult = itemResults[i];
                    if (items[i] == null)
                    {
                        itemResult.Status = FamilyParameterHelpers.StatusFailed;
                        itemResult.Message = "Item is null.";
                        if (!continueOnError) { firstFailureIndex = i; break; }
                        continue;
                    }

                    if (trans.GetStatus() != TransactionStatus.Started)
                    {
                        transactionEndedByRevit = true;
                        break;
                    }

                    try
                    {
                        if (applyOverride != null) applyOverride(i, itemResult);
                        else ApplyItem(app, doc, familyManager, action, items[i], itemResult);
                    }
                    catch (Exception ex)
                    {
                        itemResult.Status = FamilyParameterHelpers.StatusFailed;
                        itemResult.Message = ex.Message;
                    }

                    if (FamilyParameterHelpers.IsFailure(itemResult.Status) && !continueOnError)
                    {
                        firstFailureIndex = i;
                        break;
                    }
                }

                if (afterLoop != null && firstFailureIndex < 0 && trans.GetStatus() == TransactionStatus.Started)
                {
                    afterLoop(itemResults);
                }

                if (trans.GetStatus() != TransactionStatus.Started)
                {
                    transactionEndedByRevit = true;
                }

                bool aborted = firstFailureIndex >= 0;
                bool rollback = request.DryRun || aborted || transactionEndedByRevit;

                if (rollback)
                {
                    if (trans.GetStatus() == TransactionStatus.Started) trans.RollBack();

                    foreach (FamilyParameterEditResult itemResult in itemResults)
                    {
                        if (itemResult.Status != FamilyParameterHelpers.StatusApplied) continue;
                        itemResult.Status = request.DryRun && !aborted && !transactionEndedByRevit
                            ? FamilyParameterHelpers.StatusWouldApply
                            : FamilyParameterHelpers.StatusRolledBack;
                    }

                    if (request.DryRun)
                    {
                        result.ErrorMessage = transactionEndedByRevit
                            ? "Dry run: Revit rolled back the transaction on an unresolved failure (see warnings)."
                            : null;
                    }
                    else if (transactionEndedByRevit)
                    {
                        result.ErrorMessage = "Revit rolled back the whole transaction on an unresolved failure (see warnings).";
                    }
                    else if (aborted)
                    {
                        string failingName = items[firstFailureIndex] == null
                            ? "(null item)"
                            : (items[firstFailureIndex].Name ?? "(unnamed)");
                        result.ErrorMessage = $"Batch rolled back at item #{firstFailureIndex + 1} ('{failingName}').";
                    }
                }
                else
                {
                    TransactionStatus committed = trans.Commit();
                    if (committed != TransactionStatus.Committed)
                    {
                        foreach (FamilyParameterEditResult itemResult in itemResults)
                        {
                            if (itemResult.Status == FamilyParameterHelpers.StatusApplied)
                                itemResult.Status = FamilyParameterHelpers.StatusRolledBack;
                        }
                        result.ErrorMessage = $"Commit failed with status {committed}.";
                    }
                }
            }

            IReadOnlyList<WarningRecord> warnings = warningContext.GetWarnings();
            if (warnings.Count > 0) result.Warnings = new List<WarningRecord>(warnings);

            FamilyParameterHelpers.Summarize(itemResults, result);
            result.Success = result.TotalFailed == 0 && string.IsNullOrEmpty(result.ErrorMessage);
        }

        private static void ApplyItem(
            UIApplication app, Document doc, FamilyManager familyManager, string action,
            FamilyParameterEditItem item, FamilyParameterEditResult itemResult)
        {
            switch (action)
            {
                case "add": ApplyAdd(app, familyManager, item, itemResult); break;
                case "remove": ApplyRemove(doc, familyManager, item, itemResult); break;
                case "update": ApplyUpdate(familyManager, item, itemResult); break;
                case "rename": ApplyRename(familyManager, item, itemResult); break;
                case "set_formula": FamilyParameterFormulaService.ApplySetFormula(doc, familyManager, item, itemResult); break;
                default: throw new InvalidOperationException($"Unsupported action '{action}'.");
            }
        }

        private static void ApplyAdd(UIApplication app, FamilyManager familyManager, FamilyParameterEditItem item, FamilyParameterEditResult itemResult)
        {
            string? name = FamilyParameterHelpers.Normalize(item.Name);
            if (name == null)
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusFailed, "Parameter 'name' is required for 'add'.");
                return;
            }

            if (FamilyParameterHelpers.FindParameter(familyManager, name, item.Id) != null)
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusBlocked, $"A family parameter named '{name}' already exists.");
                return;
            }

            bool isInstance = item.Instance ?? false;
            FamilyParameter parameter;

            try
            {
                if (item.Shared != null)
                {
                    parameter = AddSharedParameter(app, familyManager, item, name, isInstance);
                }
                else
                {
                    string? dataType = FamilyParameterHelpers.Normalize(item.DataType);
                    if (dataType == null)
                    {
                        FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusFailed,
                            "'dataType' is required for a non-shared parameter. Pass a label or TypeId from inspect_family parameters[].dataType / dataTypeId.");
                        return;
                    }
                    parameter = AddRegularParameter(familyManager, name, item, dataType, isInstance);
                }
            }
            catch (Exception ex)
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusFailed, ex.Message);
                return;
            }

            itemResult.ParameterId = parameter.Id.ToLongId();
            itemResult.Name = parameter.Definition?.Name ?? name;
            InspectFamilyHandler.DescribeDataType(parameter, out string? label, out string? _);
            itemResult.DataType = label ?? item.DataType;
            itemResult.Status = FamilyParameterHelpers.StatusApplied;

            try
            {
                FamilyParameterHelpers.ApplyItemValues(familyManager, parameter, item);
            }
            catch (Exception ex)
            {
                FamilyParameterHelpers.AddWarning(itemResult, $"Parameter added, but values were not set: {ex.Message}");
            }
        }

#if REVIT_2019 || REVIT_2020 || REVIT_2021
        private static FamilyParameter AddRegularParameter(FamilyManager familyManager, string name, FamilyParameterEditItem item, string dataType, bool isInstance)
        {
            if (!FamilyDataTypeCatalog.TryResolve(dataType, out ParameterType parameterType))
            {
                throw new InvalidOperationException(
                    $"Unknown data type '{dataType}'. Use a label from inspect_family parameters[].dataType, " +
                    "a ParameterType name, or call family_parameters list with includeDataTypes=true.");
            }
            BuiltInParameterGroup group = FamilyGroupCatalog.Resolve(item.Group);
            return familyManager.AddParameter(name, group, parameterType, isInstance);
        }
#else
        private static FamilyParameter AddRegularParameter(FamilyManager familyManager, string name, FamilyParameterEditItem item, string dataType, bool isInstance)
        {
            if (!FamilyDataTypeCatalog.TryResolve(dataType, out ForgeTypeId specTypeId))
            {
                throw new InvalidOperationException(
                    $"Unknown data type '{dataType}'. Use a label or spec TypeId from inspect_family " +
                    "parameters[].dataType / dataTypeId, or call family_parameters list with includeDataTypes=true.");
            }
            ForgeTypeId group = FamilyGroupCatalog.Resolve(item.Group);
            return familyManager.AddParameter(name, group, specTypeId, isInstance);
        }
#endif

        private static FamilyParameter AddSharedParameter(UIApplication app, FamilyManager familyManager, FamilyParameterEditItem item, string name, bool isInstance)
        {
            string? guidText = FamilyParameterHelpers.Normalize(item.Shared!.Guid);
            string? definitionName = FamilyParameterHelpers.Normalize(item.Shared!.Name) ?? name;

            if (guidText != null && !Guid.TryParse(guidText, out _))
                throw new InvalidOperationException($"Shared parameter GUID '{guidText}' is not a valid GUID.");

            ExternalDefinition? definition = FamilyParameterHelpers.FindSharedDefinition(app.Application, guidText, definitionName);
            if (definition == null)
            {
                string file = string.Empty;
                try { file = app.Application.SharedParametersFilename ?? string.Empty; }
                catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterCrudService", caughtEx); }

                throw new InvalidOperationException(
                    $"Shared parameter '{definitionName}'{(guidText == null ? string.Empty : $" ({guidText})")} was not found" +
                    (string.IsNullOrWhiteSpace(file)
                        ? " - no shared parameter file is configured in Revit (Manage > Shared Parameters)."
                        : $" in '{file}'."));
            }

            return familyManager.AddParameter(definition, FamilyGroupCatalog.Resolve(item.Group), isInstance);
        }

        private static void ApplyUpdate(FamilyManager familyManager, FamilyParameterEditItem item, FamilyParameterEditResult itemResult)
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
            InspectFamilyHandler.DescribeDataType(parameter, out string? label, out string? _);
            itemResult.DataType = label;

            if (FamilyParameterHelpers.IsDeterminedByFormula(parameter, out string? formula))
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusBlocked,
                    $"Parameter is determined by the formula '{formula}'. Change the formula instead of the value.");
                return;
            }

            if (FamilyParameterHelpers.SafeIsReporting(parameter))
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusBlocked,
                    "Parameter is reporting: its value is driven by the dimension it labels and cannot be set.");
                return;
            }

            if (parameter.StorageType == StorageType.ElementId)
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusBlocked,
                    "FamilyType/ElementId parameters are not supported by family_parameters yet.");
                return;
            }

            if (item.Value == null && (item.Values == null || item.Values.Count == 0))
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusSkipped, "No 'value' or 'values' supplied.");
                return;
            }

            if (familyManager.CurrentType == null)
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusBlocked,
                    "The family has no type; create a type before setting parameter values.");
                return;
            }

            FamilyParameterHelpers.ApplyItemValues(familyManager, parameter, item);
            itemResult.Status = FamilyParameterHelpers.StatusApplied;
        }

        private static void ApplyRename(FamilyManager familyManager, FamilyParameterEditItem item, FamilyParameterEditResult itemResult)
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

            string? newName = FamilyParameterHelpers.Normalize(item.NewName);
            if (newName == null)
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusFailed, "'newName' is required for 'rename'.");
                return;
            }

            string currentName = parameter.Definition?.Name ?? string.Empty;
            if (string.Equals(currentName, newName, StringComparison.Ordinal))
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusSkipped, "Name is unchanged.");
                return;
            }

            if (FamilyParameterHelpers.SafeIsShared(parameter))
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusBlocked,
                    "Shared parameters cannot be renamed: the name comes from the shared parameter definition.");
                return;
            }

            if (FamilyParameterHelpers.IsBuiltInParameter(parameter))
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusBlocked, "Built-in parameters cannot be renamed.");
                return;
            }

            if (FamilyParameterHelpers.FindParameter(familyManager, newName, null) != null)
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusBlocked, $"A family parameter named '{newName}' already exists.");
                return;
            }

            familyManager.RenameParameter(parameter, newName);
            itemResult.Status = FamilyParameterHelpers.StatusApplied;
            itemResult.Message = $"'{currentName}' -> '{newName}'.";
        }

        private static void ApplyRemove(Document doc, FamilyManager familyManager, FamilyParameterEditItem item, FamilyParameterEditResult itemResult)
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

            if (FamilyParameterHelpers.IsBuiltInParameter(parameter))
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusBlocked,
                    "Built-in parameters cannot be removed (Revit API restriction).");
                return;
            }

            List<string> dependencies = CollectDependencies(doc, familyManager, parameter);
            if (dependencies.Count > 0 && !(item.Force ?? false))
            {
                itemResult.Dependencies = dependencies;
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusBlocked,
                    "Parameter is referenced. Pass force=true to remove it; Revit removes dependent formulas automatically.");
                return;
            }

            if (dependencies.Count > 0)
            {
                itemResult.Dependencies = dependencies;
                FamilyParameterHelpers.AddWarning(itemResult,
                    "Dependent formulas were removed by Revit and dimension labels were unbound.");
            }

            familyManager.RemoveParameter(parameter);
            itemResult.Status = FamilyParameterHelpers.StatusApplied;
        }

        private static List<string> CollectDependencies(Document doc, FamilyManager familyManager, FamilyParameter target)
        {
            var dependencies = new List<string>();
            string name = target.Definition?.Name ?? string.Empty;

            if (name.Length > 0)
            {
                var token = new Regex(
                    @"(?<![\w])" + Regex.Escape(name) + @"(?![\w])",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

                foreach (FamilyParameter other in familyManager.Parameters)
                {
                    if (FamilyParameterHelpers.SameParameter(other, target)) continue;
                    string? formula = FamilyParameterHelpers.SafeFormula(other);
                    if (string.IsNullOrWhiteSpace(formula) || !token.IsMatch(formula!)) continue;
                    dependencies.Add($"formula: {other.Definition?.Name} = {formula}");
                }
            }

            foreach (View view in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate).OrderBy(v => v.Id.ToLongId()))
            {
                List<Element> dimensions;
                try { dimensions = new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).ToElements().ToList(); }
                catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterCrudService", caughtEx); continue; }

                foreach (Dimension dimension in dimensions.Cast<Dimension>())
                {
                    try
                    {
                        FamilyParameter? label = dimension.FamilyLabel;
                        if (label == null || !FamilyParameterHelpers.SameParameter(label, target)) continue;
                        dependencies.Add($"dimension: id {dimension.Id.ToLongId()} in view '{view.Name}'");
                    }
                    catch (Exception caughtEx)
                    {
                        ExceptionTrace.Log("FamilyParameterCrudService", caughtEx);
                    }
                }
            }

            return dependencies;
        }
    }
}
