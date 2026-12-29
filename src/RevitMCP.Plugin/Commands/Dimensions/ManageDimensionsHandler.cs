using System;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Failures;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Commands.Dimensions
{
    public class ManageDimensionsHandler
    {
        public ManageDimensionsResult Execute(UIApplication app, ManageDimensionsRequest request)
            => Execute(app, request, null);

        public ManageDimensionsResult Execute(UIApplication app, ManageDimensionsRequest request, Document? docOverride)
        {
            if (app == null) throw new ArgumentNullException(nameof(app));
            if (request == null) throw new ArgumentNullException(nameof(request));

            string action = (request.Action ?? "inspect").Trim().ToLowerInvariant();
            var result = new ManageDimensionsResult { Action = action };

            var doc = docOverride ?? app.ActiveUIDocument?.Document;
            if (doc == null)
            {
                result.Success = false;
                result.ErrorMessage = "No active document open in Revit.";
                return result;
            }

            try
            {
                View targetView = DimensionViewHelpers.ResolveTargetView(doc, request);
                DimensionReferenceResolver.ValidateDimensionableView(targetView);

                result.ViewId = targetView.Id.ToLongId();
                result.ViewName = targetView.Name;
                result.ViewType = targetView.ViewType.ToString();
                result.Scale = targetView.Scale;

                if (action == "inspect")
                {
                    return DimensionInspector.Execute(doc, targetView, request, result);
                }

                var scriptContext = new WarningCollectorContext();
                string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, action, "dimensions");
                TransactionStatus commitStatus;

                using (var tx = RevitTransactionHandle.Start(doc, txName, scriptContext))
                {
                    switch (action)
                    {
                        case "create_linear":
                            LinearDimensionCreator.ExecuteCreateLinear(doc, targetView, request, result);
                            break;

                        case "create_linear_batch":
                            LinearDimensionCreator.ExecuteCreateLinearBatch(doc, targetView, request, result);
                            break;

                        case "create_spot_elevation":
                            SpotElevationCreator.Execute(doc, targetView, request, result);
                            break;

                        case "adjust_text":
                            DimensionTextAdjuster.ExecuteAdjustText(doc, targetView, request, result);
                            break;

                        case "adjust_text_batch":
                            DimensionTextAdjuster.ExecuteAdjustTextBatch(doc, targetView, request, result);
                            break;

                        default:
                            tx.RollBack();
                            result.Success = false;
                            result.ErrorMessage =
                                $"Unknown manage_dimensions action '{action}'. Supported: inspect, create_linear, create_linear_batch, create_spot_elevation, adjust_text, adjust_text_batch.";
                            return result;
                    }

                    commitStatus = tx.Commit();
                }

                result.Warnings = scriptContext.GetWarnings().ToList();

                if (commitStatus != TransactionStatus.Committed)
                {
                    ApplyCommitFailure(result, RevitTransactionHandle.FormatCommitFailure(commitStatus, scriptContext));
                    return result;
                }

                if (!ValidatePostCommitPersistence(doc, result))
                {
                    return result;
                }

                if (string.IsNullOrEmpty(result.ErrorMessage))
                {
                    result.Success = true;
                }
                return result;
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorMessage = $"manage_dimensions ({action}) failed: {ex.Message}";
                return result;
            }
        }

        private static void ApplyCommitFailure(ManageDimensionsResult result, string commitError)
        {
            result.Success = false;
            result.ErrorMessage = commitError;
            result.DimensionId = null;
            result.TextOverlaps = null;
            result.TotalOverlapCount = 0;

            if (result.BatchResults == null)
            {
                return;
            }

            foreach (var item in result.BatchResults)
            {
                if (item != null && item.Success)
                {
                    item.Success = false;
                    item.DimensionId = null;
                    item.ErrorMessage = commitError;
                }
            }

            result.SucceededCount = 0;
            result.FailedCount = result.BatchResults.Count;
        }

        private static bool ValidatePostCommitPersistence(Document doc, ManageDimensionsResult result)
        {
            if (result.DimensionId.HasValue &&
                doc.GetElement(ElementIdExtensions.FromLongId(result.DimensionId.Value)) == null)
            {
                long deletedId = result.DimensionId.Value;
                string reason = DimensionViewHelpers.FindWarningReason(result.Warnings, deletedId);
                result.DimensionId = null;
                result.Success = false;
                result.ErrorMessage = $"Dimension {deletedId} was deleted by Revit failure resolution during commit.{reason}";
                return false;
            }

            if (result.BatchResults == null)
            {
                return true;
            }

            bool anyDeleted = false;
            foreach (var item in result.BatchResults)
            {
                if (item != null &&
                    item.Success &&
                    item.DimensionId.HasValue &&
                    doc.GetElement(ElementIdExtensions.FromLongId(item.DimensionId.Value)) == null)
                {
                    long deletedId = item.DimensionId.Value;
                    string reason = DimensionViewHelpers.FindWarningReason(result.Warnings, deletedId);
                    item.Success = false;
                    item.DimensionId = null;
                    item.ErrorMessage = $"Dimension {deletedId} was deleted by Revit failure resolution during commit.{reason}";
                    anyDeleted = true;
                }
            }

            if (anyDeleted)
            {
                result.SucceededCount = result.BatchResults.Count(b => b != null && b.Success);
                result.FailedCount = result.BatchResults.Count(b => b == null || !b.Success);
                if (result.SucceededCount == 0 && result.BatchResults.Count > 0)
                {
                    result.Success = false;
                    result.ErrorMessage = "All created dimensions were deleted by Revit failure resolution during commit.";
                    return false;
                }
            }

            return true;
        }
    }
}
