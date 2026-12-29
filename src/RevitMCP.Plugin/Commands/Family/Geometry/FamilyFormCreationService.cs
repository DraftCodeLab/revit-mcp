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
    internal static class FamilyFormCreationService
    {
        public static void ExecuteCreateReferencePlanes(Document doc, ManageFamilyGeometryRequest request, ManageFamilyGeometryResult result)
        {
            bool hasPlanes = request.Planes != null && request.Planes.Count > 0;
            bool hasPairs = request.SymmetricPairs != null && request.SymmetricPairs.Count > 0;
            if (!hasPlanes && !hasPairs)
            {
                result.Success = false;
                result.ErrorMessage = "'planes' or 'symmetricPairs' is required for 'create_reference_planes'.";
                return;
            }

            View view = FamilySketchHelpers.ResolveFamilyView(doc, request.ViewId);
            var createdIds = new List<long>();
            var details = new List<string>();
            var warnings = new List<WarningRecord>();

            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, "Create reference planes");

            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                if (hasPlanes)
                {
                    foreach (FamilyRefPlaneSpec spec in request.Planes!)
                    {
                        XYZ bubble = FamilySketchHelpers.ToXyzFeet(spec.BubbleEndMm);
                        XYZ free = FamilySketchHelpers.ToXyzFeet(spec.FreeEndMm);
                        XYZ cutVec = spec.CutVecMm != null
                            ? new XYZ(spec.CutVecMm.X, spec.CutVecMm.Y, spec.CutVecMm.Z).Normalize()
                            : view.ViewDirection;
                        if (cutVec.GetLength() < 1e-6) cutVec = XYZ.BasisZ;

                        ReferencePlane rp = doc.FamilyCreate.NewReferencePlane(bubble, free, cutVec, view);
                        if (!string.IsNullOrWhiteSpace(spec.Name)) rp.Name = spec.Name!.Trim();
                        if (!string.IsNullOrWhiteSpace(spec.IsReference)) FamilySketchHelpers.ApplyIsReference(rp, spec.IsReference!);
                        if (spec.Pin) rp.Pinned = true;

                        long id = rp.Id.ToLongId();
                        createdIds.Add(id);
                        details.Add($"RefPlane '{rp.Name}' (ID {id})");
                    }
                }

                if (hasPairs)
                {
                    doc.Regenerate();
                    foreach (FamilySymmetricPairSpec pair in request.SymmetricPairs!)
                    {
                        ReferencePlane? p1 = FamilySketchHelpers.FindRefPlaneByName(doc, pair.FirstPlane);
                        ReferencePlane? pc = FamilySketchHelpers.FindRefPlaneByName(doc, pair.CenterPlane);
                        ReferencePlane? p2 = FamilySketchHelpers.FindRefPlaneByName(doc, pair.SecondPlane);
                        if (p1 == null || pc == null || p2 == null)
                            throw new ArgumentException($"SymmetricPair planes not found: '{pair.FirstPlane}', '{pair.CenterPlane}', '{pair.SecondPlane}'.");

                        XYZ pt1 = FamilySketchHelpers.ProjectMidpointToView(p1, view);
                        XYZ pt2 = FamilySketchHelpers.ProjectMidpointToView(p2, view);
                        XYZ dir = pt2 - pt1;
                        if (dir.GetLength() < 1e-6) throw new ArgumentException($"Planes '{pair.FirstPlane}' and '{pair.SecondPlane}' coincide.");
                        XYZ offsetDir = view.ViewDirection.CrossProduct(dir.Normalize()).Normalize();
                        double offFt = pair.LineOffsetMm * FamilySketchHelpers.MmToFeet;

                        if (pair.Equal)
                        {
                            var eqRefs = new ReferenceArray();
                            eqRefs.Append(p1.GetReference());
                            eqRefs.Append(pc.GetReference());
                            eqRefs.Append(p2.GetReference());
                            Line eqLine = Line.CreateBound(pt1 + offsetDir * offFt, pt2 + offsetDir * offFt);
                            Dimension eqDim = doc.FamilyCreate.NewLinearDimension(view, eqLine, eqRefs);
                            eqDim.AreSegmentsEqual = true;
                            createdIds.Add(eqDim.Id.ToLongId());
                            details.Add($"EQ dim ({pair.FirstPlane}/{pair.CenterPlane}/{pair.SecondPlane}, ID {eqDim.Id.ToLongId()})");
                        }

                        if (!string.IsNullOrWhiteSpace(pair.OverallLabelParameter))
                        {
                            FamilyParameter? fp = doc.FamilyManager.get_Parameter(pair.OverallLabelParameter!.Trim());
                            if (fp == null) throw new ArgumentException($"FamilyParameter '{pair.OverallLabelParameter}' not found.");
                            var ovRefs = new ReferenceArray();
                            ovRefs.Append(p1.GetReference());
                            ovRefs.Append(p2.GetReference());
                            Line ovLine = Line.CreateBound(pt1 + offsetDir * (offFt * 1.6), pt2 + offsetDir * (offFt * 1.6));
                            Dimension ovDim = doc.FamilyCreate.NewLinearDimension(view, ovLine, ovRefs);
                            ovDim.FamilyLabel = fp;
                            createdIds.Add(ovDim.Id.ToLongId());
                            details.Add($"Label dim '{fp.Definition?.Name}' (ID {ovDim.Id.ToLongId()})");
                        }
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
            result.Message = $"Created {createdIds.Count} reference plane/dimension element(s).";
        }

        public static void ExecuteCreateSketch(Document doc, ManageFamilyGeometryRequest request, ManageFamilyGeometryResult result)
        {
            if (request.Loops == null || request.Loops.Count == 0)
            {
                result.Success = false;
                result.ErrorMessage = "'loops' is required for 'create_sketch'.";
                return;
            }

            string kind = (request.CurveKind ?? "detail").Trim().ToLowerInvariant();
            View view = FamilySketchHelpers.ResolveFamilyView(doc, request.ViewId);
            var createdIds = new List<long>();
            var warnings = new List<WarningRecord>();

            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, $"Create family {kind} sketch");

            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                SketchPlane? sp = kind == "model"
                    ? FamilySketchHelpers.ResolveOrCreateSketchPlane(doc, view, request.WorkPlaneName)
                    : null;

                GraphicsStyle? gStyle = FamilySketchHelpers.ResolveSubcategoryStyle(doc, request.Subcategory);

                foreach (List<ContourVertexMm> loop in request.Loops)
                {
                    List<Curve> curves = FamilySketchHelpers.BuildCurvesFrom2DVertices(loop, view, sp?.GetPlane(), request.CloseLoops);
                    foreach (Curve c in curves)
                    {
                        CurveElement ce = kind == "model"
                            ? doc.FamilyCreate.NewModelCurve(c, sp!)
                            : (kind == "symbolic"
                                ? doc.FamilyCreate.NewSymbolicCurve(c, sp ?? FamilySketchHelpers.ResolveOrCreateSketchPlane(doc, view, request.WorkPlaneName))
                                : (CurveElement)doc.FamilyCreate.NewDetailCurve(view, c));

                        if (gStyle != null)
                        {
                            try { ce.LineStyle = gStyle; }
                            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(FamilyFormCreationService), caughtEx); }
                        }

                        createdIds.Add(ce.Id.ToLongId());
                    }
                }

                tx.Commit();
                warnings.AddRange(tx.CapturedWarnings);
            }

            result.Success = true;
            result.CreatedElementIds = createdIds;
            result.AffectedElementIds = createdIds;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Message = $"Created {createdIds.Count} {kind} curve(s) in family.";
        }

        public static void ExecuteCreateForm(Document doc, ManageFamilyGeometryRequest request, ManageFamilyGeometryResult result)
        {
            string formKind = (request.FormKind ?? "extrusion").Trim().ToLowerInvariant();
            View view = FamilySketchHelpers.ResolveFamilyView(doc, request.ViewId);
            var warnings = new List<WarningRecord>();
            GenericForm? createdForm;

            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, $"Create family {formKind}");

            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                SketchPlane sp = FamilySketchHelpers.ResolveOrCreateSketchPlane(doc, view, request.WorkPlaneName);
                Plane workPlane = sp.GetPlane();

                createdForm = formKind switch
                {
                    "extrusion" => CreateExtrusion(doc, request, sp, workPlane),
                    "sweep" => CreateSweep(doc, request),
                    "blend" => CreateBlend(doc, request, sp, workPlane),
                    "revolve" => CreateRevolve(doc, request, sp, workPlane),
                    _ => throw new ArgumentException($"Unknown formKind '{request.FormKind}'. Supported: extrusion, sweep, blend, revolve.")
                };

                if (createdForm != null)
                {
                    ApplyFormMetadata(doc, createdForm, request);
                }

                tx.Commit();
                warnings.AddRange(tx.CapturedWarnings);
            }

            long formId = createdForm!.Id.ToLongId();
            result.Success = true;
            result.CreatedElementIds = new List<long> { formId };
            result.AffectedElementIds = new List<long> { formId };
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Message = $"Created family {formKind} ({(request.IsSolid ? "solid" : "void")}, ID {formId}).";
        }

        private static GenericForm CreateExtrusion(Document doc, ManageFamilyGeometryRequest request, SketchPlane sp, Plane workPlane)
        {
            if (request.ProfileLoops == null || request.ProfileLoops.Count == 0)
                throw new ArgumentException("'profileLoops' is required for formKind='extrusion'.");
            CurveArrArray profile = FamilySketchHelpers.BuildCurveArrArray(request.ProfileLoops, workPlane);
            double startFt = request.StartMm * FamilySketchHelpers.MmToFeet;
            double endFt = request.EndMm * FamilySketchHelpers.MmToFeet;
            Extrusion ext = doc.FamilyCreate.NewExtrusion(request.IsSolid, profile, sp, endFt);
            if (Math.Abs(startFt) > 1e-6) ext.StartOffset = startFt;
            return ext;
        }

        private static GenericForm CreateSweep(Document doc, ManageFamilyGeometryRequest request)
        {
            if (request.PathPointsMm == null || request.PathPointsMm.Count < 2)
                throw new ArgumentException("'pathPointsMm' (at least 2 points) is required for formKind='sweep'.");

            var pathCurves = new CurveArray();
            for (int i = 0; i < request.PathPointsMm.Count - 1; i++)
            {
                XYZ p0 = FamilySketchHelpers.ToXyzFeet(request.PathPointsMm[i]);
                XYZ p1 = FamilySketchHelpers.ToXyzFeet(request.PathPointsMm[i + 1]);
                if (p0.DistanceTo(p1) > 1e-5) pathCurves.Append(Line.CreateBound(p0, p1));
            }

            XYZ firstStart = FamilySketchHelpers.ToXyzFeet(request.PathPointsMm[0]);
            XYZ firstEnd = FamilySketchHelpers.ToXyzFeet(request.PathPointsMm[1]);
            XYZ pathDir = (firstEnd - firstStart).Normalize();
            XYZ pathNormal = Math.Abs(pathDir.DotProduct(XYZ.BasisZ)) < 0.99 ? XYZ.BasisZ : XYZ.BasisY;
            if (request.PathPointsMm.Count >= 3)
            {
                XYZ p2 = FamilySketchHelpers.ToXyzFeet(request.PathPointsMm[2]);
                XYZ cross = (firstEnd - firstStart).CrossProduct(p2 - firstEnd);
                if (cross.GetLength() > 1e-5) pathNormal = cross.Normalize();
            }
            SketchPlane pathPlane = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(pathNormal, firstStart));

            SweepProfile sweepProfile;
            if (request.ProfileSymbolId.HasValue || !string.IsNullOrWhiteSpace(request.ProfileFamilyName))
            {
                FamilySymbol? profSym = FamilySketchHelpers.ResolveProfileSymbol(doc, request.ProfileSymbolId, request.ProfileFamilyName);
                if (profSym == null)
                    throw new ArgumentException($"Loaded profile symbol '{request.ProfileFamilyName ?? request.ProfileSymbolId?.ToString()}' not found.");
                if (!profSym.IsActive) profSym.Activate();
                sweepProfile = doc.Application.Create.NewFamilySymbolProfile(profSym);
            }
            else if (request.ProfileLoops != null && request.ProfileLoops.Count > 0)
            {
                CurveArrArray profArr = FamilySketchHelpers.BuildCurveArrArray(request.ProfileLoops, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));
                sweepProfile = doc.Application.Create.NewCurveLoopsProfile(profArr);
            }
            else
            {
                throw new ArgumentException("For formKind='sweep', provide either 'profileSymbolId'/'profileFamilyName' or 'profileLoops'.");
            }

            return doc.FamilyCreate.NewSweep(request.IsSolid, pathCurves, pathPlane, sweepProfile, 0, ProfilePlaneLocation.Start);
        }

        private static GenericForm CreateBlend(Document doc, ManageFamilyGeometryRequest request, SketchPlane sp, Plane workPlane)
        {
            if (request.ProfileLoops == null || request.ProfileLoops.Count == 0 ||
                request.TopProfileLoops == null || request.TopProfileLoops.Count == 0)
                throw new ArgumentException("'profileLoops' and 'topProfileLoops' are required for formKind='blend'.");

            CurveArray baseLoop = FamilySketchHelpers.BuildSingleCurveArray(request.ProfileLoops[0], workPlane);
            CurveArray topLoop = FamilySketchHelpers.BuildSingleCurveArray(request.TopProfileLoops[0], workPlane);
            Blend blend = doc.FamilyCreate.NewBlend(request.IsSolid, topLoop, baseLoop, sp);
            blend.BottomOffset = request.StartMm * FamilySketchHelpers.MmToFeet;
            blend.TopOffset = request.EndMm * FamilySketchHelpers.MmToFeet;
            return blend;
        }

        private static GenericForm CreateRevolve(Document doc, ManageFamilyGeometryRequest request, SketchPlane sp, Plane workPlane)
        {
            if (request.ProfileLoops == null || request.ProfileLoops.Count == 0 ||
                request.AxisStartMm == null || request.AxisEndMm == null)
                throw new ArgumentException("'profileLoops', 'axisStartMm', and 'axisEndMm' are required for formKind='revolve'.");

            CurveArrArray profile = FamilySketchHelpers.BuildCurveArrArray(request.ProfileLoops, workPlane);
            Line axis = Line.CreateBound(FamilySketchHelpers.ToXyzFeet(request.AxisStartMm), FamilySketchHelpers.ToXyzFeet(request.AxisEndMm));
            double a0 = request.StartAngleDeg * (Math.PI / 180.0);
            double a1 = request.EndAngleDeg * (Math.PI / 180.0);
            return doc.FamilyCreate.NewRevolution(request.IsSolid, profile, sp, axis, a0, a1);
        }

        private static void ApplyFormMetadata(Document doc, GenericForm createdForm, ManageFamilyGeometryRequest request)
        {
            if (!string.IsNullOrWhiteSpace(request.MaterialParameter))
            {
                FamilyParameter? matFp = doc.FamilyManager.get_Parameter(request.MaterialParameter!.Trim());
                Parameter? formMat = createdForm.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);
                if (matFp != null && formMat != null) doc.FamilyManager.AssociateElementParameterToFamilyParameter(formMat, matFp);
            }

            if (!string.IsNullOrWhiteSpace(request.VisibilityParameter))
            {
                FamilyParameter? visFp = doc.FamilyManager.get_Parameter(request.VisibilityParameter!.Trim());
                Parameter? formVis = createdForm.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM);
                if (visFp != null && formVis != null) doc.FamilyManager.AssociateElementParameterToFamilyParameter(formVis, visFp);
            }

            if (!string.IsNullOrWhiteSpace(request.Subcategory))
            {
                Category? sub = FamilySketchHelpers.FindSubcategory(doc, request.Subcategory!);
                if (sub != null)
                {
                    try { createdForm.Subcategory = sub; }
                    catch (Exception caughtEx) { ExceptionTrace.Log(nameof(FamilyFormCreationService), caughtEx); }
                }
            }
        }
    }
}
