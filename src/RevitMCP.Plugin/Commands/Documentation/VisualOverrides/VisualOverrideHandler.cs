using System;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Commands
{
    public class VisualOverrideHandler
    {
        public VisualOverrideResult Execute(UIApplication app, VisualOverrideRequest request)
            => Execute(app, request, null);

        public VisualOverrideResult Execute(UIApplication app, VisualOverrideRequest request, Document? docOverride)
        {
            if (app == null) throw new ArgumentNullException(nameof(app));
            if (request == null) throw new ArgumentNullException(nameof(request));

            Document? doc = docOverride ?? app.ActiveUIDocument?.Document;
            if (doc == null)
            {
                return new VisualOverrideResult { Success = false, ErrorMessage = "No active document found in Revit." };
            }

            View? view = RevitElementResolvers.ResolveView(doc, request.ViewId, out string? viewError);
            if (view == null)
            {
                return new VisualOverrideResult { Success = false, ErrorMessage = viewError };
            }

            string action = request.Action?.Trim().ToLowerInvariant() ?? "override_graphics";
            var targetIds = ElementGraphicsOverrideService.ResolveTargetIds(doc, request.ElementIds);
            var result = new VisualOverrideResult { Action = action, ViewId = view.Id.ToLongId(), ViewName = view.Name };

            if (action == "inspect_view")
            {
                result.ViewSettings = ViewVisibilityConfigurator.CollectViewSettings(doc, view);
                result.Success = true;
                return result;
            }

            if (action == "isolate") return ElementGraphicsOverrideService.ExecuteIsolate(view, targetIds, result);
            if (action == "reset_isolate" || action == "reset_temporary_isolate")
                return ElementGraphicsOverrideService.ExecuteResetIsolate(view, result);

            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, action, "visual_override");
            using var tx = RevitTransactionHandle.Start(doc, txName);

            try
            {
                switch (action)
                {
                    case "override_graphics":
                        ElementGraphicsOverrideService.ApplyGraphicsOverride(doc, view, targetIds, request, result);
                        break;
                    case "reset_graphics":
                        ElementGraphicsOverrideService.ResetGraphicsOverride(view, targetIds, result);
                        break;
                    case "hide":
                        ElementGraphicsOverrideService.HideElements(doc, view, targetIds, result);
                        break;
                    case "unhide":
                        ElementGraphicsOverrideService.UnhideElements(view, targetIds, result);
                        break;
                    case "set_rebar_presentation":
                        ElementGraphicsOverrideService.SetRebarPresentation(doc, view, targetIds, request, result);
                        break;
                    case "configure_view":
                        ViewVisibilityConfigurator.ExecuteConfigureView(doc, view, request, result);
                        break;
                    default:
                        tx.RollBack();
                        return new VisualOverrideResult { Success = false, ErrorMessage = $"Unknown action '{action}'." };
                }

                TransactionStatus commitStatus = tx.Commit();
                if (commitStatus != TransactionStatus.Committed)
                {
                    result.AffectedElementIds?.Clear();
                    result.Success = false;
                    result.ErrorMessage = RevitTransactionHandle.FormatCommitFailure(commitStatus, null);
                    return result;
                }

                result.Success = true;
                return result;
            }
            catch (Exception ex)
            {
                if (tx.HasStarted() && !tx.HasEnded()) tx.RollBack();
                return new VisualOverrideResult { Success = false, ErrorMessage = ex.Message };
            }
        }
    }
}
