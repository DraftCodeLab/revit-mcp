using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Failures;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Scripting;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Commands
{
    /// <summary>
    /// Family Editor geometry, reference planes, 2D profile sketches, 3D forms (Extrusion/Sweep/Blend/Revolve),
    /// dimensional constraints, alignments (locks), and nested-family parameter associations.
    /// All coordinates and lengths are in mm; angles are in degrees.
    /// </summary>
    public class ManageFamilyGeometryHandler
    {
        private const double MmToFeet = 1.0 / 304.8;
        private const double FeetToMm = 304.8;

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
                        ExecuteCreateReferencePlanes(doc, request, result);
                        break;

                    case "create_sketch":
                        ExecuteCreateSketch(doc, request, result);
                        break;

                    case "create_form":
                        ExecuteCreateForm(doc, request, result);
                        break;

                    case "add_constraint":
                        ExecuteAddConstraint(doc, request, result);
                        break;

                    case "align_and_lock":
                        ExecuteAlignAndLock(doc, request, result);
                        break;

                    case "associate_parameter":
                        ExecuteAssociateParameter(doc, request, result);
                        break;

                    case "delete_elements":
                        ExecuteDeleteElements(doc, request, result);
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

        private static void ExecuteCreateReferencePlanes(Document doc, ManageFamilyGeometryRequest request, ManageFamilyGeometryResult result)
        {
            bool hasPlanes = request.Planes != null && request.Planes.Count > 0;
            bool hasPairs = request.SymmetricPairs != null && request.SymmetricPairs.Count > 0;
            if (!hasPlanes && !hasPairs)
            {
                result.Success = false;
                result.ErrorMessage = "'planes' or 'symmetricPairs' is required for 'create_reference_planes'.";
                return;
            }

            View view = ResolveFamilyView(doc, request.ViewId);
            var createdIds = new List<long>();
            var details = new List<string>();
            var warnings = new List<WarningRecord>();

            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, "Create reference planes");

            using (var tx = new Transaction(doc, txName))
            {
                var fh = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(fh);
                tx.SetFailureHandlingOptions(fho);

                if (hasPlanes)
                {
                    foreach (FamilyRefPlaneSpec spec in request.Planes!)
                    {
                        XYZ bubble = ToXyzFeet(spec.BubbleEndMm);
                        XYZ free = ToXyzFeet(spec.FreeEndMm);
                        XYZ cutVec = spec.CutVecMm != null
                            ? new XYZ(spec.CutVecMm.X, spec.CutVecMm.Y, spec.CutVecMm.Z).Normalize()
                            : view.ViewDirection;

                        if (cutVec.GetLength() < 1e-6) cutVec = XYZ.BasisZ;

                        ReferencePlane rp = doc.FamilyCreate.NewReferencePlane(bubble, free, cutVec, view);
                        if (!string.IsNullOrWhiteSpace(spec.Name))
                        {
                            rp.Name = spec.Name!.Trim();
                        }

                        if (!string.IsNullOrWhiteSpace(spec.IsReference))
                        {
                            ApplyIsReference(rp, spec.IsReference!);
                        }

                        if (spec.Pin)
                        {
                            rp.Pinned = true;
                        }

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
                        ReferencePlane? p1 = FindRefPlaneByName(doc, pair.FirstPlane);
                        ReferencePlane? pc = FindRefPlaneByName(doc, pair.CenterPlane);
                        ReferencePlane? p2 = FindRefPlaneByName(doc, pair.SecondPlane);
                        if (p1 == null || pc == null || p2 == null)
                        {
                            throw new ArgumentException($"SymmetricPair planes not found: '{pair.FirstPlane}', '{pair.CenterPlane}', '{pair.SecondPlane}'.");
                        }

                        XYZ pt1 = ProjectMidpointToView(p1, view);
                        XYZ pt2 = ProjectMidpointToView(p2, view);
                        XYZ dir = (pt2 - pt1);
                        if (dir.GetLength() < 1e-6) throw new ArgumentException($"Planes '{pair.FirstPlane}' and '{pair.SecondPlane}' coincide.");
                        XYZ offsetDir = view.ViewDirection.CrossProduct(dir.Normalize()).Normalize();
                        double offFt = pair.LineOffsetMm * MmToFeet;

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
                warnings.AddRange(fh.CapturedWarnings);
            }

            result.Success = true;
            result.CreatedElementIds = createdIds;
            result.AffectedElementIds = createdIds;
            result.Details = details;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Message = $"Created {createdIds.Count} reference plane/dimension element(s).";
        }

        private static void ExecuteCreateSketch(Document doc, ManageFamilyGeometryRequest request, ManageFamilyGeometryResult result)
        {
            if (request.Loops == null || request.Loops.Count == 0)
            {
                result.Success = false;
                result.ErrorMessage = "'loops' is required for 'create_sketch'.";
                return;
            }

            string kind = (request.CurveKind ?? "detail").Trim().ToLowerInvariant();
            View view = ResolveFamilyView(doc, request.ViewId);
            var createdIds = new List<long>();
            var warnings = new List<WarningRecord>();

            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, $"Create family {kind} sketch");

            using (var tx = new Transaction(doc, txName))
            {
                var fh = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(fh);
                tx.SetFailureHandlingOptions(fho);

                SketchPlane? sp = kind == "model"
                    ? ResolveOrCreateSketchPlane(doc, view, request.WorkPlaneName)
                    : null;

                GraphicsStyle? gStyle = ResolveSubcategoryStyle(doc, request.Subcategory);

                foreach (List<ContourVertexMm> loop in request.Loops)
                {
                    List<Curve> curves = BuildCurvesFrom2DVertices(loop, view, sp?.GetPlane(), request.CloseLoops);
                    foreach (Curve c in curves)
                    {
                        CurveElement ce;
                        if (kind == "model")
                        {
                            ce = doc.FamilyCreate.NewModelCurve(c, sp!);
                        }
                        else if (kind == "symbolic")
                        {
                            ce = doc.FamilyCreate.NewSymbolicCurve(c, sp ?? ResolveOrCreateSketchPlane(doc, view, request.WorkPlaneName));
                        }
                        else
                        {
                            ce = doc.FamilyCreate.NewDetailCurve(view, c);
                        }

                        if (gStyle != null)
                        {
                            try { ce.LineStyle = gStyle; } catch { }
                        }

                        createdIds.Add(ce.Id.ToLongId());
                    }
                }

                tx.Commit();
                warnings.AddRange(fh.CapturedWarnings);
            }

            result.Success = true;
            result.CreatedElementIds = createdIds;
            result.AffectedElementIds = createdIds;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Message = $"Created {createdIds.Count} {kind} curve(s) in family.";
        }

        private static void ExecuteCreateForm(Document doc, ManageFamilyGeometryRequest request, ManageFamilyGeometryResult result)
        {
            string formKind = (request.FormKind ?? "extrusion").Trim().ToLowerInvariant();
            View view = ResolveFamilyView(doc, request.ViewId);
            var warnings = new List<WarningRecord>();
            GenericForm? createdForm = null;

            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, $"Create family {formKind}");

            using (var tx = new Transaction(doc, txName))
            {
                var fh = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(fh);
                tx.SetFailureHandlingOptions(fho);

                SketchPlane sp = ResolveOrCreateSketchPlane(doc, view, request.WorkPlaneName);
                Plane workPlane = sp.GetPlane();

                switch (formKind)
                {
                    case "extrusion":
                    {
                        if (request.ProfileLoops == null || request.ProfileLoops.Count == 0)
                            throw new ArgumentException("'profileLoops' is required for formKind='extrusion'.");
                        CurveArrArray profile = BuildCurveArrArray(request.ProfileLoops, workPlane);
                        double startFt = request.StartMm * MmToFeet;
                        double endFt = request.EndMm * MmToFeet;
                        Extrusion ext = doc.FamilyCreate.NewExtrusion(request.IsSolid, profile, sp, endFt);
                        if (Math.Abs(startFt) > 1e-6)
                        {
                            ext.StartOffset = startFt;
                        }
                        createdForm = ext;
                        break;
                    }

                    case "sweep":
                    {
                        if (request.PathPointsMm == null || request.PathPointsMm.Count < 2)
                            throw new ArgumentException("'pathPointsMm' (at least 2 points) is required for formKind='sweep'.");

                        var pathCurves = new CurveArray();
                        for (int i = 0; i < request.PathPointsMm.Count - 1; i++)
                        {
                            XYZ p0 = ToXyzFeet(request.PathPointsMm[i]);
                            XYZ p1 = ToXyzFeet(request.PathPointsMm[i + 1]);
                            if (p0.DistanceTo(p1) > 1e-5)
                            {
                                pathCurves.Append(Line.CreateBound(p0, p1));
                            }
                        }

                        // Build SketchPlane containing the path
                        XYZ firstStart = ToXyzFeet(request.PathPointsMm[0]);
                        XYZ firstEnd = ToXyzFeet(request.PathPointsMm[1]);
                        XYZ pathDir = (firstEnd - firstStart).Normalize();
                        XYZ pathNormal = Math.Abs(pathDir.DotProduct(XYZ.BasisZ)) < 0.99 ? XYZ.BasisZ : XYZ.BasisY;
                        if (request.PathPointsMm.Count >= 3)
                        {
                            XYZ p2 = ToXyzFeet(request.PathPointsMm[2]);
                            XYZ cross = (firstEnd - firstStart).CrossProduct(p2 - firstEnd);
                            if (cross.GetLength() > 1e-5) pathNormal = cross.Normalize();
                        }
                        SketchPlane pathPlane = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(pathNormal, firstStart));

                        SweepProfile sweepProfile;
                        if (request.ProfileSymbolId.HasValue || !string.IsNullOrWhiteSpace(request.ProfileFamilyName))
                        {
                            FamilySymbol? profSym = ResolveProfileSymbol(doc, request.ProfileSymbolId, request.ProfileFamilyName);
                            if (profSym == null)
                                throw new ArgumentException($"Loaded profile symbol '{request.ProfileFamilyName ?? request.ProfileSymbolId?.ToString()}' not found.");
                            if (!profSym.IsActive) profSym.Activate();
                            sweepProfile = doc.Application.Create.NewFamilySymbolProfile(profSym);
                        }
                        else if (request.ProfileLoops != null && request.ProfileLoops.Count > 0)
                        {
                            CurveArrArray profArr = BuildCurveArrArray(request.ProfileLoops, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));
                            sweepProfile = doc.Application.Create.NewCurveLoopsProfile(profArr);
                        }
                        else
                        {
                            throw new ArgumentException("For formKind='sweep', provide either 'profileSymbolId'/'profileFamilyName' or 'profileLoops'.");
                        }

                        createdForm = doc.FamilyCreate.NewSweep(request.IsSolid, pathCurves, pathPlane, sweepProfile, 0, ProfilePlaneLocation.Start);
                        break;
                    }

                    case "blend":
                    {
                        if (request.ProfileLoops == null || request.ProfileLoops.Count == 0 ||
                            request.TopProfileLoops == null || request.TopProfileLoops.Count == 0)
                            throw new ArgumentException("'profileLoops' and 'topProfileLoops' are required for formKind='blend'.");

                        CurveArray baseLoop = BuildSingleCurveArray(request.ProfileLoops[0], workPlane);
                        CurveArray topLoop = BuildSingleCurveArray(request.TopProfileLoops[0], workPlane);
                        Blend blend = doc.FamilyCreate.NewBlend(request.IsSolid, topLoop, baseLoop, sp);
                        blend.BottomOffset = request.StartMm * MmToFeet;
                        blend.TopOffset = request.EndMm * MmToFeet;
                        createdForm = blend;
                        break;
                    }

                    case "revolve":
                    {
                        if (request.ProfileLoops == null || request.ProfileLoops.Count == 0 ||
                            request.AxisStartMm == null || request.AxisEndMm == null)
                            throw new ArgumentException("'profileLoops', 'axisStartMm', and 'axisEndMm' are required for formKind='revolve'.");

                        CurveArrArray profile = BuildCurveArrArray(request.ProfileLoops, workPlane);
                        Line axis = Line.CreateBound(ToXyzFeet(request.AxisStartMm), ToXyzFeet(request.AxisEndMm));
                        double a0 = request.StartAngleDeg * (Math.PI / 180.0);
                        double a1 = request.EndAngleDeg * (Math.PI / 180.0);
                        createdForm = doc.FamilyCreate.NewRevolution(request.IsSolid, profile, sp, axis, a0, a1);
                        break;
                    }

                    default:
                        throw new ArgumentException($"Unknown formKind '{request.FormKind}'. Supported: extrusion, sweep, blend, revolve.");
                }

                if (createdForm != null)
                {
                    if (!string.IsNullOrWhiteSpace(request.MaterialParameter))
                    {
                        FamilyParameter? matFp = doc.FamilyManager.get_Parameter(request.MaterialParameter!.Trim());
                        Parameter? formMat = createdForm.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);
                        if (matFp != null && formMat != null)
                        {
                            doc.FamilyManager.AssociateElementParameterToFamilyParameter(formMat, matFp);
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(request.VisibilityParameter))
                    {
                        FamilyParameter? visFp = doc.FamilyManager.get_Parameter(request.VisibilityParameter!.Trim());
                        Parameter? formVis = createdForm.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM);
                        if (visFp != null && formVis != null)
                        {
                            doc.FamilyManager.AssociateElementParameterToFamilyParameter(formVis, visFp);
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(request.Subcategory))
                    {
                        Category? sub = FindSubcategory(doc, request.Subcategory!);
                        if (sub != null)
                        {
                            try { createdForm.Subcategory = sub; } catch { }
                        }
                    }
                }

                tx.Commit();
                warnings.AddRange(fh.CapturedWarnings);
            }

            long formId = createdForm!.Id.ToLongId();
            result.Success = true;
            result.CreatedElementIds = new List<long> { formId };
            result.AffectedElementIds = new List<long> { formId };
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Message = $"Created family {formKind} ({(request.IsSolid ? "solid" : "void")}, ID {formId}).";
        }

        private static void ExecuteAddConstraint(Document doc, ManageFamilyGeometryRequest request, ManageFamilyGeometryResult result)
        {
            if (request.References == null || request.References.Count == 0)
            {
                result.Success = false;
                result.ErrorMessage = "'references' is required for 'add_constraint'.";
                return;
            }

            string kind = (request.ConstraintKind ?? "linear").Trim().ToLowerInvariant();
            View view = ResolveFamilyView(doc, request.ViewId);
            var warnings = new List<WarningRecord>();
            Dimension? dim = null;

            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, $"Add family {kind} constraint");

            using (var tx = new Transaction(doc, txName))
            {
                var fh = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(fh);
                tx.SetFailureHandlingOptions(fho);

                var resolvedRefs = new List<(Reference Ref, XYZ Point)>();
                foreach (FamilyConstraintRefSpec spec in request.References)
                {
                    resolvedRefs.Add(ResolveConstraintReference(doc, view, spec));
                }

                if (kind == "radial")
                {
                    var (r, pt) = resolvedRefs[0];
                    dim = doc.FamilyCreate.NewRadialDimension(view, r, pt + view.RightDirection * (request.LineOffsetMm * MmToFeet));
                }
                else if (kind == "angular")
                {
                    if (resolvedRefs.Count < 2) throw new ArgumentException("Angular constraint requires 2 references.");
                    XYZ mid = (resolvedRefs[0].Point + resolvedRefs[1].Point) * 0.5;
                    XYZ arcPt = mid + view.RightDirection * (request.LineOffsetMm * MmToFeet);
                    double rad = Math.Max(request.LineOffsetMm * MmToFeet, 0.2);
                    Arc arc = Arc.Create(Plane.CreateByNormalAndOrigin(view.ViewDirection, mid), rad, 0, Math.PI * 0.5);
                    dim = doc.FamilyCreate.NewAngularDimension(view, arc, resolvedRefs[0].Ref, resolvedRefs[1].Ref);
                }
                else
                {
                    if (resolvedRefs.Count < 2) throw new ArgumentException("Linear/EQ constraint requires at least 2 references.");
                    var refArr = new ReferenceArray();
                    foreach (var item in resolvedRefs) refArr.Append(item.Ref);

                    XYZ p0 = resolvedRefs[0].Point;
                    XYZ p1 = resolvedRefs[resolvedRefs.Count - 1].Point;
                    XYZ dir = p1 - p0;
                    if (dir.GetLength() < 1e-6) dir = view.RightDirection;
                    XYZ offsetDir = view.ViewDirection.CrossProduct(dir.Normalize()).Normalize();
                    double offFt = request.LineOffsetMm * MmToFeet;
                    Line dimLine = Line.CreateBound(p0 + offsetDir * offFt, p1 + offsetDir * offFt);

                    dim = doc.FamilyCreate.NewLinearDimension(view, dimLine, refArr);
                    if (kind == "eq" && resolvedRefs.Count >= 3)
                    {
                        dim.AreSegmentsEqual = true;
                    }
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
                        try { dim.IsLocked = true; } catch { }
                    }
                }

                tx.Commit();
                warnings.AddRange(fh.CapturedWarnings);
            }

            long dimId = dim!.Id.ToLongId();
            result.Success = true;
            result.CreatedElementIds = new List<long> { dimId };
            result.AffectedElementIds = new List<long> { dimId };
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Message = $"Created family {kind} constraint (ID {dimId}).";
        }

        private static void ExecuteAlignAndLock(Document doc, ManageFamilyGeometryRequest request, ManageFamilyGeometryResult result)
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

            using (var tx = new Transaction(doc, txName))
            {
                var fh = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(fh);
                tx.SetFailureHandlingOptions(fho);

                foreach (FamilyAlignmentSpec spec in request.Alignments)
                {
                    View view = ResolveFamilyView(doc, spec.ViewId ?? request.ViewId);
                    var targetRef = ResolveConstraintReference(doc, view, new FamilyConstraintRefSpec
                    {
                        RefPlaneName = spec.TargetRefPlaneName,
                        ElementId = spec.TargetElementId,
                        RefPart = spec.TargetFaceNormal != null ? "face" : "curve",
                        FaceNormal = spec.TargetFaceNormal
                    });

                    var sourceRef = ResolveConstraintReference(doc, view, new FamilyConstraintRefSpec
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
                            try { alignment.IsLocked = true; } catch { }
                        }
                        createdIds.Add(alignment.Id.ToLongId());
                        details.Add($"Aligned element {spec.SourceElementId} -> {spec.TargetRefPlaneName ?? spec.TargetElementId?.ToString()} (ID {alignment.Id.ToLongId()}, locked={spec.Lock})");
                    }
                }

                tx.Commit();
                warnings.AddRange(fh.CapturedWarnings);
            }

            result.Success = true;
            result.CreatedElementIds = createdIds;
            result.AffectedElementIds = createdIds;
            result.Details = details;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Message = $"Created {createdIds.Count} alignment constraint(s).";
        }

        private static void ExecuteAssociateParameter(Document doc, ManageFamilyGeometryRequest request, ManageFamilyGeometryResult result)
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

            using (var tx = new Transaction(doc, txName))
            {
                var fh = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(fh);
                tx.SetFailureHandlingOptions(fho);

                foreach (FamilyParameterAssociationSpec spec in request.Associations)
                {
                    Element? el = doc.GetElement(ElementIdExtensions.FromLongId(spec.ElementId));
                    if (el == null) throw new ArgumentException($"Element ID {spec.ElementId} not found.");

                    Parameter? elemParam = el.LookupParameter(spec.ElementParameterName.Trim());
                    if (elemParam == null && Enum.TryParse<BuiltInParameter>(spec.ElementParameterName.Trim(), true, out BuiltInParameter bip))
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
                warnings.AddRange(fh.CapturedWarnings);
            }

            result.Success = true;
            result.AffectedElementIds = affectedIds.Distinct().ToList();
            result.Details = details;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Message = $"Associated {details.Count} parameter(s).";
        }

        private static void ExecuteDeleteElements(Document doc, ManageFamilyGeometryRequest request, ManageFamilyGeometryResult result)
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

            using (var tx = new Transaction(doc, txName))
            {
                tx.Start();
                deleted = doc.Delete(toDelete);
                tx.Commit();
            }

            result.Success = true;
            result.AffectedElementIds = deleted.Select(id => id.ToLongId()).ToList();
            result.Message = $"Deleted {deleted.Count} element(s) from family.";
        }

        // =========================================================================
        // Helpers
        // =========================================================================

        private static XYZ ToXyzFeet(TransformPoint3D p) => new XYZ(p.X * MmToFeet, p.Y * MmToFeet, p.Z * MmToFeet);

        private static View ResolveFamilyView(Document doc, long? viewId)
        {
            if (viewId.HasValue && viewId.Value > 0)
            {
                if (doc.GetElement(ElementIdExtensions.FromLongId(viewId.Value)) is View v && !v.IsTemplate)
                {
                    return v;
                }
                throw new ArgumentException($"View ID {viewId.Value} not found or is a template.");
            }

            if (doc.ActiveView != null && !doc.ActiveView.IsTemplate) return doc.ActiveView;

            View? plan = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewPlan))
                .Cast<ViewPlan>()
                .FirstOrDefault(v => !v.IsTemplate);
            if (plan != null) return plan;

            View? any = new FilteredElementCollector(doc)
                .OfClass(typeof(View))
                .Cast<View>()
                .FirstOrDefault(v => !v.IsTemplate && v.ViewType != ViewType.ProjectBrowser && v.ViewType != ViewType.SystemBrowser);
            return any ?? throw new InvalidOperationException("No usable view found in family document.");
        }

        private static ReferencePlane? FindRefPlaneByName(Document doc, string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            string q = name!.Trim();
            return new FilteredElementCollector(doc)
                .OfClass(typeof(ReferencePlane))
                .Cast<ReferencePlane>()
                .FirstOrDefault(rp => string.Equals(rp.Name, q, StringComparison.OrdinalIgnoreCase));
        }

        private static SketchPlane ResolveOrCreateSketchPlane(Document doc, View view, string? workPlaneName)
        {
            if (!string.IsNullOrWhiteSpace(workPlaneName))
            {
                ReferencePlane? rp = FindRefPlaneByName(doc, workPlaneName);
                if (rp != null)
                {
                    return SketchPlane.Create(doc, rp.GetPlane());
                }
            }

            if (view.SketchPlane != null) return view.SketchPlane;

            XYZ normal = view.ViewDirection.GetLength() > 1e-6 ? view.ViewDirection.Normalize() : XYZ.BasisZ;
            return SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(normal, view.Origin));
        }

        private static void ApplyIsReference(ReferencePlane rp, string raw)
        {
            // BuiltInParameter.ELEM_REFERENCE_NAME integer codes (Revit 2019..2027)
            int code = raw.Trim().ToLowerInvariant() switch
            {
                "notareference" or "not_a_reference" or "none" => 12,
                "left" => 0,
                "centerlr" or "center_lr" => 1,
                "right" => 2,
                "front" => 3,
                "centerfb" or "center_fb" => 4,
                "back" => 5,
                "bottom" => 6,
                "centerelev" or "center_elev" => 7,
                "top" => 8,
                "strongreference" or "strong" => 13,
                "weakreference" or "weak" => 14,
                _ => -1
            };
            if (code >= 0)
            {
                Parameter? p = rp.get_Parameter(BuiltInParameter.ELEM_REFERENCE_NAME);
                if (p != null && !p.IsReadOnly) p.Set(code);
            }
        }

        private static XYZ ProjectMidpointToView(ReferencePlane rp, View view)
        {
            XYZ mid = (rp.BubbleEnd + rp.FreeEnd) * 0.5;
            Plane vp = Plane.CreateByNormalAndOrigin(view.ViewDirection, view.Origin);
            double d = vp.Normal.DotProduct(mid - vp.Origin);
            return mid - vp.Normal * d;
        }

        private static List<Curve> BuildCurvesFrom2DVertices(List<ContourVertexMm> vertices, View view, Plane? explicitPlane, bool closeLoop)
        {
            Plane plane = explicitPlane ?? Plane.CreateByNormalAndOrigin(view.ViewDirection, view.Origin);
            XYZ origin = plane.Origin;
            XYZ xAxis = plane.XVec;
            XYZ yAxis = plane.YVec;

            var curves = new List<Curve>();
            if (closeLoop)
            {
                List<ResolvedContourSegment2D> segs = AnnotationContourMath.BuildClosedSegments(vertices, out string? err);
                if (!string.IsNullOrEmpty(err)) throw new ArgumentException(err);
                foreach (ResolvedContourSegment2D seg in segs)
                {
                    XYZ p0 = origin + xAxis * (seg.StartX * MmToFeet) + yAxis * (seg.StartY * MmToFeet);
                    XYZ p1 = origin + xAxis * (seg.EndX * MmToFeet) + yAxis * (seg.EndY * MmToFeet);
                    if (seg.IsArc)
                    {
                        XYZ pm = origin + xAxis * (seg.ArcMidX * MmToFeet) + yAxis * (seg.ArcMidY * MmToFeet);
                        curves.Add(Arc.Create(p0, p1, pm));
                    }
                    else
                    {
                        curves.Add(Line.CreateBound(p0, p1));
                    }
                }
            }
            else
            {
                for (int i = 0; i < vertices.Count - 1; i++)
                {
                    ContourVertexMm a = vertices[i];
                    ContourVertexMm b = vertices[i + 1];
                    XYZ p0 = origin + xAxis * (a.X * MmToFeet) + yAxis * (a.Y * MmToFeet);
                    XYZ p1 = origin + xAxis * (b.X * MmToFeet) + yAxis * (b.Y * MmToFeet);
                    if (p0.DistanceTo(p1) < 1e-5) continue;

                    if (a.MidPoint != null)
                    {
                        XYZ pm = origin + xAxis * (a.MidPoint.U * MmToFeet) + yAxis * (a.MidPoint.V * MmToFeet);
                        curves.Add(Arc.Create(p0, p1, pm));
                    }
                    else if (Math.Abs(a.Bulge) > 1e-6)
                    {
                        double mx = (a.X + b.X) * 0.5;
                        double my = (a.Y + b.Y) * 0.5;
                        double dx = b.X - a.X;
                        double dy = b.Y - a.Y;
                        double sag = a.Bulge * 0.5;
                        double pmx = mx + dy * sag;
                        double pmy = my - dx * sag;
                        XYZ pm = origin + xAxis * (pmx * MmToFeet) + yAxis * (pmy * MmToFeet);
                        curves.Add(Arc.Create(p0, p1, pm));
                    }
                    else
                    {
                        curves.Add(Line.CreateBound(p0, p1));
                    }
                }
            }

            return curves;
        }

        private static CurveArrArray BuildCurveArrArray(List<List<ContourVertexMm>> loops, Plane workPlane)
        {
            var arrArr = new CurveArrArray();
            foreach (List<ContourVertexMm> loop in loops)
            {
                arrArr.Append(BuildSingleCurveArray(loop, workPlane));
            }
            return arrArr;
        }

        private static CurveArray BuildSingleCurveArray(List<ContourVertexMm> loop, Plane workPlane)
        {
            var arr = new CurveArray();
            List<ResolvedContourSegment2D> segs = AnnotationContourMath.BuildClosedSegments(loop, out string? err);
            if (!string.IsNullOrEmpty(err)) throw new ArgumentException(err);
            foreach (ResolvedContourSegment2D seg in segs)
            {
                XYZ p0 = workPlane.Origin + workPlane.XVec * (seg.StartX * MmToFeet) + workPlane.YVec * (seg.StartY * MmToFeet);
                XYZ p1 = workPlane.Origin + workPlane.XVec * (seg.EndX * MmToFeet) + workPlane.YVec * (seg.EndY * MmToFeet);
                if (seg.IsArc)
                {
                    XYZ pm = workPlane.Origin + workPlane.XVec * (seg.ArcMidX * MmToFeet) + workPlane.YVec * (seg.ArcMidY * MmToFeet);
                    arr.Append(Arc.Create(p0, p1, pm));
                }
                else
                {
                    arr.Append(Line.CreateBound(p0, p1));
                }
            }
            return arr;
        }

        private static FamilySymbol? ResolveProfileSymbol(Document doc, long? symbolId, string? familyName)
        {
            if (symbolId.HasValue && symbolId.Value > 0)
            {
                return doc.GetElement(ElementIdExtensions.FromLongId(symbolId.Value)) as FamilySymbol;
            }
            if (string.IsNullOrWhiteSpace(familyName)) return null;

            string q = familyName!.Trim();
            var syms = new FilteredElementCollector(doc)
                .OfClass(typeof(FamilySymbol))
                .WhereElementIsElementType()
                .Cast<FamilySymbol>()
                .ToList();

            return syms.FirstOrDefault(s =>
                       string.Equals(s.FamilyName, q, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(s.Name, q, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals($"{s.FamilyName}: {s.Name}", q, StringComparison.OrdinalIgnoreCase))
                   ?? syms.FirstOrDefault(s =>
                       (s.FamilyName?.IndexOf(q, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0 ||
                       (s.Name?.IndexOf(q, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0);
        }

        private static (Reference Ref, XYZ Point) ResolveConstraintReference(Document doc, View view, FamilyConstraintRefSpec spec)
        {
            if (!string.IsNullOrWhiteSpace(spec.RefPlaneName))
            {
                ReferencePlane? rp = FindRefPlaneByName(doc, spec.RefPlaneName);
                if (rp == null) throw new ArgumentException($"ReferencePlane '{spec.RefPlaneName}' not found.");
                return (rp.GetReference(), ProjectMidpointToView(rp, view));
            }

            if (!spec.ElementId.HasValue)
                throw new ArgumentException("Each reference must specify 'refPlaneName' or 'elementId'.");

            Element? el = doc.GetElement(ElementIdExtensions.FromLongId(spec.ElementId.Value));
            if (el == null) throw new ArgumentException($"Element ID {spec.ElementId.Value} not found.");

            if (el is ReferencePlane rpEl)
            {
                return (rpEl.GetReference(), ProjectMidpointToView(rpEl, view));
            }

            string part = (spec.RefPart ?? "curve").Trim().ToLowerInvariant();
            if (el is CurveElement ce)
            {
                Curve c = ce.GeometryCurve;
                if (part == "start") return (c.GetEndPointReference(0), c.GetEndPoint(0));
                if (part == "end") return (c.GetEndPointReference(1), c.GetEndPoint(1));
                if (part == "center" && ce is DetailArc da) return (da.CenterPointReference, ((Arc)c).Center);
                if (part == "center" && ce is ModelArc ma) return (ma.CenterPointReference, ((Arc)c).Center);
                return (ce.GeometryCurve.Reference, c.Evaluate(0.5, true));
            }

            if (part == "face" || spec.FaceNormal != null)
            {
                XYZ desiredNormal = spec.FaceNormal != null
                    ? new XYZ(spec.FaceNormal.X, spec.FaceNormal.Y, spec.FaceNormal.Z).Normalize()
                    : XYZ.BasisZ;
                var opts = new Options { ComputeReferences = true, IncludeNonVisibleObjects = true };
                GeometryElement? geom = el.get_Geometry(opts);
                PlanarFace? best = null;
                double bestDot = -2.0;

                if (geom != null)
                {
                    foreach (GeometryObject go in geom)
                    {
                        if (go is Solid solid)
                        {
                            foreach (Face f in solid.Faces)
                            {
                                if (f is PlanarFace pf && pf.Reference != null)
                                {
                                    double dot = pf.FaceNormal.DotProduct(desiredNormal);
                                    if (dot > bestDot)
                                    {
                                        bestDot = dot;
                                        best = pf;
                                    }
                                }
                            }
                        }
                    }
                }

                if (best != null)
                {
                    return (best.Reference, best.Origin);
                }
            }

            throw new ArgumentException($"Could not resolve reference '{part}' on element {spec.ElementId.Value} ({el.GetType().Name}).");
        }

        private static GraphicsStyle? ResolveSubcategoryStyle(Document doc, string? subcategoryName)
        {
            Category? sub = FindSubcategory(doc, subcategoryName);
            return sub?.GetGraphicsStyle(GraphicsStyleType.Projection);
        }

        private static Category? FindSubcategory(Document doc, string? subcategoryName)
        {
            if (string.IsNullOrWhiteSpace(subcategoryName)) return null;
            string q = subcategoryName!.Trim();
            Category? ownerCat = doc.OwnerFamily?.FamilyCategory;
            if (ownerCat != null)
            {
                foreach (Category sub in ownerCat.SubCategories)
                {
                    if (string.Equals(sub.Name, q, StringComparison.OrdinalIgnoreCase)) return sub;
                }
            }
            return null;
        }
    }
}
