using System;
using System.Collections.Generic;
using System.IO;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Commands
{
    internal static class FamilyParameterCopyService
    {
        private sealed class CopySourceParameter
        {
            public string Name = string.Empty;
            public bool IsInstance;
            public bool IsShared;
            public bool IsReporting;
            public bool HasFormula;
            public string? SharedGuid;
            public string? Formula;
            public string? DataTypeLabel;

#if REVIT_2019 || REVIT_2020 || REVIT_2021
            public ParameterType ParameterType;
            public BuiltInParameterGroup Group;
#else
            public ForgeTypeId? SpecTypeId;
            public ForgeTypeId? GroupId;
#endif
        }

        public static void ExecuteCopy(
            UIApplication app,
            Document doc,
            FamilyManager familyManager,
            FamilyParametersRequest request,
            bool continueOnError,
            FamilyParametersResult result)
        {
            FamilyParameterCopyRequest? spec = request.Copy;
            if (spec == null)
            {
                result.Success = false;
                result.ErrorMessage = "Action 'copy' requires a 'copy' object: from:{path|document}, optional matchBy, include, exclude, includeFormulas.";
                return;
            }

            string matchBy = (FamilyParameterHelpers.Normalize(spec.MatchBy) ?? "guid").ToLowerInvariant();
            if (matchBy != "guid" && matchBy != "name")
            {
                result.Success = false;
                result.ErrorMessage = $"Unknown matchBy value '{spec.MatchBy}'. Use 'guid' (default) or 'name'.";
                return;
            }

            if (spec.From == null)
            {
                result.Success = false;
                result.ErrorMessage = "copy.from is required: pass from.path for a saved .rfa or from.document for an open family.";
                return;
            }

            bool ownsSource = false;
            Document? source = null;
            List<CopySourceParameter> sourceParameters;

            try
            {
                source = ResolveSourceDocument(app, doc, spec.From, result, out ownsSource);
                if (source == null) return;

                result.Source = DescribeSource(source);
                sourceParameters = ReadSourceParameters(source);

                if (sourceParameters.Count == 0)
                {
                    result.Success = false;
                    result.ErrorMessage = $"The source family '{result.Source}' has no copyable parameters; built-in parameters are skipped.";
                    return;
                }
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorMessage = $"Could not read the source family: {ex.Message}";
                return;
            }
            finally
            {
                if (ownsSource && source != null)
                {
                    try { source.Close(false); }
                    catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterCopyService", caughtEx); }
                }
            }

            var items = new List<FamilyParameterEditItem>(sourceParameters.Count);
            var plan = new List<CopySourceParameter?>(sourceParameters.Count);
            int filtered = 0;

            foreach (CopySourceParameter parameter in sourceParameters)
            {
                bool include = FamilyParameterFilters.ShouldCopy(parameter.Name, spec.Include, spec.Exclude);
                if (!include) filtered++;

                items.Add(new FamilyParameterEditItem
                {
                    Name = parameter.Name,
                    DataType = parameter.DataTypeLabel,
                    Instance = parameter.IsInstance,
                    Formula = spec.IncludeFormulas ? parameter.Formula : null,
                    Shared = parameter.IsShared
                        ? new FamilySharedParameterSpec { Guid = parameter.SharedGuid, Name = parameter.Name }
                        : null
                });
                plan.Add(include ? parameter : null);
            }

            if (filtered == sourceParameters.Count)
            {
                result.Success = false;
                result.ErrorMessage = $"All {sourceParameters.Count} source parameters are excluded by the include/exclude filters.";
                return;
            }

            FamilyParameterCrudService.ExecuteBatch(
                app, doc, familyManager, request, "copy", items, continueOnError, result,
                (index, itemResult) => ApplyCopyItem(app, familyManager, matchBy, plan[index], items[index], itemResult),
                itemResults => ApplyCopyFormulas(doc, familyManager, items, itemResults));
        }

        private static Document? ResolveSourceDocument(
            UIApplication app, Document active, FamilyCopySource from, FamilyParametersResult result, out bool owned)
        {
            owned = false;

            if (from.ProcessId.HasValue)
            {
                result.Success = false;
                result.ErrorMessage =
                    "copy.from.processId is not supported: family_parameters runs inside one Revit process. " +
                    "Save the source family and pass from.path, or open it and pass from.document.";
                return null;
            }

            string? path = FamilyParameterHelpers.Normalize(from.Path);
            string? title = FamilyParameterHelpers.Normalize(from.Document);
            if (path == null && title == null)
            {
                result.Success = false;
                result.ErrorMessage = "copy.from needs 'path' (a saved .rfa) or 'document' (a title or path of an open family).";
                return null;
            }

            Document? source;
            if (path != null)
            {
                string fullPath;
                try { fullPath = Path.GetFullPath(path); }
                catch (Exception ex)
                {
                    result.Success = false;
                    result.ErrorMessage = $"Invalid copy.from.path '{path}': {ex.Message}";
                    return null;
                }

                source = FindOpenDocument(app, fullPath, null);
                if (source == null)
                {
                    if (!File.Exists(fullPath))
                    {
                        result.Success = false;
                        result.ErrorMessage = $"Source family '{fullPath}' does not exist.";
                        return null;
                    }

                    try
                    {
                        source = app.Application.OpenDocumentFile(fullPath);
                        owned = true;
                    }
                    catch (Exception ex)
                    {
                        result.Success = false;
                        result.ErrorMessage = $"Could not open the source family '{fullPath}': {ex.Message}";
                        return null;
                    }
                }
            }
            else
            {
                source = FindOpenDocument(app, null, title);
                if (source == null)
                {
                    result.Success = false;
                    result.ErrorMessage = $"No open document matches '{title}'. Open it first or pass copy.from.path.";
                    return null;
                }
            }

            if (!source.IsFamilyDocument)
            {
                result.Success = false;
                result.ErrorMessage = $"The source document '{DescribeSource(source)}' is not a family document (.rfa).";
                return null;
            }

            if (ReferenceEquals(source, active) || SameDocumentPath(source, active))
            {
                result.Success = false;
                result.ErrorMessage = "The source and the destination are the same family document.";
                return null;
            }

            return source;
        }

        private static Document? FindOpenDocument(UIApplication app, string? fullPath, string? title)
        {
            foreach (Document document in app.Application.Documents)
            {
                try
                {
                    if (fullPath != null && HasPath(document, fullPath)) return document;
                    if (title != null)
                    {
                        if (string.Equals(document.Title, title, StringComparison.OrdinalIgnoreCase)) return document;
                        string pathName = document.PathName ?? string.Empty;
                        if (pathName.Length > 0 &&
                            (string.Equals(pathName, title, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(Path.GetFileName(pathName), title, StringComparison.OrdinalIgnoreCase)))
                        {
                            return document;
                        }
                    }
                }
                catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterCopyService", caughtEx); }
            }
            return null;
        }

        private static bool HasPath(Document document, string fullPath)
        {
            try
            {
                string path = document.PathName ?? string.Empty;
                return path.Length > 0 && string.Equals(Path.GetFullPath(path), fullPath, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterCopyService", caughtEx); return false; }
        }

        private static bool SameDocumentPath(Document left, Document right)
        {
            try
            {
                string leftPath = left.PathName ?? string.Empty;
                string rightPath = right.PathName ?? string.Empty;
                return leftPath.Length > 0 && rightPath.Length > 0 &&
                       string.Equals(Path.GetFullPath(leftPath), Path.GetFullPath(rightPath), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterCopyService", caughtEx); return false; }
        }

        private static string DescribeSource(Document source)
        {
            try { return string.IsNullOrWhiteSpace(source.PathName) ? source.Title : source.PathName; }
            catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterCopyService", caughtEx); return "(source family)"; }
        }

        private static List<CopySourceParameter> ReadSourceParameters(Document source)
        {
            var list = new List<CopySourceParameter>();
            FamilyManager? manager = source.FamilyManager;
            if (manager == null) return list;

            foreach (FamilyParameter parameter in manager.Parameters)
            {
                if (FamilyParameterHelpers.IsBuiltInParameter(parameter)) continue;

                Definition? definition;
                try { definition = parameter.Definition; }
                catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterCopyService", caughtEx); continue; }
                if (definition == null || string.IsNullOrWhiteSpace(definition.Name)) continue;

                var copy = new CopySourceParameter
                {
                    Name = definition.Name!,
                    IsInstance = FamilyParameterHelpers.SafeIsInstance(parameter),
                    IsShared = FamilyParameterHelpers.SafeIsShared(parameter),
                    IsReporting = FamilyParameterHelpers.SafeIsReporting(parameter),
                    Formula = FamilyParameterHelpers.SafeFormula(parameter)
                };
                copy.HasFormula = copy.Formula != null;
                copy.SharedGuid = copy.IsShared ? FamilyParameterHelpers.SafeSharedGuid(parameter) : null;

                InspectFamilyHandler.DescribeDataType(parameter, out string? label, out string? _);
                copy.DataTypeLabel = label;

                try
                {
#if REVIT_2019 || REVIT_2020 || REVIT_2021
                    copy.ParameterType = definition.ParameterType;
                    copy.Group = definition.ParameterGroup;
#else
                    copy.SpecTypeId = definition.GetDataType();
                    copy.GroupId = definition.GetGroupTypeId();
#endif
                }
                catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterCopyService", caughtEx); }

                list.Add(copy);
            }

            return list;
        }

        private static void ApplyCopyItem(
            UIApplication app, FamilyManager familyManager, string matchBy,
            CopySourceParameter? source, FamilyParameterEditItem item, FamilyParameterEditResult itemResult)
        {
            if (source == null)
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusSkipped, "Excluded by the copy filters.");
                return;
            }

            if (source.IsReporting)
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusSkipped,
                    "Reporting parameters are not copied: the reporting flag comes from a labelled dimension, not from the definition.");
                return;
            }

            FamilyParameter? existing = FamilyParameterHelpers.FindParameter(familyManager, source.Name, null);
            if (existing != null)
            {
                if (matchBy == "name" || SameParameterIdentity(existing, source))
                {
                    FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusSkipped, "Already exists in the destination family.");
                    return;
                }
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusBlocked,
                    "The name is already used by a different parameter in the destination family.");
                return;
            }

            if (matchBy == "guid" && source.IsShared && source.SharedGuid != null)
            {
                FamilyParameter? byGuid = FindParameterByGuid(familyManager, source.SharedGuid);
                if (byGuid != null)
                {
                    string? existingName = null;
                    try { existingName = byGuid.Definition?.Name; }
                    catch (Exception caughtEx) { ExceptionTrace.Log("FamilyParameterCopyService", caughtEx); }
                    FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusSkipped,
                        $"The same shared parameter (GUID {source.SharedGuid}) already exists as '{(string.IsNullOrEmpty(existingName) ? "(unnamed)" : existingName)}'.");
                    return;
                }
            }

            FamilyParameter parameter;
            try
            {
                if (source.IsShared)
                {
                    ExternalDefinition? definition = FamilyParameterHelpers.FindSharedDefinition(app.Application, source.SharedGuid, source.Name);
                    if (definition == null)
                    {
                        FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusBlocked,
                            $"Shared parameter '{source.Name}'{(source.SharedGuid == null ? string.Empty : $" ({source.SharedGuid})")} " +
                            "was not found in the shared parameter file. Check Manage > Shared Parameters.");
                        return;
                    }

#if REVIT_2019 || REVIT_2020 || REVIT_2021
                    parameter = familyManager.AddParameter(definition, source.Group, source.IsInstance);
#else
                    parameter = familyManager.AddParameter(definition, source.GroupId ?? GroupTypeId.Data, source.IsInstance);
#endif
                }
                else
                {
#if REVIT_2019 || REVIT_2020 || REVIT_2021
                    parameter = familyManager.AddParameter(source.Name, source.Group, source.ParameterType, source.IsInstance);
#else
                    if (source.SpecTypeId == null)
                    {
                        FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusFailed, "The source parameter has no data type and cannot be re-created.");
                        return;
                    }
                    parameter = familyManager.AddParameter(source.Name, source.GroupId ?? GroupTypeId.Data, source.SpecTypeId, source.IsInstance);
#endif
                }
            }
            catch (Exception ex)
            {
                FamilyParameterHelpers.SetStatus(itemResult, FamilyParameterHelpers.StatusFailed, ex.Message);
                return;
            }

            itemResult.ParameterId = parameter.Id.ToLongId();
            itemResult.Name = parameter.Definition?.Name ?? source.Name;
            itemResult.DataType = source.DataTypeLabel;
            itemResult.Formula = item.Formula;
            itemResult.Status = FamilyParameterHelpers.StatusApplied;
            itemResult.Message = source.HasFormula && item.Formula == null
                ? "Copied without its formula (includeFormulas=false)."
                : "Copied.";
        }

        private static bool SameParameterIdentity(FamilyParameter existing, CopySourceParameter source)
        {
            if (!source.IsShared || source.SharedGuid == null) return !FamilyParameterHelpers.SafeIsShared(existing);
            return string.Equals(FamilyParameterHelpers.SafeSharedGuid(existing), source.SharedGuid, StringComparison.OrdinalIgnoreCase);
        }

        private static FamilyParameter? FindParameterByGuid(FamilyManager familyManager, string guid)
        {
            foreach (FamilyParameter parameter in familyManager.Parameters)
            {
                if (!FamilyParameterHelpers.SafeIsShared(parameter)) continue;
                if (string.Equals(FamilyParameterHelpers.SafeSharedGuid(parameter), guid, StringComparison.OrdinalIgnoreCase))
                    return parameter;
            }
            return null;
        }

        private static void ApplyCopyFormulas(
            Document doc, FamilyManager familyManager, List<FamilyParameterEditItem> items, List<FamilyParameterEditResult> results)
        {
            for (int i = 0; i < items.Count && i < results.Count; i++)
            {
                FamilyParameterEditResult result = results[i];
                if (result.Status != FamilyParameterHelpers.StatusApplied || string.IsNullOrWhiteSpace(items[i].Formula))
                    continue;

                var formulaResult = new FamilyParameterEditResult { Index = i, Name = items[i].Name, Status = FamilyParameterHelpers.StatusNotProcessed };
                try
                {
                    FamilyParameterFormulaService.ApplySetFormula(doc, familyManager, items[i], formulaResult);
                }
                catch (Exception ex)
                {
                    formulaResult.Status = FamilyParameterHelpers.StatusFailed;
                    formulaResult.Message = ex.Message;
                }

                result.Formula = formulaResult.Formula;
                result.FormulaType = formulaResult.FormulaType;

                if (formulaResult.Status == FamilyParameterHelpers.StatusApplied)
                {
                    result.Message = "Copied with its formula.";
                }
                else
                {
                    result.Message = "Copied; the formula was skipped.";
                    FamilyParameterHelpers.AddWarning(result, $"Formula was not copied: {formulaResult.Message}");
                }

                if (formulaResult.Warnings != null)
                {
                    foreach (string warning in formulaResult.Warnings)
                        FamilyParameterHelpers.AddWarning(result, warning);
                }
            }
        }
    }
}
