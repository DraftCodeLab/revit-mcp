using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.Scripting;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Commands
{
    internal static class FamilyGeometryOperationService
    {
        public static void ExecuteAddConstraint(Document doc, ManageFamilyGeometryRequest request, ManageFamilyGeometryResult result)
        {
            if (request.References == null || request.References.Count == 0)
            {
                result.Success = false;
                result.ErrorMessage = "'references' is required for 'add_constraint'.";
                return;
            }

            string kind = (request.ConstraintKind ?? "linear").Trim().ToLowerInvariant();
            View view = FamilySketchHelpers.ResolveFamilyView(doc, request.ViewId);
            var warnings = new List<WarningRecord>();
            Dimension? dim;

            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, $"Add family {kind} constraint");

            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                var resolvedRefs = request.References
                    .Select(spec => FamilySketchHelpers.ResolveConstraintReference(doc, view, spec))
                    .ToList();

                if (kind == "radial")
                {
                    var (r, pt) = resolvedRefs[0];
                    dim = doc.FamilyCreate.NewRadialDimension(view, r, pt + view.RightDirection * (request.LineOffsetMm * FamilySketchHelpers.MmToFeet));
                }
                else if (kind == "angular")
                {
                    if (resolvedRefs.Count < 2) throw new ArgumentException("Angular constraint requires 2 references.");
                    XYZ mid = (resolvedRefs[0].Point + resolvedRefs[1].Point) * 0.5;
                    double rad = Math.Max(request.LineOffsetMm * FamilySketchHelpers.MmToFeet, 0.2);
                    Arc arc = Arc.Create(Plane.CreateByNormalAndOrigin(view.ViewDirection, mid), rad, 0, Math.PI * 0.5);
                    dim = doc.FamilyCreate.NewAngularDimension(view, arc, resolvedRefs[0].Ref, resolvedRefs[1].Ref);
                }
                else
                {
                    if (resolvedRefs.Count < 2) throw new ArgumentException("Linear/EQ constraint requires at least 2 references.");
                    var refArr = new ReferenceArray();
                    foreach (var item in resolvedRefs) refArr.Append(item.Ref);

                    XYZ p0 = ProjectToViewPlane(resolvedRefs[0].Point, view);
                    XYZ p1 = ProjectToViewPlane(resolvedRefs[resolvedRefs.Count - 1].Point, view);
                    XYZ? preferredDir = ResolveMeasurementDirection(doc, view, request.References[0]);
                    XYZ dir;
                    if (preferredDir != null)
                    {
                        double span = (p1 - p0).DotProduct(preferredDir);
                        if (Math.Abs(span) < 1e-6) span = 1.0;
                        p1 = p0 + preferredDir * span;
                        dir = (p1 - p0).Normalize();
                    }
                    else
                    {
                        XYZ rawDir = p1 - p0;
                        dir = rawDir.GetLength() < 1e-6 ? view.RightDirection : rawDir.Normalize();
                    }

                    XYZ offsetDir = view.ViewDirection.CrossProduct(dir);
                    if (offsetDir.GetLength() < 1e-6) offsetDir = view.RightDirection;
                    else offsetDir = offsetDir.Normalize();

                    double offFt = request.LineOffsetMm * FamilySketchHelpers.MmToFeet;
                    Line dimLine = Line.CreateBound(p0 + offsetDir * offFt, p1 + offsetDir * offFt);

                    dim = doc.FamilyCreate.NewLinearDimension(view, dimLine, refArr);
                    if (kind == "eq" && resolvedRefs.Count >= 3) dim.AreSegmentsEqual = true;
                }

                if (dim != null)
                {
                    if (!string.IsNullOrWhiteSpace(request.LabelParameter))
                    {
                        FamilyParameter? fp = doc.FamilyManager.get_Parameter(request.LabelParameter!.Trim());
                        if (fp == null) throw new ArgumentException($"FamilyParameter '{request.LabelParameter}' not found.");
                        dim.FamilyLabel = fp;
                    }

                    if (request.Lock)
                    {
                        try { dim.IsLocked = true; }
                        catch (Exception caughtEx) { ExceptionTrace.Log(nameof(FamilyGeometryOperationService), caughtEx); }
                    }
                }

                tx.Commit();
                warnings.AddRange(tx.CapturedWarnings);
            }

            long dimId = dim!.Id.ToLongId();
            result.Success = true;
            result.CreatedElementIds = new List<long> { dimId };
            result.AffectedElementIds = new List<long> { dimId };
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Message = $"Created family {kind} constraint (ID {dimId}).";
        }

        public static void ExecuteAlignAndLock(Document doc, ManageFamilyGeometryRequest request, ManageFamilyGeometryResult result)
        {
            if (request.Alignments == null || request.Alignments.Count == 0)
            {
                result.Success = false;
                result.ErrorMessage = "'alignments' is required for 'align_and_lock'.";
                return;
            }

            var createdIds = new List<long>();
            var details = new List<string>();
            var warnings = new List<WarningRecord>();

            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, "Align and lock in family");

            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                foreach (FamilyAlignmentSpec spec in request.Alignments)
                {
                    View view = FamilySketchHelpers.ResolveFamilyView(doc, spec.ViewId ?? request.ViewId);
                    var targetRef = FamilySketchHelpers.ResolveConstraintReference(doc, view, new FamilyConstraintRefSpec
                    {
                        RefPlaneName = spec.TargetRefPlaneName,
                        ElementId = spec.TargetElementId,
                        RefPart = spec.TargetFaceNormal != null ? "face" : "curve",
                        FaceNormal = spec.TargetFaceNormal
                    });

                    var sourceRef = FamilySketchHelpers.ResolveConstraintReference(doc, view, new FamilyConstraintRefSpec
                    {
                        ElementId = spec.SourceElementId,
                        RefPart = spec.SourceRefPart ?? (spec.SourceFaceNormal != null ? "face" : "curve"),
                        FaceNormal = spec.SourceFaceNormal
                    });

                    Dimension alignment = doc.FamilyCreate.NewAlignment(view, targetRef.Ref, sourceRef.Ref);
                    if (alignment != null)
                    {
                        if (spec.Lock)
                        {
                            try { alignment.IsLocked = true; }
                            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(FamilyGeometryOperationService), caughtEx); }
                        }
                        createdIds.Add(alignment.Id.ToLongId());
                        details.Add($"Aligned element {spec.SourceElementId} -> {spec.TargetRefPlaneName ?? spec.TargetElementId?.ToString()} (ID {alignment.Id.ToLongId()}, locked={spec.Lock})");
                    }
                }

                tx.Commit();
                warnings.AddRange(tx.CapturedWarnings);
            }

            result.Success = true;
            result.CreatedElementIds = createdIds;
            result.AffectedElementIds = createdIds;
            result.Details = details;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Message = $"Created {createdIds.Count} alignment constraint(s).";
        }

        public static void ExecuteAssociateParameter(Document doc, ManageFamilyGeometryRequest request, ManageFamilyGeometryResult result)
        {
            if (request.Associations == null || request.Associations.Count == 0)
            {
                result.Success = false;
                result.ErrorMessage = "'associations' is required for 'associate_parameter'.";
                return;
            }

            var affectedIds = new List<long>();
            var details = new List<string>();
            var warnings = new List<WarningRecord>();

            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, "Associate nested parameters");

            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                foreach (FamilyParameterAssociationSpec spec in request.Associations)
                {
                    Element? el = doc.GetElement(ElementIdExtensions.FromLongId(spec.ElementId));
                    if (el == null) throw new ArgumentException($"Element ID {spec.ElementId} not found.");

                    Parameter? elemParam = el.LookupParameter(spec.ElementParameterName.Trim());
                    if (elemParam == null && Enum.TryParse(spec.ElementParameterName.Trim(), true, out BuiltInParameter bip))
                    {
                        elemParam = el.get_Parameter(bip);
                    }
                    if (elemParam == null) throw new ArgumentException($"Parameter '{spec.ElementParameterName}' not found on element {spec.ElementId}.");

                    FamilyParameter? famParam = doc.FamilyManager.get_Parameter(spec.FamilyParameterName.Trim());
                    if (famParam == null) throw new ArgumentException($"FamilyParameter '{spec.FamilyParameterName}' not found in host family.");

                    doc.FamilyManager.AssociateElementParameterToFamilyParameter(elemParam, famParam);
                    affectedIds.Add(spec.ElementId);
                    details.Add($"Element {spec.ElementId}.{elemParam.Definition?.Name} <-> {famParam.Definition?.Name}");
                }

                tx.Commit();
                warnings.AddRange(tx.CapturedWarnings);
            }

            result.Success = true;
            result.AffectedElementIds = affectedIds.Distinct().ToList();
            result.Details = details;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Message = $"Associated {details.Count} parameter(s).";
        }

        public static void ExecuteDeleteElements(Document doc, ManageFamilyGeometryRequest request, ManageFamilyGeometryResult result)
        {
            if (request.ElementIds == null || request.ElementIds.Count == 0)
            {
                result.Success = false;
                result.ErrorMessage = "'elementIds' is required for 'delete_elements'.";
                return;
            }

            var toDelete = request.ElementIds.Distinct().Select(ElementIdExtensions.FromLongId).Where(id => doc.GetElement(id) != null).ToList();
            if (toDelete.Count == 0)
            {
                result.Success = false;
                result.ErrorMessage = "None of the specified elementIds exist in the family.";
                return;
            }

            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, "Delete family elements");
            ICollection<ElementId> deleted;

            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                deleted = doc.Delete(toDelete);
                tx.Commit();
            }

            result.Success = true;
            result.AffectedElementIds = deleted.Select(id => id.ToLongId()).ToList();
            result.Message = $"Deleted {deleted.Count} element(s) from family.";
        }

        private static XYZ ProjectToViewPlane(XYZ point, View view)
        {
            XYZ viewDir = view.ViewDirection;
            if (viewDir.GetLength() < 1e-6) return point;
            XYZ normal = viewDir.Normalize();
            double d = normal.DotProduct(point - view.Origin);
            return point - normal * d;
        }

        private static XYZ? ResolveMeasurementDirection(Document doc, View view, FamilyConstraintRefSpec spec)
        {
            ReferencePlane? rp = null;
            if (!string.IsNullOrWhiteSpace(spec.RefPlaneName))
            {
                rp = FamilySketchHelpers.FindRefPlaneByName(doc, spec.RefPlaneName);
            }
            else if (spec.ElementId.HasValue)
            {
                rp = doc.GetElement(ElementIdExtensions.FromLongId(spec.ElementId.Value)) as ReferencePlane;
            }

            if (rp == null) return null;

            XYZ viewDir = view.ViewDirection;
            XYZ normal = rp.Normal;
            if (viewDir.GetLength() >= 1e-6)
            {
                XYZ vn = viewDir.Normalize();
                normal = normal - vn * normal.DotProduct(vn);
            }

            return normal.GetLength() >= 1e-4 ? normal.Normalize() : null;
        }
    }
}
