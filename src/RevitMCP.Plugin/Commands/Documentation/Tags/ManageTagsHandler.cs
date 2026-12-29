using System;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Plugin.Commands
{
    public class ManageTagsHandler
    {
        public ManageTagsResult Execute(UIApplication app, ManageTagsRequest request)
            => Execute(app, request, null);

        public ManageTagsResult Execute(UIApplication app, ManageTagsRequest request, Document? docOverride)
        {
            if (app == null) throw new ArgumentNullException(nameof(app));
            if (request == null) throw new ArgumentNullException(nameof(request));

            Document? doc = docOverride ?? app.ActiveUIDocument?.Document;
            if (doc == null)
            {
                return new ManageTagsResult { Success = false, ErrorMessage = "No active document found in Revit." };
            }

            View? view = RevitElementResolvers.ResolveView(doc, request.ViewId, out string? viewError);
            if (view == null)
            {
                return new ManageTagsResult { Success = false, ErrorMessage = viewError ?? "No active view found." };
            }

            string action = request.Action?.Trim().ToLowerInvariant() ?? "inspect";
            var result = new ManageTagsResult { Action = action, ViewId = view.Id.ToLongId(), ViewName = view.Name };

            try
            {
                switch (action)
                {
                    case "inspect":
                        TagInspectionService.ExecuteInspect(doc, view, result);
                        break;
                    case "tag_elements":
                        TagCreationService.ExecuteTagElements(doc, view, request, result);
                        break;
                    case "create_multi_reference":
                        TagCreationService.ExecuteCreateMultiReference(doc, view, request, result);
                        break;
                    case "move":
                        TagLayoutService.ExecuteMove(doc, view, request, result);
                        break;
                    case "delete":
                        TagCreationService.ExecuteDelete(doc, request, result);
                        break;
                    default:
                        result.Success = false;
                        result.ErrorMessage = $"Unknown action '{request.Action}'. Supported: inspect, tag_elements, create_multi_reference, move, delete.";
                        break;
                }
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorMessage = $"{ex.GetType().Name}: {ex.Message}";
            }

            return result;
        }
    }
}
