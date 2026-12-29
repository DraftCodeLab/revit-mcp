using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Plugin.Commands
{
    /// <summary>
    /// Thin orchestrator for family parameter CRUD, formulas, copy, lookup tables, and flex tests
    /// in the Revit Family Editor.
    /// </summary>
    public class FamilyParametersHandler
    {
        public static List<LookupTableInfo> CollectLookupTables(Document doc)
            => FamilyLookupTableService.CollectLookupTables(doc);

        public FamilyParametersResult Execute(UIApplication app, FamilyParametersRequest request)
            => Execute(app, request, null);

        public FamilyParametersResult Execute(UIApplication app, FamilyParametersRequest request, Document? docOverride)
        {
            string action = (request.Action ?? "list").Trim().ToLowerInvariant();

            var result = new FamilyParametersResult
            {
                Action = action,
                DryRun = request.DryRun
            };

            Document? doc = docOverride ?? app.ActiveUIDocument?.Document;
            if (doc == null)
            {
                result.Success = false;
                result.ErrorMessage = "No active document.";
                return result;
            }

            if (!doc.IsFamilyDocument)
            {
                result.Success = false;
                result.ErrorMessage = "The active document is not a family document. Open a .rfa in the Family Editor first.";
                return result;
            }

            FamilyManager familyManager = doc.FamilyManager;
            if (familyManager == null)
            {
                result.Success = false;
                result.ErrorMessage = "The family manager is not available for this document.";
                return result;
            }

            switch (action)
            {
                case "list":
                    FamilyParameterCrudService.ExecuteList(familyManager, request, result);
                    return result;

                case "list_lookup_tables":
                    result.LookupTables = FamilyLookupTableService.CollectLookupTables(doc);
                    result.Success = true;
                    result.Message = $"Found {result.LookupTables.Count} lookup table(s) in family '{doc.Title}'.";
                    return result;

                case "import_lookup_table":
                    FamilyLookupTableService.ExecuteImport(doc, familyManager, request, result);
                    return result;

                case "export_lookup_table":
                    FamilyLookupTableService.ExecuteExport(doc, request, result);
                    return result;

                case "remove_lookup_table":
                    FamilyLookupTableService.ExecuteRemove(doc, request, result);
                    return result;

                case "flex_test":
                    FamilyFlexTestService.ExecuteFlexTest(doc, familyManager, request, result);
                    return result;
            }

            if (!IsSupportedAction(action))
            {
                result.Success = false;
                result.ErrorMessage = action == "make_reporting"
                    ? $"Action '{action}' is planned but not implemented yet. Available: list, add, remove, update, rename, set_formula, copy, list_lookup_tables, import_lookup_table, export_lookup_table, remove_lookup_table, flex_test."
                    : $"Unknown action '{action}'. Available: list, add, remove, update, rename, set_formula, copy, list_lookup_tables, import_lookup_table, export_lookup_table, remove_lookup_table, flex_test.";
                return result;
            }

            string? onError = FamilyParameterHelpers.Normalize(request.OnError);
            if (onError != null &&
                !string.Equals(onError, "rollback", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(onError, "continue", StringComparison.OrdinalIgnoreCase))
            {
                result.Success = false;
                result.ErrorMessage = $"Unknown onError value '{onError}'. Use 'rollback' (default) or 'continue'.";
                return result;
            }

            bool continueOnError = onError == null
                ? (request.DryRun || action == "copy")
                : string.Equals(onError, "continue", StringComparison.OrdinalIgnoreCase);

            if (action == "copy")
            {
                FamilyParameterCopyService.ExecuteCopy(app, doc, familyManager, request, continueOnError, result);
                return result;
            }

            List<FamilyParameterEditItem> items = request.Items ?? new List<FamilyParameterEditItem>();
            if (items.Count == 0)
            {
                result.Success = false;
                result.ErrorMessage = $"The 'items' list is required for action '{action}'.";
                return result;
            }

            FamilyParameterCrudService.ExecuteBatch(app, doc, familyManager, request, action, items, continueOnError, result);
            return result;
        }

        private static bool IsSupportedAction(string action)
            => action == "add" || action == "remove" || action == "update" ||
               action == "rename" || action == "set_formula" || action == "copy";
    }
}
