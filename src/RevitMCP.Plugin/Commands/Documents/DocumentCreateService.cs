using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;

namespace RevitMCP.Plugin.Commands
{
    internal static class DocumentCreateService
    {
        public static void ExecuteNewProject(UIApplication app, ManageDocumentsRequest request, ManageDocumentsResult result)
        {
            string? template = null;
            if (!string.IsNullOrWhiteSpace(request.TemplatePath))
            {
                template = Path.GetFullPath(request.TemplatePath!);
                if (!File.Exists(template))
                {
                    result.Success = false;
                    result.ErrorCode = "TEMPLATE_NOT_FOUND";
                    result.Message = $"Project template not found: {template}";
                    return;
                }
            }
            else
            {
                string? defaultTemplate = null;
                try { defaultTemplate = app.Application.DefaultProjectTemplate; } catch (Exception caughtEx) { ExceptionTrace.Log(nameof(DocumentCreateService), caughtEx); }
                if (!string.IsNullOrWhiteSpace(defaultTemplate) && File.Exists(defaultTemplate)) template = defaultTemplate;
            }

            Document doc;
            try
            {
                doc = template != null
                    ? app.Application.NewProjectDocument(template)
                    : app.Application.NewProjectDocument(ResolveUnitSystem(request.Units));
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorCode = "CREATE_FAILED";
                result.Message = $"Failed to create a new project: {ex.GetType().Name}: {ex.Message}";
                return;
            }

            CompleteNewDocument(app, request, doc, template, "project", result);
        }

        public static void ExecuteNewFamily(UIApplication app, ManageDocumentsRequest request, ManageDocumentsResult result)
        {
            string? template;
            if (!string.IsNullOrWhiteSpace(request.TemplatePath))
            {
                template = Path.GetFullPath(request.TemplatePath!);
                if (!File.Exists(template))
                {
                    result.Success = false;
                    result.ErrorCode = "TEMPLATE_NOT_FOUND";
                    result.Message = $"Family template not found: {template}";
                    return;
                }
            }
            else
            {
                template = FindDefaultFamilyTemplate(app);
                if (template == null)
                {
                    result.Success = false;
                    result.ErrorCode = "TEMPLATE_NOT_FOUND";
                    result.Message = "No family template (.rft) was found. Pass templatePath explicitly or install the Revit family templates.";
                    return;
                }
            }

            Document doc;
            try { doc = app.Application.NewFamilyDocument(template); }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorCode = "CREATE_FAILED";
                result.Message = $"Failed to create a new family: {ex.GetType().Name}: {ex.Message}";
                return;
            }

            CompleteNewDocument(app, request, doc, template, "family", result);
        }

