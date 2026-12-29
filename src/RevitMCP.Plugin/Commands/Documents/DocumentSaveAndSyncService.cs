using System;
using System.IO;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Plugin.Commands
{
    internal static class DocumentSaveAndSyncService
    {
        public static void ExecuteSave(UIApplication app, ManageDocumentsRequest request, Document? docOverride, ManageDocumentsResult result)
        {
            if (!DocumentInspectAndCloseService.TryResolveTarget(app, request, docOverride, allowFilePath: false, "save", result, out Document? doc)) return;

            if (doc!.IsReadOnly)
            {
                result.Success = false;
                result.ErrorCode = "READ_ONLY";
                result.Message = "Document is read-only and cannot be overwritten directly. Use save_as instead.";
                return;
            }

            doc.Save();
            result.Success = true;
            result.Message = doc.IsWorkshared && !doc.IsDetached
                ? $"Document '{doc.Title}' saved locally. Because this is a workshared model, changes are NOT yet synchronized with central; call action 'sync_with_central' only when the user asks to synchronize."
                : $"Document '{doc.Title}' saved successfully.";
        }

        public static void ExecuteSaveAs(UIApplication app, ManageDocumentsRequest request, Document? docOverride, ManageDocumentsResult result)
        {
            if (!DocumentInspectAndCloseService.TryResolveTarget(app, request, docOverride, allowFilePath: false, "save", result, out Document? doc)) return;

            if (string.IsNullOrWhiteSpace(request.FilePath))
            {
                result.Success = false;
                result.ErrorCode = "MISSING_FILEPATH";
                result.Message = "filePath parameter is required for save_as action.";
                return;
            }

            string targetPath = Path.GetFullPath(request.FilePath);
            string? dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

            doc!.SaveAs(targetPath, new SaveAsOptions { OverwriteExistingFile = true });
            result.Success = true;
            result.Message = $"Document '{doc.Title}' saved to '{targetPath}'.";
        }

        public static void ExecuteSyncWithCentral(UIApplication app, ManageDocumentsRequest request, Document? docOverride, ManageDocumentsResult result)
        {
            if (!DocumentInspectAndCloseService.TryResolveTarget(app, request, docOverride, allowFilePath: false, "sync", result, out Document? doc)) return;

            if (!doc!.IsWorkshared)
            {
                result.Success = false;
                result.ErrorCode = "NOT_WORKSHARED";
                result.Message = $"Document '{doc.Title}' is not a workshared model (cannot synchronize with central).";
                return;
            }

            if (doc.IsDetached)
            {
                result.Success = false;
                result.ErrorCode = "DETACHED_MODEL";
                result.Message = $"Document '{doc.Title}' is detached from central and cannot be synchronized with central. Use 'save_as' to save it as a new file.";
                return;
            }

            ModelPath? centralModelPath = DocumentInspectAndCloseService.TryGetCentralModelPath(doc);
            if (centralModelPath == null || centralModelPath.Empty)
            {
                result.Success = false;
                result.ErrorCode = "NO_CENTRAL_MODEL";
                result.Message = $"Document '{doc.Title}' has no central model path yet and cannot be synchronized with central.";
                return;
            }

            var syncOpts = new SynchronizeWithCentralOptions { SaveLocalAfter = true };
            if (!string.IsNullOrWhiteSpace(request.Comment)) syncOpts.Comment = request.Comment;
            syncOpts.SetRelinquishOptions(new RelinquishOptions(true));

            doc.SynchronizeWithCentral(new TransactWithCentralOptions(), syncOpts);
            result.Success = true;
            result.Message = $"Successfully synchronized '{doc.Title}' with central model.";
        }
    }
}
