using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Shared;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.ModelFiles;
using RevitMCP.Shared.Session;

namespace RevitMCP.Plugin.Commands
{
    internal static class DocumentOpenService
    {
        public static void ExecuteOpen(UIApplication app, ManageDocumentsRequest request, ManageDocumentsResult result)
        {
            if (string.IsNullOrWhiteSpace(request.FilePath))
            {
                result.Success = false;
                result.ErrorCode = "MISSING_FILEPATH";
                result.Message = "filePath parameter is required to open a document.";
                return;
            }

            string fullPath = Path.GetFullPath(request.FilePath);
            if (!File.Exists(fullPath))
            {
                result.Success = false;
                result.ErrorCode = "FILE_NOT_FOUND";
                result.Message = $"File not found at path: {fullPath}";
                return;
            }

            bool activate = request.Activate ?? request.ShowUi;
            string detachMode = request.DetachMode?.ToLowerInvariant() ?? "none";
            bool detach = detachMode != "none";
            bool createLocal = request.CreateLocal;

            if (createLocal && detach)
            {
                result.Success = false;
                result.ErrorCode = "CONFLICTING_OPEN_OPTIONS";
                result.Message = "createLocal=true cannot be combined with detachMode. Choose either createLocal=true for a local copy linked to central, or detachMode ('preserve_worksets'/'discard_worksets') for a detached copy.";
                return;
            }

            string hostVersion = app.Application.VersionNumber;
            ModelFileInfo? fileInfo = RevitFileInfoReader.TryRead(fullPath, out string? versionReadError);
            result.SavedInVersion = fileInfo?.SavedInVersion;
            result.SavedInBuild = fileInfo?.Build;

            int currentPid = Process.GetCurrentProcess().Id;

            // Block opening a document that is already open in this Revit instance (matched by file path,
            // or by central model path for workshared models / local copies).
            OpenDocumentMatch? localMatch = FindMatchInCurrentInstance(app, currentPid, hostVersion, fullPath, fileInfo);
            if (localMatch != null)
            {
                result.Success = false;
                result.ErrorCode = "DOCUMENT_ALREADY_OPEN";
                result.Message = OpenDocumentMatcher.FormatAlreadyOpenRejectionMessage(localMatch, fullPath, isSameInstance: true);
                return;
            }

            // Block opening a document that is already open in any other running Revit instance.
            OpenDocumentMatch? otherInstanceMatch = OpenDocumentMatcher.FindMatch(
                SessionRegistry.GetActiveSessions(),
                fullPath,
                fileInfo,
                excludeProcessId: currentPid);
            if (otherInstanceMatch != null)
            {
                result.Success = false;
                result.ErrorCode = "DOCUMENT_ALREADY_OPEN";
                result.Message = OpenDocumentMatcher.FormatAlreadyOpenRejectionMessage(otherInstanceMatch, fullPath, isSameInstance: false);
                return;
            }

            if (!string.IsNullOrEmpty(fileInfo?.SavedInVersion))
            {
                int cmp = RevitFileInfoReader.CompareVersions(fileInfo!.SavedInVersion, hostVersion);
                if (cmp > 0)
                {
                    result.Success = false;
                    result.ErrorCode = "FILE_NEWER_THAN_HOST";
                    result.Message = $"The model was saved in Revit {fileInfo.SavedInVersion}, but this Revit instance is {hostVersion} and Revit cannot open a model from a newer release. Call inspect_model_file, then launch_revit with version '{fileInfo.SavedInVersion}' (or newer) and open the model in that instance.";
                    return;
                }

                if (cmp < 0 && request.AllowUpgrade != true)
                {
                    result.Success = false;
                    result.ErrorCode = "UPGRADE_REQUIRES_CONFIRMATION";
                    result.Message = $"The model was saved in Revit {fileInfo.SavedInVersion}; opening it in Revit {hostVersion} upgrades the file format. This is a last resort, not a convenience: the upgrade cannot be undone once the model is saved and it locks out everyone on the older release. Ask the user for explicit permission and retry with allowUpgrade=true, or open the model in Revit {fileInfo.SavedInVersion} instead (inspect_model_file, then launch_revit).";
                    return;
                }

                result.OpenedWithUpgrade = cmp < 0;
            }
            else
            {
                result.VersionCheckError = versionReadError ?? "The file version could not be read.";
            }

            DetachFromCentralOption detachOption = detachMode == "discard_worksets"
                ? DetachFromCentralOption.DetachAndDiscardWorksets
                : DetachFromCentralOption.DetachAndPreserveWorksets;

            bool isCentralFile = string.Equals(fileInfo?.WorksharingRole, "central", StringComparison.OrdinalIgnoreCase);
            if (createLocal)
            {
                if (fileInfo?.IsWorkshared == false)
                {
                    result.Success = false;
                    result.ErrorCode = "NOT_WORKSHARED";
                    result.Message = $"File '{fullPath}' is not a workshared model; omit createLocal to open it normally.";
                    return;
                }
            }
            else if (!detach && isCentralFile && request.AllowDirectCentralOpen != true)
            {
                result.Success = false;
                result.ErrorCode = "CENTRAL_MODEL_REQUIRES_MODE";
                result.Message = $"'{fullPath}' is a workshared CENTRAL model. Opening a central model directly is unsafe for team workflows. Pass createLocal=true to create and open a local copy in Revit's configured local files directory (supports both local 'save' and 'sync_with_central'), or pass detachMode='preserve_worksets'/'discard_worksets' for a detached copy. Set allowDirectCentralOpen=true ONLY if the user explicitly asked to open the central file directly.";
                return;
            }

            string pathToOpen = fullPath;
            ModelPath modelPath;
            try { modelPath = ModelPathUtils.ConvertUserVisiblePathToModelPath(fullPath); }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorCode = "INVALID_PATH";
                result.Message = $"Failed to convert path to ModelPath: {ex.Message}";
                return;
            }