        public static void ExecuteEditFamily(UIApplication app, ManageDocumentsRequest request, Document? docOverride, ManageDocumentsResult result)
        {
            Document? sourceDoc = !string.IsNullOrWhiteSpace(request.DocumentTitle)
                ? DocumentInspectAndCloseService.FindTargetDocument(app, request, allowFilePath: false)
                : (docOverride ?? app.ActiveUIDocument?.Document);

            if (sourceDoc == null)
            {
                result.Success = false;
                result.ErrorCode = "NO_ACTIVE_DOCUMENT";
                result.Message = "No open project document to edit a family from.";
                return;
            }

            if (sourceDoc.IsFamilyDocument)
            {
                result.Success = false;
                result.ErrorCode = "NOT_A_PROJECT";
                result.Message = $"Document '{sourceDoc.Title}' is already a family document; edit_family requires a project document.";
                return;
            }

            Family? family = ResolveFamilyToEdit(sourceDoc, request, result);
            if (family == null) return;

            if (!family.IsEditable)
            {
                result.Success = false;
                result.ErrorCode = "FAMILY_NOT_EDITABLE";
                result.Message = $"Family '{family.Name}' is not editable (built-in or system family).";
                return;
            }

            Document? famDoc = sourceDoc.EditFamily(family);
            if (famDoc == null)
            {
                result.Success = false;
                result.ErrorCode = "EDIT_FAMILY_FAILED";
                result.Message = $"Revit returned null from EditFamily for '{family.Name}'.";
                return;
            }

            bool activate = request.Activate ?? request.ShowUi;
            if (!activate)
            {
                result.CreatedDocument = DocumentInspectAndCloseService.ToDocumentInfo(famDoc, false);
                Document? currentActive = app.ActiveUIDocument?.Document;
                result.ActiveDocument = currentActive != null ? DocumentInspectAndCloseService.ToDocumentInfo(currentActive, true) : null;
                result.Success = true;
                result.Message = $"Opened family '{family.Name}' ('{famDoc.Title}') in memory without UI activation. Inside execute_csharp, call context.UseDocument(famDoc) to use Tools.InspectFamily / Tools.FamilyParameters directly.";
                return;
            }

            string path;
            if (!string.IsNullOrWhiteSpace(request.SavePath))
            {
                path = SaveNewDocument(famDoc, request.SavePath, "family");
            }
            else
            {
                Directory.CreateDirectory(McpStorageContext.ScratchDirectory);
                PruneScratchDocuments();
                string safeName = string.Concat((family.Name ?? "family").Split(Path.GetInvalidFileNameChars())).Trim();
                if (string.IsNullOrWhiteSpace(safeName)) safeName = "family";
                path = Path.Combine(McpStorageContext.ScratchDirectory, $"{safeName}_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N").Substring(0, 6)}.rfa");
                famDoc.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = true });
            }

            string famLabel = family.Name ?? "family";
            ActivateSavedDocument(app, famDoc, path, "family", famLabel, result,
                successMsg: $"Opened family '{famLabel}' in the Revit Family Editor UI (scratch copy saved at '{path}'). Closing without saving or loading back leaves the source project untouched.");
        }

        private static Family? ResolveFamilyToEdit(Document sourceDoc, ManageDocumentsRequest request, ManageDocumentsResult result)
        {
            if (request.FamilyId.HasValue && request.FamilyId.Value > 0)
            {
                Element? elem = sourceDoc.GetElement(ElementIdExtensions.FromLongId(request.FamilyId.Value));
                Family? family = elem as Family ?? (elem as FamilySymbol)?.Family ?? (elem as FamilyInstance)?.Symbol?.Family;
                if (family != null) return family;

                result.Success = false;
                result.ErrorCode = "FAMILY_NOT_FOUND";
                result.Message = $"No loadable Family, FamilySymbol, or FamilyInstance with ID {request.FamilyId.Value} found in '{sourceDoc.Title}'.";
                return null;
            }

            if (string.IsNullOrWhiteSpace(request.FamilyName))
            {
                result.Success = false;
                result.ErrorCode = "MISSING_FAMILY_TARGET";
                result.Message = "Provide 'familyId' or 'familyName' for action 'edit_family'.";
                return null;
            }

            string query = request.FamilyName!.Trim();
            List<Family> allFamilies = new FilteredElementCollector(sourceDoc).OfClass(typeof(Family)).Cast<Family>().ToList();
            Family? exact = allFamilies.FirstOrDefault(f => string.Equals(f.Name, query, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;

            List<Family> partial = allFamilies.Where(f => !string.IsNullOrEmpty(f.Name) && f.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (partial.Count == 1) return partial[0];

            result.Success = false;
            if (partial.Count > 1)
            {
                string sample = string.Join(", ", partial.Take(5).Select(f => $"'{f.Name}'"));
                result.ErrorCode = "AMBIGUOUS_FAMILY_NAME";
                result.Message = $"Multiple families match '{query}' in '{sourceDoc.Title}': {sample}. Specify exact familyName or familyId.";
            }
            else
            {
                result.ErrorCode = "FAMILY_NOT_FOUND";
                result.Message = $"Family '{query}' was not found in '{sourceDoc.Title}'.";
            }
            return null;
        }

        private static void CompleteNewDocument(UIApplication app, ManageDocumentsRequest request, Document doc, string? template, string kind, ManageDocumentsResult result)
        {
            string title = doc.Title;
            bool activate = request.Activate ?? true;
            string templateName = string.IsNullOrWhiteSpace(template) ? "Revit default" : Path.GetFileName(template!);

            string path;
            try { path = SaveNewDocument(doc, request.SavePath, kind); }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorCode = "SAVE_FAILED";
                result.Message = $"New {kind} '{title}' was created but could not be saved: {ex.GetType().Name}: {ex.Message}";
                return;
            }

            if (!activate)
            {
                result.CreatedDocument = DocumentInspectAndCloseService.ToDocumentInfo(doc, false, path);
                Document? currentActive = app.ActiveUIDocument?.Document;
                result.ActiveDocument = currentActive != null ? DocumentInspectAndCloseService.ToDocumentInfo(currentActive, true) : null;
                result.Success = true;
                result.Message = $"Created new {kind} '{title}' from '{templateName}' and saved to '{path}' (left in the background).";
                return;
            }

            ActivateSavedDocument(app, doc, path, kind, title, result,
                successMsg: $"Created new {kind} '{title}' from '{templateName}', saved to '{path}' and activated.");
        }

        private static void ActivateSavedDocument(UIApplication app, Document doc, string path, string kind, string label, ManageDocumentsResult result, string successMsg)
        {
            string title = doc.Title;
            try
            {
                doc.Close(false);
                UIDocument uiDoc = app.OpenAndActivateDocument(ModelPathUtils.ConvertUserVisiblePathToModelPath(path), new OpenOptions(), false);
                Document activeDoc = uiDoc.Document;
                result.CreatedDocument = DocumentInspectAndCloseService.ToDocumentInfo(activeDoc, true, path);
                result.ActiveDocument = DocumentInspectAndCloseService.ToDocumentInfo(activeDoc, true);
                result.Success = true;
                result.Message = successMsg.Replace($"'{label}'", $"'{activeDoc.Title}'");
            }
            catch (Exception ex)
            {
                Document? reopened = null;
                try { reopened = app.Application.OpenDocumentFile(ModelPathUtils.ConvertUserVisiblePathToModelPath(path), new OpenOptions()); }
                catch (Exception caughtEx) { ExceptionTrace.Log(nameof(DocumentCreateService), caughtEx); }

                result.CreatedDocument = reopened != null
                    ? DocumentInspectAndCloseService.ToDocumentInfo(reopened, false, path)
                    : new DocumentInfo { Title = title, PathName = path, IsActive = false, IsFamilyDocument = kind == "family" };

                Document? currentActive = app.ActiveUIDocument?.Document;
                result.ActiveDocument = currentActive != null ? DocumentInspectAndCloseService.ToDocumentInfo(currentActive, true) : null;
                result.Success = true;
                result.Message = $"Created/opened {kind} '{label}' and saved to '{path}', but activation failed: {ex.Message}. Call action 'activate' with documentTitle '{title}'.";
            }
        }

        private static string SaveNewDocument(Document doc, string? requestedPath, string kind)
        {
            string extension = kind == "family" ? ".rfa" : ".rvt";
            string path;
            if (!string.IsNullOrWhiteSpace(requestedPath))
            {
                path = Path.GetFullPath(requestedPath!);
                if (!string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase)) path = Path.ChangeExtension(path, extension);
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            }
            else
            {
                PruneScratchDocuments();
                path = Path.Combine(McpStorageContext.ScratchDirectory, $"{kind}_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}{extension}");
            }

            doc.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = true });
            return path;
        }

        private static void PruneScratchDocuments()
        {
            try
            {
                DateTime cutoff = DateTime.UtcNow.AddDays(-7);
                foreach (string file in Directory.GetFiles(McpStorageContext.ScratchDirectory, "*.*"))
                {
                    bool isDoc = file.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".rfa", StringComparison.OrdinalIgnoreCase);
                    if (isDoc && File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        try { File.Delete(file); } catch (Exception caughtEx) { ExceptionTrace.Log(nameof(DocumentCreateService), caughtEx); }
                    }
                }
            }
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(DocumentCreateService), caughtEx); }
        }

        private static UnitSystem ResolveUnitSystem(string? units) =>
            string.Equals(units?.Trim(), "imperial", StringComparison.OrdinalIgnoreCase) ? UnitSystem.Imperial : UnitSystem.Metric;

        private static string? FindDefaultFamilyTemplate(UIApplication app)
        {
            string? root = null;
            try { root = app.Application.FamilyTemplatePath; } catch (Exception caughtEx) { ExceptionTrace.Log(nameof(DocumentCreateService), caughtEx); }
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return null;

            string[] files = Directory.GetFiles(root, "*.rft", SearchOption.AllDirectories);
            if (files.Length == 0) return null;

            string[] preferred = { "универсальная модель", "типовая модель.rft", "generic model.rft", "metric generic model.rft", "generic model" };
            foreach (string pattern in preferred)
            {
                string? match = files.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0);
                if (match != null) return match;
            }

            return files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).First();
        }
    }
}
