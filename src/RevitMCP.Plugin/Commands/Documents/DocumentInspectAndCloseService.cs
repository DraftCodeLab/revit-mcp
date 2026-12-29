using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Failures;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.ModelFiles;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Plugin.Commands
{
    internal static class DocumentInspectAndCloseService
    {
        public static void ExecuteList(UIApplication app, ManageDocumentsResult result)
        {
            var activeDoc = app.ActiveUIDocument?.Document;
            var docList = new List<DocumentInfo>();

            foreach (Document doc in app.Application.Documents)
            {
                bool isActive = SameDocument(doc, activeDoc);
                var info = ToDocumentInfo(doc, isActive);
                docList.Add(info);
                if (isActive) result.ActiveDocument = info;
            }

            result.Documents = docList;
            result.Success = true;
            result.Message = docList.Count == 0
                ? "No documents are open. Use action 'new_project', 'new_family' or 'open' to create or open one."
                : $"Found {docList.Count} open document(s).";
        }

        public static void ExecuteActivate(UIApplication app, ManageDocumentsRequest request, ManageDocumentsResult result)
        {
            if (string.IsNullOrWhiteSpace(request.DocumentTitle) && string.IsNullOrWhiteSpace(request.FilePath))
            {
                result.Success = false;
                result.ErrorCode = "MISSING_TARGET";
                result.Message = "activate requires 'documentTitle' or 'filePath' to identify the open document. Call action 'list' to see open documents.";
                return;
            }

            Document? target = FindTargetDocument(app, request, allowFilePath: true);
            if (target == null)
            {
                result.Success = false;
                result.ErrorCode = "DOCUMENT_NOT_FOUND";
                result.Message = $"Open document '{DescribeTarget(request)}' was not found. Call action 'list' to see open documents.";
                return;
            }

            if (!TryActivateDocument(app, target, out string? activationError))
            {
                result.Success = false;
                result.ErrorCode = "ACTIVATION_FAILED";
                result.Message = $"Could not activate document '{target.Title}': {activationError}";
                return;
            }

            Document? activeDoc = app.ActiveUIDocument?.Document;
            result.ActiveDocument = activeDoc != null ? ToDocumentInfo(activeDoc, true) : null;
            result.Success = true;
            result.Message = $"Document '{target.Title}' is active.";
        }

        public static void ExecuteClose(UIApplication app, ManageDocumentsRequest request, Document? docOverride, ManageDocumentsResult result)
        {
            if (!TryResolveTarget(app, request, docOverride, allowFilePath: false, "close", result, out Document? doc)) return;

            string title = doc!.Title;
            bool doSave = request.Save ?? false;
            bool closingActive = SameDocument(app.ActiveUIDocument?.Document, doc);
            string? activationNote = null;

            if (closingActive)
            {
                Document? fallback = app.Application.Documents
                    .Cast<Document>()
                    .FirstOrDefault(d => !d.IsLinked && !SameDocument(d, doc));

                if (fallback == null)
                {
                    activationNote = " No other document was open to activate.";
                }
                else if (!TryActivateDocument(app, fallback, out string? activationError))
                {
                    activationNote = $" Could not activate '{fallback.Title}' before closing: {activationError}";
                }
            }

            doc.Close(doSave);

            Document? activeAfter = app.ActiveUIDocument?.Document;
            result.ActiveDocument = activeAfter != null ? ToDocumentInfo(activeAfter, true) : null;
            result.Success = true;
            result.Message = $"Document '{title}' closed (saved: {doSave})." + activationNote +
                (activeAfter != null ? $" Active document: '{activeAfter.Title}'." : " No active document remains.");
        }

        public static void RunWithDialogSuppression(UIApplication app, bool suppress, ManageDocumentsResult result, Action action)
        {
            if (!suppress)
            {
                action();
                return;
            }

            var suppressedWarnings = new List<WarningRecord>();
            using (var dialogManager = new SmartDialogManager(app))
            {
                dialogManager.BeginSuppression();

                EventHandler<Autodesk.Revit.DB.Events.FailuresProcessingEventArgs> failuresHandler = (_, e) =>
                {
                    var fa = e.GetFailuresAccessor();
                    foreach (var fm in fa.GetFailureMessages())
                    {
                        if (fm.GetSeverity() == FailureSeverity.Warning)
                        {
                            suppressedWarnings.Add(new WarningRecord
                            {
                                Severity = "Warning",
                                DefinitionId = fm.GetFailureDefinitionId().Guid.ToString(),
                                Message = fm.GetDescriptionText(),
                                ElementIds = fm.GetFailingElementIds().Select(id => id.ToLongId()).ToList(),
                                ActionTaken = "AutoSuppressed"
                            });
                            fa.DeleteWarning(fm);
                        }
                    }
                };

                app.Application.FailuresProcessing += failuresHandler;
                try { action(); }
                finally
                {
                    app.Application.FailuresProcessing -= failuresHandler;
                    dialogManager.EndSuppression();
                    result.SuppressedDialogs = dialogManager.GetCapturedDialogs().ToList();
                    result.SuppressedWarnings = suppressedWarnings;
                }
            }
        }

        public static bool TryResolveTarget(
            UIApplication app,
            ManageDocumentsRequest request,
            Document? docOverride,
            bool allowFilePath,
            string verb,
            ManageDocumentsResult result,
            out Document? doc)
        {
            doc = FindTargetDocument(app, request, allowFilePath, docOverride);
            if (doc != null) return true;

            result.Success = false;
            if (!string.IsNullOrWhiteSpace(request.DocumentTitle))
            {
                result.ErrorCode = "DOCUMENT_NOT_FOUND";
                result.Message = $"Open document '{request.DocumentTitle}' was not found. Call action 'list' to see open documents.";
            }
            else
            {
                result.ErrorCode = "NO_ACTIVE_DOCUMENT";
                result.Message = $"No active document open to {verb}.";
            }

            return false;
        }

        public static Document? FindTargetDocument(UIApplication app, ManageDocumentsRequest request, bool allowFilePath, Document? docOverride = null)
        {
            if (!string.IsNullOrWhiteSpace(request.DocumentTitle))
            {
                string title = request.DocumentTitle!.Trim();
                return app.Application.Documents
                    .Cast<Document>()
                    .FirstOrDefault(d => !d.IsLinked && string.Equals(d.Title?.Trim(), title, StringComparison.OrdinalIgnoreCase));
            }

            if (allowFilePath && !string.IsNullOrWhiteSpace(request.FilePath))
            {
                string fullPath;
                try { fullPath = Path.GetFullPath(request.FilePath!); }
                catch (Exception caughtEx) { ExceptionTrace.Log(nameof(DocumentInspectAndCloseService), caughtEx); return null; }

                return app.Application.Documents
                    .Cast<Document>()
                    .FirstOrDefault(d => !d.IsLinked && PathMatches(d, fullPath));
            }

            return docOverride ?? app.ActiveUIDocument?.Document;
        }

        public static bool TryActivateDocument(UIApplication app, Document target, out string? error)
        {
            if (SameDocument(app.ActiveUIDocument?.Document, target))
            {
                error = null;
                return true;
            }

            ModelPath? modelPath = GetDocumentModelPath(target);
            if (modelPath == null)
            {
                error = "the document has no saved file path or cloud path (it has never been saved). " +
                        "Save it first with save_as to activate it in the Revit UI, or inside execute_csharp call context.UseDocument(doc) " +
                        "to run Tools.* (inspect_family, family_parameters, etc.) directly against the in-memory document without UI activation.";
                return false;
            }

            try
            {
                UIDocument activated = app.OpenAndActivateDocument(modelPath, new OpenOptions(), false);
                if (SameDocument(activated?.Document, target))
                {
                    error = null;
                    return true;
                }

                error = $"Revit activated '{activated?.Document?.Title ?? "<unknown>"}' instead.";
                return false;
            }
            catch (Exception ex)
            {
                error = $"{ex.GetType().Name}: {ex.Message}";
                return false;
            }
        }

        public static bool SameDocument(Document? left, Document? right)
        {
            if (left == null || right == null) return false;
            if (ReferenceEquals(left, right) || left.Equals(right)) return true;
            return PathMatches(left, right.PathName);
        }

        public static bool PathMatches(Document doc, string? fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(doc.PathName)) return false;
            try
            {
                return string.Equals(Path.GetFullPath(doc.PathName), Path.GetFullPath(fullPath), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(DocumentInspectAndCloseService), caughtEx); return false; }
        }

        public static ModelPath? TryGetCentralModelPath(Document doc)
        {
            try
            {
                if (!doc.IsWorkshared || doc.IsDetached) return null;
                return doc.GetWorksharingCentralModelPath();
            }
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(DocumentInspectAndCloseService), caughtEx); return null; }
        }

        public static string ResolveWorksharingRole(Document doc, string? fallbackPath = null)
        {
            if (doc == null || !doc.IsWorkshared) return "non_workshared";

            bool isDetached = false;
            try { isDetached = doc.IsDetached; } catch (Exception caughtEx) { ExceptionTrace.Log(nameof(DocumentInspectAndCloseService), caughtEx); }
            if (isDetached) return "detached";

            string docPath = string.IsNullOrWhiteSpace(doc.PathName) ? (fallbackPath ?? string.Empty) : doc.PathName;
            string? centralModelPath = TryGetCentralPathString(doc);
            if (!string.IsNullOrWhiteSpace(centralModelPath) && !string.IsNullOrWhiteSpace(docPath))
            {
                return RevitFileInfoReader.PathsEqual(docPath, centralModelPath!) ? "central" : "local";
            }
            return "workshared_unknown";
        }

        public static DocumentInfo ToDocumentInfo(Document? doc, bool isActive, string? fallbackPath = null)
        {
            if (doc == null) return new DocumentInfo();

            string docPath = string.IsNullOrWhiteSpace(doc.PathName) ? (fallbackPath ?? string.Empty) : doc.PathName;
            bool isWorkshared = doc.IsWorkshared;
            bool isDetached = false;
            try { isDetached = doc.IsDetached; } catch (Exception caughtEx) { ExceptionTrace.Log(nameof(DocumentInspectAndCloseService), caughtEx); }

            string? centralModelPath = null;
            string worksharingRole = "non_workshared";
            if (isWorkshared)
            {
                if (isDetached)
                {
                    worksharingRole = "detached";
                }
                else
                {
                    centralModelPath = TryGetCentralPathString(doc);
                    worksharingRole = (!string.IsNullOrWhiteSpace(centralModelPath) && !string.IsNullOrWhiteSpace(docPath))
                        ? (RevitFileInfoReader.PathsEqual(docPath, centralModelPath!) ? "central" : "local")
                        : "workshared_unknown";
                }
            }

            return new DocumentInfo
            {
                Title = doc.Title,
                PathName = docPath,
                IsActive = isActive,
                IsWorkshared = isWorkshared,
                IsDetached = isDetached,
                WorksharingRole = worksharingRole,
                CentralModelPath = centralModelPath,
                IsModified = doc.IsModified,
                IsReadOnly = doc.IsReadOnly,
                IsFamilyDocument = doc.IsFamilyDocument
            };
        }

        private static ModelPath? GetDocumentModelPath(Document doc)
        {
            try
            {
                if (doc.IsModelInCloud)
                {
                    ModelPath? cloudPath = doc.GetCloudModelPath();
                    if (cloudPath != null) return cloudPath;
                }
            }
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(DocumentInspectAndCloseService), caughtEx); }

            if (string.IsNullOrWhiteSpace(doc.PathName)) return null;
            try { return ModelPathUtils.ConvertUserVisiblePathToModelPath(doc.PathName); }
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(DocumentInspectAndCloseService), caughtEx); return null; }
        }

        private static string? TryGetCentralPathString(Document doc)
        {
            ModelPath? centralMp = TryGetCentralModelPath(doc);
            if (centralMp == null || centralMp.Empty) return null;
            try { return ModelPathUtils.ConvertModelPathToUserVisiblePath(centralMp); }
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(DocumentInspectAndCloseService), caughtEx); return null; }
        }

        private static string DescribeTarget(ManageDocumentsRequest request) =>
            !string.IsNullOrWhiteSpace(request.DocumentTitle) ? request.DocumentTitle! : request.FilePath ?? string.Empty;
    }
}