            if (createLocal)
            {
                string localTargetPath;
                try { localTargetPath = ResolveLocalCopyPath(app, fullPath); }
                catch (Exception ex)
                {
                    result.Success = false;
                    result.ErrorCode = "INVALID_LOCAL_PATH";
                    result.Message = $"Failed to resolve Revit local files directory: {ex.Message}";
                    return;
                }

                try
                {
                    ModelPath localModelPath = ModelPathUtils.ConvertUserVisiblePathToModelPath(localTargetPath);
                    WorksharingUtils.CreateNewLocal(modelPath, localModelPath);
                    modelPath = localModelPath;
                    pathToOpen = localTargetPath;
                    result.LocalCopyPath = localTargetPath;
                }
                catch (Exception ex)
                {
                    result.Success = false;
                    result.ErrorCode = "CREATE_LOCAL_FAILED";
                    result.Message = $"Failed to create local copy at '{localTargetPath}': {ex.GetType().Name}: {ex.Message}";
                    return;
                }
            }

            var openOptions = new OpenOptions { Audit = request.Audit };
            if (detach) openOptions.DetachFromCentralOption = detachOption;
            var worksetConfig = BuildWorksetConfiguration(request.Worksets, modelPath);
            if (worksetConfig != null) openOptions.SetOpenWorksetsConfiguration(worksetConfig);

            Document openedDoc = activate
                ? app.OpenAndActivateDocument(modelPath, openOptions, false).Document
                : app.Application.OpenDocumentFile(modelPath, openOptions);

            bool openedIsActive = DocumentInspectAndCloseService.SameDocument(openedDoc, app.ActiveUIDocument?.Document);
            result.ActiveDocument = DocumentInspectAndCloseService.ToDocumentInfo(openedDoc, openedIsActive, pathToOpen);
            result.Success = true;
            result.Message = createLocal
                ? (openedIsActive
                    ? $"Created local copy at '{pathToOpen}' and opened '{openedDoc.Title}' (workshared local copy: use 'save' to save locally, 'sync_with_central' only when the user asks to synchronize with central)."
                    : $"Created local copy at '{pathToOpen}' and opened '{openedDoc.Title}' in the background.")
                : (openedIsActive
                    ? $"Successfully opened and activated document '{openedDoc.Title}'."
                    : $"Successfully opened document '{openedDoc.Title}' in the background.");
        }

        private static OpenDocumentMatch? FindMatchInCurrentInstance(
            UIApplication app,
            int currentPid,
            string hostVersion,
            string requestedFullPath,
            ModelFileInfo? requestedFileInfo)
        {
            Document? activeDoc = app.ActiveUIDocument?.Document;
            foreach (Document doc in app.Application.Documents)
            {
                if (doc.IsLinked) continue;
                bool isActive = DocumentInspectAndCloseService.SameDocument(doc, activeDoc);
                DocumentInfo docInfo = DocumentInspectAndCloseService.ToDocumentInfo(doc, isActive);
                var openDocInfo = new SessionOpenDocumentInfo
                {
                    Title = docInfo.Title,
                    PathName = string.IsNullOrWhiteSpace(docInfo.PathName) ? null : docInfo.PathName,
                    IsActive = docInfo.IsActive,
                    IsWorkshared = docInfo.IsWorkshared,
                    IsDetached = docInfo.IsDetached,
                    WorksharingRole = docInfo.WorksharingRole,
                    CentralModelPath = docInfo.CentralModelPath,
                    IsFamilyDocument = docInfo.IsFamilyDocument
                };

                if (OpenDocumentMatcher.IsMatch(openDocInfo, requestedFullPath, requestedFileInfo, out string matchedBy, out string? matchedCentral))
                {
                    return new OpenDocumentMatch
                    {
                        Session = new RevitSessionInfo
                        {
                            ProcessId = currentPid,
                            RevitVersion = hostVersion
                        },
                        Document = openDocInfo,
                        MatchedBy = matchedBy,
                        MatchedCentralModelPath = matchedCentral
                    };
                }
            }

            return null;
        }

