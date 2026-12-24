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
    public class ManageAnnotationsHandler
    {
        private const double FeetToMm = 304.8;
        private const double MmToFeet = 1.0 / 304.8;

        public ManageAnnotationsResult Execute(UIApplication app, ManageAnnotationsRequest request)
            => Execute(app, request, null);

        public ManageAnnotationsResult Execute(UIApplication app, ManageAnnotationsRequest request, Document? docOverride)
        {
            if (app == null) throw new ArgumentNullException(nameof(app));
            if (request == null) throw new ArgumentNullException(nameof(request));

            Document? doc = docOverride ?? app.ActiveUIDocument?.Document;
            if (doc == null)
            {
                return new ManageAnnotationsResult { Success = false, ErrorMessage = "No active document found in Revit." };
            }

            View? view = ResolveView(doc, request.ViewId, out string? viewError);
            if (view == null)
            {
                return new ManageAnnotationsResult { Success = false, ErrorMessage = viewError ?? "No active view found." };
            }

            string action = request.Action?.Trim().ToLowerInvariant() ?? "inspect";
            var result = new ManageAnnotationsResult
            {
                Action = action,
                ViewId = view.Id.ToLongId(),
                ViewName = view.Name
            };

            try
            {
                switch (action)
                {
                    case "inspect":
                        ExecuteInspect(doc, view, result);
                        break;

                    case "create_filled_region":
                        ExecuteCreateFilledRegion(doc, view, request, result);
                        break;

                    case "create_text_note":
                        ExecuteCreateTextNote(doc, view, request, result);
                        break;

                    case "place_symbol":
                        ExecutePlaceSymbol(doc, view, request, result);
                        break;

                    case "create_revision_cloud":
                        ExecuteCreateRevisionCloud(doc, view, request, result);
                        break;

                    case "delete":
                        ExecuteDelete(doc, request, result);
                        break;

                    default:
                        result.Success = false;
                        result.ErrorMessage = $"Unknown action '{request.Action}'. Supported: inspect, create_filled_region, create_text_note, place_symbol, create_revision_cloud, delete.";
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

        private static void ExecuteInspect(Document doc, View view, ManageAnnotationsResult result)
        {
            var items = new List<AnnotationInfo>();

            foreach (FilledRegion fr in new FilteredElementCollector(doc, view.Id).OfClass(typeof(FilledRegion)).Cast<FilledRegion>())
            {
                var frType = doc.GetElement(fr.GetTypeId()) as FilledRegionType;
                items.Add(new AnnotationInfo
                {
                    ElementId = fr.Id.ToLongId(),
                    Kind = frType?.IsMasking == true ? "masking_region" : "filled_region",
                    TypeName = frType?.Name,
                    BoundsUvMm = TryGetUvBox(fr, view)
                });
            }

            foreach (TextNote tn in new FilteredElementCollector(doc, view.Id).OfClass(typeof(TextNote)).Cast<TextNote>())
            {
                items.Add(new AnnotationInfo
                {
                    ElementId = tn.Id.ToLongId(),
                    Kind = "text_note",
                    TypeName = doc.GetElement(tn.GetTypeId())?.Name,
                    Text = tn.Text,
                    BoundsUvMm = TryGetUvBox(tn, view)
                });
            }

            foreach (RevisionCloud rc in new FilteredElementCollector(doc, view.Id).OfClass(typeof(RevisionCloud)).Cast<RevisionCloud>())
            {
                items.Add(new AnnotationInfo
                {
                    ElementId = rc.Id.ToLongId(),
                    Kind = "revision_cloud",
                    TypeName = doc.GetElement(rc.RevisionId)?.Name,
                    Text = rc.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString(),
                    BoundsUvMm = TryGetUvBox(rc, view)
                });
            }

            foreach (FamilyInstance fi in new FilteredElementCollector(doc, view.Id).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>())
            {
                Category? cat = fi.Category;
                if (cat == null) continue;
                long catId = cat.Id.ToLongId();
                if (catId != (long)BuiltInCategory.OST_GenericAnnotation &&
                    catId != (long)BuiltInCategory.OST_DetailComponents)
                {
                    continue;
                }

                items.Add(new AnnotationInfo
                {
                    ElementId = fi.Id.ToLongId(),
                    Kind = catId == (long)BuiltInCategory.OST_GenericAnnotation ? "symbol" : "detail_component",
                    TypeName = $"{fi.Symbol?.FamilyName}: {fi.Symbol?.Name}",
                    BoundsUvMm = TryGetUvBox(fi, view)
                });
            }

            result.Annotations = items;
            result.Success = true;
            result.Message = $"Found {items.Count} 2D annotation element(s) on view '{view.Name}'.";
        }

        private static void ExecuteCreateFilledRegion(Document doc, View view, ManageAnnotationsRequest request, ManageAnnotationsResult result)
        {
            if (request.OuterLoop == null || request.OuterLoop.Count < 2)
            {
                result.Success = false;
                result.ErrorMessage = "outerLoop is required with at least 3 vertices (or 2 vertices with non-zero bulge for arcs).";
                return;
            }

            FilledRegionType? regionType = ResolveFilledRegionType(doc, request.TypeId, request.TypeName, request.IsMasking);
            if (regionType == null)
            {
                result.Success = false;
                result.ErrorMessage = "No matching FilledRegionType found in the document.";
                return;
            }

            bool useViewUv = ResolveUseViewUv(view, request.CoordMode);
            double minSegMm = Math.Max(AnnotationContourMath.DefaultMinSegmentMm, doc.Application.ShortCurveTolerance * FeetToMm * 1.25);

            var loops = new List<CurveLoop>();
            int totalSegments = 0;

            CurveLoop? outer = BuildCurveLoop(view, request.OuterLoop, useViewUv, minSegMm, out int outerSegCount, out string? loopError);
            if (outer == null)
            {
                result.Success = false;
                result.ErrorMessage = $"outerLoop invalid: {loopError}";
                return;
            }
            loops.Add(outer);
            totalSegments += outerSegCount;

            if (request.InnerLoops != null)
            {
                for (int i = 0; i < request.InnerLoops.Count; i++)
                {
                    List<ContourVertexMm> holeVerts = request.InnerLoops[i];
                    if (holeVerts == null || holeVerts.Count == 0) continue;

                    CurveLoop? hole = BuildCurveLoop(view, holeVerts, useViewUv, minSegMm, out int holeSegCount, out string? holeError);
                    if (hole == null)
                    {
                        result.Success = false;
                        result.ErrorMessage = $"innerLoops[{i}] invalid: {holeError}";
                        return;
                    }
                    loops.Add(hole);
                    totalSegments += holeSegCount;
                }
            }

            GraphicsStyle? lineStyle = !string.IsNullOrWhiteSpace(request.LineStyleName)
                ? ResolveLineStyle(doc, request.LineStyleName!)
                : null;

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                request.IsMasking ? "Create masking region" : "Create filled region");

            var warnings = new List<WarningRecord>();
            long createdId;

            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

                FilledRegion region = FilledRegion.Create(doc, regionType.Id, view.Id, loops);
                if (lineStyle != null)
                {
                    region.SetLineStyleId(lineStyle.Id);
                }

                createdId = region.Id.ToLongId();
                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            result.CreatedElementId = createdId;
            result.CreatedElementIds = new List<long> { createdId };
            result.BoundsMm = TryGetUvBoxById(doc, createdId, view);
            result.LoopCount = loops.Count;
            result.SegmentCount = totalSegments;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Created {(regionType.IsMasking ? "masking" : "filled")} region {createdId} ('{regionType.Name}') with {loops.Count} loop(s) and {totalSegments} segment(s).";
        }

        private static void ExecuteCreateTextNote(Document doc, View view, ManageAnnotationsRequest request, ManageAnnotationsResult result)
        {
            if (string.IsNullOrEmpty(request.Text))
            {
                result.Success = false;
                result.ErrorMessage = "text is required for action 'create_text_note'.";
                return;
            }

            if (request.PositionMm == null)
            {
                result.Success = false;
                result.ErrorMessage = "positionMm is required for action 'create_text_note'.";
                return;
            }

            TextNoteType? textType = ResolveTextNoteType(doc, request.TypeId, request.TypeName);
            if (textType == null)
            {
                result.Success = false;
                result.ErrorMessage = "No matching TextNoteType found in the document.";
                return;
            }

            bool useViewUv = ResolveUseViewUv(view, request.CoordMode);
            XYZ position = Point2DToViewPlane(view, request.PositionMm.U, request.PositionMm.V, useViewUv);

            var options = new TextNoteOptions(textType.Id)
            {
                HorizontalAlignment = ParseHorizontalAlignment(request.HorizontalAlignment)
            };

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                "Create text note");

            var warnings = new List<WarningRecord>();
            double? resolvedWidthFt = null;
            if (request.WidthMm.HasValue && request.WidthMm.Value > 0.0)
            {
                double minFt = TextNote.GetMinimumAllowedWidth(doc, textType.Id);
                double maxFt = TextNote.GetMaximumAllowedWidth(doc, textType.Id);
                double widthFt = request.WidthMm.Value * MmToFeet;

                if (widthFt > maxFt && view.Scale > 1)
                {
                    double scaledFt = widthFt / view.Scale;
                    if (scaledFt >= minFt && scaledFt <= maxFt)
                    {
                        widthFt = scaledFt;
                        warnings.Add(new WarningRecord
                        {
                            Severity = "Warning",
                            Message = $"TextNote widthMm={request.WidthMm.Value:0.#} exceeded paper-space limit ({maxFt * FeetToMm:0.#} mm) and was divided by view scale 1:{view.Scale} to {widthFt * FeetToMm:0.#} mm on paper."
                        });
                    }
                }

                if (widthFt < minFt || widthFt > maxFt)
                {
                    result.Success = false;
                    result.ErrorMessage = $"widthMm={request.WidthMm.Value:0.#} is outside allowed paper-space range [{minFt * FeetToMm:0.#}..{maxFt * FeetToMm:0.#}] mm for TextNoteType '{textType.Name}' (omit widthMm for auto-width).";
                    return;
                }

                resolvedWidthFt = widthFt;
            }

            long createdId;

            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

                TextNote note = resolvedWidthFt.HasValue
                    ? TextNote.Create(doc, view.Id, position, resolvedWidthFt.Value, request.Text, options)
                    : TextNote.Create(doc, view.Id, position, request.Text, options);

                if (request.Leaders != null && request.Leaders.Count > 0)
                {
                    foreach (TextLeaderSpec lspec in request.Leaders)
                    {
                        if (lspec?.EndMm == null) continue;
                        TextNoteLeaderTypes ltype = string.Equals(lspec.Side?.Trim(), "right", StringComparison.OrdinalIgnoreCase)
                            ? TextNoteLeaderTypes.TNLT_STRAIGHT_R
                            : TextNoteLeaderTypes.TNLT_STRAIGHT_L;

                        Leader leader = note.AddLeader(ltype);
                        leader.End = Point2DToViewPlane(view, lspec.EndMm.U, lspec.EndMm.V, useViewUv);
                        if (lspec.ElbowMm != null)
                        {
                            leader.Elbow = Point2DToViewPlane(view, lspec.ElbowMm.U, lspec.ElbowMm.V, useViewUv);
                        }
                    }
                }

                createdId = note.Id.ToLongId();
                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            result.CreatedElementId = createdId;
            result.CreatedElementIds = new List<long> { createdId };
            result.BoundsMm = TryGetUvBoxById(doc, createdId, view);
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Created TextNote {createdId} ('{textType.Name}') on view '{view.Name}'.";
        }

        private static void ExecutePlaceSymbol(Document doc, View view, ManageAnnotationsRequest request, ManageAnnotationsResult result)
        {
            if (request.PositionMm == null)
            {
                result.Success = false;
                result.ErrorMessage = "positionMm is required for action 'place_symbol'.";
                return;
            }

            FamilySymbol? symbol = Resolve2DSymbol(doc, request.TypeId, request.FamilyName, request.TypeName);
            if (symbol == null)
            {
                result.Success = false;
                result.ErrorMessage = "No matching 2D Generic Annotation or Detail Component FamilySymbol found.";
                return;
            }

            bool useViewUv = ResolveUseViewUv(view, request.CoordMode);
            XYZ position = Point2DToViewPlane(view, request.PositionMm.U, request.PositionMm.V, useViewUv);

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                "Place 2D symbol");

            var warnings = new List<WarningRecord>();
            long createdId;

            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

                if (!symbol.IsActive)
                {
                    symbol.Activate();
                }

                FamilyInstance inst = doc.Create.NewFamilyInstance(position, symbol, view);
                if (Math.Abs(request.RotationDeg) > 1e-6)
                {
                    double radians = request.RotationDeg * Math.PI / 180.0;
                    Line axis = Line.CreateBound(position, position + view.ViewDirection);
                    ElementTransformUtils.RotateElement(doc, inst.Id, axis, radians);
                }

                createdId = inst.Id.ToLongId();
                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            result.CreatedElementId = createdId;
            result.CreatedElementIds = new List<long> { createdId };
            result.BoundsMm = TryGetUvBoxById(doc, createdId, view);
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Placed 2D symbol '{symbol.FamilyName}: {symbol.Name}' (ID {createdId}) on view '{view.Name}'.";
        }

        private static void ExecuteCreateRevisionCloud(Document doc, View view, ManageAnnotationsRequest request, ManageAnnotationsResult result)
        {
            if (request.OuterLoop == null || request.OuterLoop.Count < 2)
            {
                result.Success = false;
                result.ErrorMessage = "outerLoop is required for action 'create_revision_cloud'.";
                return;
            }

            ElementId? revisionId = ResolveRevisionId(doc, request.RevisionId);
            if (revisionId == null || revisionId == ElementId.InvalidElementId)
            {
                result.Success = false;
                result.ErrorMessage = "No Revision found in the document. Create a revision first or specify revisionId.";
                return;
            }

            bool useViewUv = ResolveUseViewUv(view, request.CoordMode);
            double minSegMm = Math.Max(AnnotationContourMath.DefaultMinSegmentMm, doc.Application.ShortCurveTolerance * FeetToMm * 1.25);

            // Revit RevisionCloud.Create puffs arcs to the right of curve direction, so CW orientation is required for outward arcs
            List<ContourVertexMm> cwLoop = AnnotationContourMath.EnsureClockwise(request.OuterLoop, minSegMm);
            CurveLoop? loop = BuildCurveLoop(view, cwLoop, useViewUv, minSegMm, out int segCount, out string? loopError);
            if (loop == null)
            {
                result.Success = false;
                result.ErrorMessage = $"outerLoop invalid: {loopError}";
                return;
            }

            IList<Curve> curves = loop.Cast<Curve>().ToList();

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                "Create revision cloud");

            var warnings = new List<WarningRecord>();
            long createdId;

            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

                RevisionCloud cloud = RevisionCloud.Create(doc, view, revisionId, curves);
                if (!string.IsNullOrEmpty(request.Comments))
                {
                    cloud.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(request.Comments);
                }
                if (!string.IsNullOrEmpty(request.Mark))
                {
                    cloud.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set(request.Mark);
                }

                createdId = cloud.Id.ToLongId();
                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            result.CreatedElementId = createdId;
            result.CreatedElementIds = new List<long> { createdId };
            result.BoundsMm = TryGetUvBoxById(doc, createdId, view);
            result.LoopCount = 1;
            result.SegmentCount = segCount;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Created RevisionCloud {createdId} with {segCount} segment(s) on view '{view.Name}'.";
        }

        private static void ExecuteDelete(Document doc, ManageAnnotationsRequest request, ManageAnnotationsResult result)
        {
            if (request.ElementIds == null || request.ElementIds.Count == 0)
            {
                result.Success = false;
                result.ErrorMessage = "elementIds is required for action 'delete'.";
                return;
            }

            var toDelete = request.ElementIds
                .Distinct()
                .Select(ElementIdExtensions.FromLongId)
                .Where(id => doc.GetElement(id) != null)
                .ToList();

            if (toDelete.Count == 0)
            {
                result.Success = false;
                result.ErrorMessage = "None of the specified annotation elementIds were found.";
                return;
            }

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                "Delete annotations");

            var warnings = new List<WarningRecord>();
            ICollection<ElementId> deleted;

            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

                deleted = doc.Delete(toDelete);

                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            result.DeletedElementIds = deleted.Select(id => id.ToLongId()).ToList();
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Deleted {result.DeletedElementIds.Count} annotation element(s).";
        }

        /// <summary>
        /// Builds a guaranteed-contiguous, planar CurveLoop from ordered 2D vertices (lines + arcs).
        /// Every vertex is projected once onto the view plane and reused directly as both the end of segment i-1
        /// and the start of segment i, eliminating floating-point gaps and Revit precision errors.
        /// </summary>
        private static CurveLoop? BuildCurveLoop(
            View view,
            IReadOnlyList<ContourVertexMm> rawVertices,
            bool useViewUv,
            double minSegMm,
            out int segmentCount,
            out string? error)
        {
            segmentCount = 0;
            List<ResolvedContourSegment2D> segs = AnnotationContourMath.BuildClosedSegments(rawVertices, out error, minSegMm);
            if (error != null || segs.Count == 0)
            {
                return null;
            }

            // Project each distinct vertex ONCE onto the view plane so adjacent segments share exact XYZ instances.
            var projectedVerts = new XYZ[segs.Count];
            for (int i = 0; i < segs.Count; i++)
            {
                projectedVerts[i] = Point2DToViewPlane(view, segs[i].StartX, segs[i].StartY, useViewUv);
            }

            var curveLoop = new CurveLoop();
            for (int i = 0; i < segs.Count; i++)
            {
                XYZ p0 = projectedVerts[i];
                XYZ p1 = projectedVerts[(i + 1) % segs.Count];
                ResolvedContourSegment2D seg = segs[i];

                try
                {
                    if (seg.IsArc)
                    {
                        XYZ pMid = Point2DToViewPlane(view, seg.ArcMidX, seg.ArcMidY, useViewUv);
                        curveLoop.Append(Arc.Create(p0, p1, pMid));
                    }
                    else
                    {
                        curveLoop.Append(Line.CreateBound(p0, p1));
                    }
                }
                catch (Exception ex)
                {
                    error = $"Failed to construct segment {i} ({(seg.IsArc ? "arc" : "line")}): {ex.Message}";
                    return null;
                }
            }

            segmentCount = segs.Count;
            return curveLoop;
        }

        private static bool ResolveUseViewUv(View view, string? coordMode)
        {
            if (!string.IsNullOrWhiteSpace(coordMode))
            {
                string m = coordMode!.Trim().ToLowerInvariant();
                if (m == "view_uv" || m == "uv") return true;
                if (m == "world" || m == "xy") return false;
            }

            // Default: world XY on horizontal plans, view UV on sections/elevations/drafting/sheets
            return !(view is ViewPlan);
        }

        private static XYZ Point2DToViewPlane(View view, double xMm, double yMm, bool useViewUv)
        {
            if (useViewUv)
            {
                return view.Origin
                    + view.RightDirection * (xMm * MmToFeet)
                    + view.UpDirection * (yMm * MmToFeet);
            }

            // World X, Y projected onto the view's plane (preserves exact coplanarity on plans)
            XYZ raw = new XYZ(xMm * MmToFeet, yMm * MmToFeet, view.Origin.Z);
            XYZ normal = view.ViewDirection;
            if (normal != null && normal.GetLength() > 1e-9)
            {
                XYZ n = normal.Normalize();
                double dist = (raw - view.Origin).DotProduct(n);
                return raw - n * dist;
            }
            return raw;
        }

        private static View? ResolveView(Document doc, long? viewId, out string? error)
        {
            error = null;
            if (viewId.HasValue && viewId.Value > 0)
            {
                if (doc.GetElement(ElementIdExtensions.FromLongId(viewId.Value)) is View v)
                    return v;
                error = $"View {viewId.Value} not found.";
                return null;
            }

            if (doc.ActiveView == null)
            {
                error = "No active view found.";
                return null;
            }
            return doc.ActiveView;
        }

        private static FilledRegionType? ResolveFilledRegionType(Document doc, long? typeId, string? typeName, bool isMasking)
        {
            if (typeId.HasValue && typeId.Value > 0)
            {
                return doc.GetElement(ElementIdExtensions.FromLongId(typeId.Value)) as FilledRegionType;
            }

            var types = new FilteredElementCollector(doc)
                .OfClass(typeof(FilledRegionType))
                .Cast<FilledRegionType>()
                .ToList();

            if (types.Count == 0) return null;

            if (!string.IsNullOrWhiteSpace(typeName))
            {
                string query = typeName!.Trim();
                FilledRegionType? match = types.FirstOrDefault(t => string.Equals(t.Name, query, StringComparison.OrdinalIgnoreCase))
                    ?? types.FirstOrDefault(t => (t.Name?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0);
                if (match != null) return match;
            }

            if (isMasking)
            {
                return types.FirstOrDefault(t => t.IsMasking) ?? types[0];
            }

            return types.FirstOrDefault(t => !t.IsMasking) ?? types[0];
        }

        private static GraphicsStyle? ResolveLineStyle(Document doc, string lineStyleName)
        {
            string query = lineStyleName.Trim();
            Category? linesCat = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
            if (linesCat == null) return null;

            foreach (Category sub in linesCat.SubCategories)
            {
                if (string.Equals(sub.Name, query, StringComparison.OrdinalIgnoreCase) ||
                    (sub.Name?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0)
                {
                    return sub.GetGraphicsStyle(GraphicsStyleType.Projection);
                }
            }

            return null;
        }

        private static TextNoteType? ResolveTextNoteType(Document doc, long? typeId, string? typeName)
        {
            if (typeId.HasValue && typeId.Value > 0)
            {
                return doc.GetElement(ElementIdExtensions.FromLongId(typeId.Value)) as TextNoteType;
            }

            var types = new FilteredElementCollector(doc)
                .OfClass(typeof(TextNoteType))
                .Cast<TextNoteType>()
                .ToList();

            if (types.Count == 0) return null;

            if (!string.IsNullOrWhiteSpace(typeName))
            {
                string query = typeName!.Trim();
                TextNoteType? match = types.FirstOrDefault(t => string.Equals(t.Name, query, StringComparison.OrdinalIgnoreCase))
                    ?? types.FirstOrDefault(t => (t.Name?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0);
                if (match != null) return match;
            }

            ElementId defaultId = doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);
            return (doc.GetElement(defaultId) as TextNoteType) ?? types[0];
        }

        private static FamilySymbol? Resolve2DSymbol(Document doc, long? typeId, string? familyName, string? typeName)
        {
            if (typeId.HasValue && typeId.Value > 0)
            {
                return doc.GetElement(ElementIdExtensions.FromLongId(typeId.Value)) as FamilySymbol;
            }

            var symbols = new FilteredElementCollector(doc)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .Where(s => s.Category != null &&
                    (s.Category.Id.ToLongId() == (long)BuiltInCategory.OST_GenericAnnotation ||
                     s.Category.Id.ToLongId() == (long)BuiltInCategory.OST_DetailComponents))
                .ToList();

            if (symbols.Count == 0) return null;

            IEnumerable<FamilySymbol> filtered = symbols;
            if (!string.IsNullOrWhiteSpace(familyName))
            {
                string fq = familyName!.Trim();
                var exactFam = filtered.Where(s => string.Equals(s.FamilyName, fq, StringComparison.OrdinalIgnoreCase)).ToList();
                filtered = exactFam.Count > 0
                    ? exactFam
                    : filtered.Where(s => (s.FamilyName?.IndexOf(fq, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0).ToList();
            }

            if (!string.IsNullOrWhiteSpace(typeName))
            {
                string tq = typeName!.Trim();
                return filtered.FirstOrDefault(s => string.Equals(s.Name, tq, StringComparison.OrdinalIgnoreCase))
                    ?? filtered.FirstOrDefault(s => (s.Name?.IndexOf(tq, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0)
                    ?? filtered.FirstOrDefault();
            }

            return filtered.FirstOrDefault();
        }

        private static ElementId? ResolveRevisionId(Document doc, long? revisionId)
        {
            if (revisionId.HasValue && revisionId.Value > 0)
            {
                ElementId eid = ElementIdExtensions.FromLongId(revisionId.Value);
                if (doc.GetElement(eid) is Revision) return eid;
            }

            IList<ElementId> revIds = Revision.GetAllRevisionIds(doc);
            if (revIds == null || revIds.Count == 0) return null;

            // Prefer latest non-issued revision
            for (int i = revIds.Count - 1; i >= 0; i--)
            {
                if (doc.GetElement(revIds[i]) is Revision r && !r.Issued)
                {
                    return r.Id;
                }
            }

            return revIds[revIds.Count - 1];
        }

        private static HorizontalTextAlignment ParseHorizontalAlignment(string? value)
        {
            switch (value?.Trim().ToLowerInvariant())
            {
                case "center": return HorizontalTextAlignment.Center;
                case "right": return HorizontalTextAlignment.Right;
                default: return HorizontalTextAlignment.Left;
            }
        }

        private static UvBoxMm? TryGetUvBoxById(Document doc, long elementId, View view)
        {
            Element? elem = doc.GetElement(ElementIdExtensions.FromLongId(elementId));
            return elem != null ? TryGetUvBox(elem, view) : null;
        }

        private static UvBoxMm? TryGetUvBox(Element elem, View view)
        {
            BoundingBoxXYZ? bb = elem.get_BoundingBox(view);
            if (bb == null) return null;

            double minU = double.MaxValue, minV = double.MaxValue;
            double maxU = double.MinValue, maxV = double.MinValue;

            double[] xs = { bb.Min.X, bb.Max.X };
            double[] ys = { bb.Min.Y, bb.Max.Y };
            double[] zs = { bb.Min.Z, bb.Max.Z };

            foreach (double x in xs)
            foreach (double y in ys)
            foreach (double z in zs)
            {
                XYZ d = new XYZ(x, y, z) - view.Origin;
                double u = d.DotProduct(view.RightDirection) * FeetToMm;
                double v = d.DotProduct(view.UpDirection) * FeetToMm;
                if (u < minU) minU = u;
                if (u > maxU) maxU = u;
                if (v < minV) minV = v;
                if (v > maxV) maxV = v;
            }

            return new UvBoxMm
            {
                MinU = Math.Round(minU, 2),
                MinV = Math.Round(minV, 2),
                MaxU = Math.Round(maxU, 2),
                MaxV = Math.Round(maxV, 2)
            };
        }
    }
}
