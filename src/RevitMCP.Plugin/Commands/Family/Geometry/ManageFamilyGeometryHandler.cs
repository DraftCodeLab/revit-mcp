using System;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Plugin.Commands
{
    /// <summary>
    /// Family Editor geometry, reference planes, 2D profile sketches, 3D forms (Extrusion/Sweep/Blend/Revolve),
    /// dimensional constraints, alignments (locks), and nested-family parameter associations.
    /// All coordinates and lengths are in mm; angles are in degrees.
    /// </summary>
    public class ManageFamilyGeometryHandler
    {
        public ManageFamilyGeometryResult Execute(UIApplication app, ManageFamilyGeometryRequest request)
            => Execute(app, request, null);

        public ManageFamilyGeometryResult Execute(UIApplication app, ManageFamilyGeometryRequest request, Document? docOverride)
        {
            if (app == null) throw new ArgumentNullException(nameof(app));
            if (request == null) throw new ArgumentNullException(nameof(request));

            Document? doc = docOverride ?? app.ActiveUIDocument?.Document;
            if (doc == null)
            {
                return new ManageFamilyGeometryResult { Success = false, ErrorMessage = "No active document found in Revit." };
            }

            if (!doc.IsFamilyDocument)
            {
                return new ManageFamilyGeometryResult { Success = false, ErrorMessage = "The active document is not a family document (.rfa). Open or create a family first." };
            }

            string action = request.Action?.Trim().ToLowerInvariant() ?? "create_reference_planes";
            var result = new ManageFamilyGeometryResult { Action = action };

            try
            {
                switch (action)
                {
                    case "create_reference_planes":
                        FamilyFormCreationService.ExecuteCreateReferencePlanes(doc, request, result);
                        break;

                    case "create_sketch":
                        FamilyFormCreationService.ExecuteCreateSketch(doc, request, result);
                        break;

                    case "create_form":
                        FamilyFormCreationService.ExecuteCreateForm(doc, request, result);
                        break;

                    case "add_constraint":
                        FamilyGeometryOperationService.ExecuteAddConstraint(doc, request, result);
                        break;

                    case "align_and_lock":
                        FamilyGeometryOperationService.ExecuteAlignAndLock(doc, request, result);
                        break;

                    case "associate_parameter":
                        FamilyGeometryOperationService.ExecuteAssociateParameter(doc, request, result);
                        break;

                    case "delete_elements":
                        FamilyGeometryOperationService.ExecuteDeleteElements(doc, request, result);
                        break;

                    default:
                        result.Success = false;
                        result.ErrorMessage = $"Unknown action '{request.Action}'. Supported: create_reference_planes, create_sketch, create_form, add_constraint, align_and_lock, associate_parameter, delete_elements.";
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