        private static string ResolveLocalCopyPath(UIApplication app, string centralFullPath)
        {
            string? userDataFolder = null;
            string? revitVersion = null;
            try { userDataFolder = app.Application.CurrentUsersDataFolderPath; } catch (Exception caughtEx) { ExceptionTrace.Log(nameof(DocumentOpenService), caughtEx); }
            try { revitVersion = app.Application.VersionNumber; } catch (Exception caughtEx) { ExceptionTrace.Log(nameof(DocumentOpenService), caughtEx); }

            string? baseDir = RevitIniPaths.TryReadRevitLocalFilesDirectory(userDataFolder, revitVersion);
            if (string.IsNullOrWhiteSpace(baseDir)) baseDir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrWhiteSpace(baseDir)) baseDir = McpStorageContext.ScratchDirectory;
            Directory.CreateDirectory(baseDir!);

            string baseName = Path.GetFileNameWithoutExtension(centralFullPath);
            if (string.IsNullOrWhiteSpace(baseName)) baseName = "Model";

            string rawUser = string.Empty;
            try { rawUser = app.Application.Username ?? string.Empty; } catch (Exception caughtEx) { ExceptionTrace.Log(nameof(DocumentOpenService), caughtEx); }
            if (string.IsNullOrWhiteSpace(rawUser)) rawUser = Environment.UserName ?? "user";

            string safeUser = SanitizeSegment(rawUser, "user");
            string safeBase = SanitizeSegment(baseName, "Model");

            string candidate = Path.Combine(baseDir!, $"{safeBase}_{safeUser}.rvt");
            if (!File.Exists(candidate)) return candidate;

            string stamped = Path.Combine(baseDir!, $"{safeBase}_{safeUser}_{DateTime.Now:yyyyMMdd_HHmmss}.rvt");
            return !File.Exists(stamped) ? stamped : Path.Combine(baseDir!, $"{safeBase}_{safeUser}_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.rvt");
        }

        private static string SanitizeSegment(string value, string fallback)
        {
            string cleaned = string.Concat(value.Split(Path.GetInvalidFileNameChars())).Trim();
            return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
        }

        private static WorksetConfiguration? BuildWorksetConfiguration(object? worksets, ModelPath modelPath)
        {
            if (worksets == null) return null;

            var patterns = new List<string>();
            if (worksets is string str)
            {
                switch (str.ToLowerInvariant())
                {
                    case "all": return new WorksetConfiguration(WorksetConfigurationOption.OpenAllWorksets);
                    case "none": return new WorksetConfiguration(WorksetConfigurationOption.CloseAllWorksets);
                    case "editable": return new WorksetConfiguration(WorksetConfigurationOption.OpenLastViewed);
                    default: patterns.Add(str); break;
                }
            }
            else if (worksets is System.Text.Json.JsonElement je && je.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var item in je.EnumerateArray())
                {
                    if (item.ValueKind == System.Text.Json.JsonValueKind.String) patterns.Add(item.GetString()!);
                }
            }
            else if (worksets is IEnumerable<string> strList) patterns.AddRange(strList);
            else if (worksets is IEnumerable<object> objList) patterns.AddRange(objList.Select(o => o?.ToString() ?? string.Empty));

            if (patterns.Count == 0) return new WorksetConfiguration(WorksetConfigurationOption.OpenAllWorksets);

            try
            {
                IList<WorksetPreview> previews = WorksharingUtils.GetUserWorksetInfo(modelPath);
                if (previews == null || previews.Count == 0) return null;

                var matchedIds = previews
                    .Where(wp => !string.IsNullOrEmpty(wp.Name) && patterns.Any(p => !string.IsNullOrEmpty(p) && wp.Name.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0))
                    .Select(wp => wp.Id)
                    .ToList();

                var config = new WorksetConfiguration(WorksetConfigurationOption.CloseAllWorksets);
                if (matchedIds.Count > 0) config.Open(matchedIds);
                return config;
            }
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(DocumentOpenService), caughtEx); return null; }
        }
    }
}
