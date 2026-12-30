using System;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Plugin.Commands
{
    public class ManageDocumentsHandler
    {
        public ManageDocumentsResult Execute(UIApplication app, ManageDocumentsRequest request)
            => Execute(app, request, null);

        public ManageDocumentsResult Execute(UIApplication app, ManageDocumentsRequest request, Document? docOverride)
        {
            var result = new ManageDocumentsResult
            {
                Action = request.Action?.ToLowerInvariant() ?? "list"
            };

            bool suppress = request.SuppressDialogs ?? true;

            try
            {
                switch (result.Action)
                {
                    case "list":
                        DocumentInspectAndCloseService.ExecuteList(app, result);
                        break;

                    case "open":
                        DocumentInspectAndCloseService.RunWithDialogSuppression(app, suppress, result, () => DocumentOpenService.ExecuteOpen(app, request, result));
                        break;

                    case "new_project":
                        DocumentInspectAndCloseService.RunWithDialogSuppression(app, suppress, result, () => DocumentCreateService.ExecuteNewProject(app, request, result));
                        break;

                    case "new_family":
                        DocumentInspectAndCloseService.RunWithDialogSuppression(app, suppress, result, () => DocumentCreateService.ExecuteNewFamily(app, request, result));
                        break;

                    case "edit_family":
                        DocumentInspectAndCloseService.RunWithDialogSuppression(app, suppress, result, () => DocumentCreateService.ExecuteEditFamily(app, request, docOverride, result));
                        break;

                    case "activate":
                        DocumentInspectAndCloseService.RunWithDialogSuppression(app, suppress, result, () => DocumentInspectAndCloseService.ExecuteActivate(app, request, result));
                        break;

                    case "save":
                        DocumentInspectAndCloseService.RunWithDialogSuppression(app, suppress, result, () => DocumentSaveAndSyncService.ExecuteSave(app, request, docOverride, result));
                        break;

                    case "save_as":
                        DocumentInspectAndCloseService.RunWithDialogSuppression(app, suppress, result, () => DocumentSaveAndSyncService.ExecuteSaveAs(app, request, docOverride, result));
                        break;

                    case "close":
                        DocumentInspectAndCloseService.RunWithDialogSuppression(app, suppress, result, () => DocumentInspectAndCloseService.ExecuteClose(app, request, docOverride, result));
                        break;

                    case "sync_with_central":
                        DocumentInspectAndCloseService.RunWithDialogSuppression(app, suppress, result, () => DocumentSaveAndSyncService.ExecuteSyncWithCentral(app, request, docOverride, result));
                        break;

                    default:
                        result.Success = false;
                        result.ErrorCode = "INVALID_ACTION";
                        result.Message = $"Unknown action '{request.Action}'. Supported actions: list, open, new_project, new_family, edit_family, activate, save, save_as, close, sync_with_central.";
                        break;
                }

                if (result.Success && result.Action is "open" or "new_project" or "new_family" or "edit_family" or "activate" or "save_as" or "close")
                {
                    RevitMcpApp.TryRefreshDocumentsFromUiThread(app);
                }
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorCode = "DOCUMENT_ERROR";
                result.Message = $"{ex.GetType().Name}: {ex.Message}";
            }

            return result;
        }

        internal static string ResolveWorksharingRole(Document doc, string? fallbackPath = null)
            => DocumentInspectAndCloseService.ResolveWorksharingRole(doc, fallbackPath);
    }
}
