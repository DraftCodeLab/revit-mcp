using System;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Plugin.Commands
{
    public class ManageSheetsHandler
    {
        public ManageSheetsResult Execute(UIApplication app, ManageSheetsRequest request)
            => Execute(app, request, null);

        public ManageSheetsResult Execute(UIApplication app, ManageSheetsRequest request, Document? docOverride)
        {
            if (app == null) throw new ArgumentNullException(nameof(app));
            if (request == null) throw new ArgumentNullException(nameof(request));

            Document? doc = docOverride ?? app.ActiveUIDocument?.Document;
            if (doc == null)
            {
                return new ManageSheetsResult { Success = false, ErrorMessage = "No active document found in Revit." };
            }

            string action = request.Action?.Trim().ToLowerInvariant() ?? "inspect";
            var result = new ManageSheetsResult { Action = action };

            try
            {
                switch (action)
                {
                    case "inspect":
                        SheetInspectionService.ExecuteInspect(doc, request, result);
                        break;
                    case "create_sheet":
                        SheetCrudService.ExecuteCreateSheet(doc, request, result);
                        break;
                    case "place_viewport":
                        SheetCrudService.ExecutePlaceViewport(doc, request, result);
                        break;
                    case "place_schedule":
                        SheetCrudService.ExecutePlaceSchedule(doc, request, result);
                        break;
                    case "move_viewport":
                        SheetCrudService.ExecuteMoveViewport(doc, request, result);
                        break;
                    case "align_viewports":
                        SheetCrudService.ExecuteAlignViewports(doc, request, result);
                        break;
                    case "duplicate_view":
                        SheetViewCreationService.ExecuteDuplicateView(doc, request, result);
                        break;
                    case "set_crop":
                        SheetViewCreationService.ExecuteSetCrop(doc, request, result);
                        break;
                    case "create_section":
                        SheetViewCreationService.ExecuteCreateSection(doc, request, result);
                        break;
                    case "create_callout":
                        SheetViewCreationService.ExecuteCreateCallout(doc, request, result);
                        break;
                    case "create_3d_view":
                        SheetView3DService.ExecuteCreate3DView(doc, request, result);
                        break;
                    case "set_3d_view":
                        SheetView3DService.ExecuteSet3DView(doc, request, result);
                        break;
                    default:
                        result.Success = false;
                        result.ErrorMessage = $"Unknown action '{request.Action}'. Supported: inspect, create_sheet, place_viewport, place_schedule, move_viewport, align_viewports, duplicate_view, set_crop, create_section, create_callout, create_3d_view, set_3d_view.";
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
