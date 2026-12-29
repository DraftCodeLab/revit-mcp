using System;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Plugin.Commands
{
    public class ManageProjectParametersHandler
    {
        public ManageProjectParametersResult Execute(UIApplication uiApp, ManageProjectParametersRequest request)
            => Execute(uiApp, request, null);

        public ManageProjectParametersResult Execute(UIApplication uiApp, ManageProjectParametersRequest request, Document? docOverride)
        {
            request ??= new ManageProjectParametersRequest();
            string action = (request.Action ?? "inspect_bindings").Trim().ToLowerInvariant();
            var result = new ManageProjectParametersResult { Action = action };

            try
            {
                Document? doc = docOverride ?? uiApp.ActiveUIDocument?.Document;
                if (doc == null)
                {
                    return ProjectParameterSharedFileService.Fail(result, "No active Revit document is open.");
                }

                if (doc.IsFamilyDocument)
                {
                    return ProjectParameterSharedFileService.Fail(
                        result,
                        "Active document is a family (.rfa). Use 'family_parameters' for Family Editor parameters; 'manage_project_parameters' operates on project (.rvt) documents.");
                }

                return action switch
                {
                    "inspect_bindings" => ProjectParameterBindingService.InspectBindings(doc, uiApp.Application, request, result),
                    "inspect_shared_file" => ProjectParameterSharedFileService.InspectSharedFile(doc, uiApp.Application, request, result),
                    "bind" => ProjectParameterBindingService.Bind(doc, uiApp.Application, request, result),
                    "update_binding" => ProjectParameterBindingService.UpdateBinding(doc, uiApp.Application, request, result),
                    "remove_binding" => ProjectParameterBindingService.RemoveBinding(doc, request, result),
                    _ => ProjectParameterSharedFileService.Fail(result, $"Unknown action '{request.Action}'. Supported: inspect_bindings, inspect_shared_file, bind, update_binding, remove_binding.")
                };
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorMessage = $"{ex.GetType().Name}: {ex.Message}";
                return result;
            }
        }
    }
}
