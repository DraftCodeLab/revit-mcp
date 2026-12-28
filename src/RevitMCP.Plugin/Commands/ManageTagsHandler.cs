using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Failures;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Scripting;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Commands
{
    public class ManageTagsHandler
    {
        private const double FeetToMm = 304.8;
        private const double MmToFeet = 1.0 / 304.8;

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

            View? view = ResolveView(doc, request.ViewId, out string? viewError);
            if (view == null)
            {
                return new ManageTagsResult { Success = false, ErrorMessage = viewError ?? "No active view found." };
            }

            string action = request.Action?.Trim().ToLowerInvariant() ?? "inspect";
            var result = new ManageTagsResult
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

                    case "tag_elements":
                        ExecuteTagElements(doc, view, request, result);
                        break;

                    case "create_multi_reference":
                        ExecuteCreateMultiReference(doc, view, request, result);
                        break;

                    case "move":
                        ExecuteMove(doc, view, request, result);
                        break;

                    case "delete":
                        ExecuteDelete(doc, request, result);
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

        private static void ExecuteInspect(Document doc, View view, ManageTagsResult result)
        {
            var tags = CollectViewTags(doc, view);
            result.Tags = tags;
            result.Overlaps = DetectTagOverlaps(doc, view, tags);
            result.Success = true;
            result.Message = $"Found {tags.Count} tag(s) and {result.Overlaps.Count} overlap(s) on view '{view.Name}'.";
        }

        private static void ExecuteTagElements(Document doc, View view, ManageTagsRequest request, ManageTagsResult result)
        {
            if (request.ElementIds == null || request.ElementIds.Count == 0)
            {
                result.Success = false;
                result.ErrorMessage = "elementIds is required for action 'tag_elements'.";
                return;
            }

            string mode = request.TagMode?.Trim().ToLowerInvariant() ?? "by_category";
            TagOrientation orientation = ParseOrientation(request.Orientation);
            FamilySymbol? requestedSymbol = ResolveTagSymbol(doc, request.TagTypeId, request.TagTypeName);

            RevitLinkInstance? linkInstance = null;
            Document sourceDoc = doc;
            Transform linkTransform = Transform.Identity;
            if (request.LinkInstanceId.HasValue && request.LinkInstanceId.Value > 0)
            {
                linkInstance = doc.GetElement(ElementIdExtensions.FromLongId(request.LinkInstanceId.Value)) as RevitLinkInstance;
                if (linkInstance == null)
                {
                    result.Success = false;
                    result.ErrorMessage = $"RevitLinkInstance {request.LinkInstanceId.Value} not found.";
                    return;
                }

                sourceDoc = linkInstance.GetLinkDocument();
                if (sourceDoc == null)
                {
                    result.Success = false;
                    result.ErrorMessage = $"Linked document for RevitLinkInstance {request.LinkInstanceId.Value} is not loaded.";
                    return;
                }
                linkTransform = linkInstance.GetTotalTransform();
            }

            // Collect already tagged element IDs on this view for idempotent skip
            HashSet<long> alreadyTagged = request.SkipAlreadyTagged
                ? CollectTaggedElementIds(doc, view)
                : new HashSet<long>();

            var items = new List<TagOperationItemResult>();
            var createdIds = new List<long>();
            var createdTags = new List<Element>();

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                "Tag elements");

            var warnings = new List<WarningRecord>();

            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

                if (requestedSymbol != null && !requestedSymbol.IsActive)
                {
                    requestedSymbol.Activate();
                }

                if (mode == "multi_leader")
                {
                    CreateMultiLeaderTag(doc, view, sourceDoc, linkInstance, linkTransform, request, requestedSymbol, orientation, createdIds, createdTags, items);
                }
                else
                {
                    TagMode revitTagMode = mode == "by_material" ? TagMode.TM_ADDBY_MATERIAL : TagMode.TM_ADDBY_CATEGORY;
                    string resolvedStyle = string.IsNullOrWhiteSpace(request.LeaderStyle) ? "shelf" : request.LeaderStyle!.Trim().ToLowerInvariant();
                    bool calibrateLeaderWithBBox = request.HasLeader && resolvedStyle != "default" && resolvedStyle != "revit";
                    var pendingLeaders = new List<(IndependentTag Tag, XYZ Anchor)>();

                    foreach (long rawId in request.ElementIds.Distinct())
                    {
                        if (request.SkipAlreadyTagged && alreadyTagged.Contains(rawId))
                        {
                            result.SkippedCount++;
                            items.Add(new TagOperationItemResult
                            {
                                ElementId = rawId,
                                Success = true,
                                Skipped = true,
                                Message = "Already tagged on this view."
                            });
                            continue;
                        }

                        Element? elem = sourceDoc.GetElement(ElementIdExtensions.FromLongId(rawId));
                        if (elem == null)
                        {
                            items.Add(new TagOperationItemResult
                            {
                                ElementId = rawId,
                                Success = false,
                                Message = "Element not found."
                            });
                            continue;
                        }

                        XYZ? anchor = TryGetElementAnchor(elem, view, linkTransform);
                        if (anchor == null)
                        {
                            items.Add(new TagOperationItemResult
                            {
                                ElementId = rawId,
                                Success = false,
                                Message = "Could not determine element location/bounding box in view."
                            });
                            continue;
                        }

                        XYZ headPoint = ApplyUvOffset(anchor, view, request.OffsetUvMm);

                        try
                        {
                            Element? createdTag = CreateSingleTag(
                                doc,
                                view,
                                elem,
                                linkInstance,
                                headPoint,
                                calibrateLeaderWithBBox ? false : request.HasLeader,
                                revitTagMode,
                                orientation,
                                requestedSymbol);

                            if (createdTag != null)
                            {
                                if (createdTag is IndependentTag itTag && calibrateLeaderWithBBox)
                                {
                                    pendingLeaders.Add((itTag, anchor));
                                }
                                long tagId = createdTag.Id.ToLongId();
                                createdIds.Add(tagId);
                                createdTags.Add(createdTag);
                                items.Add(new TagOperationItemResult
                                {
                                    ElementId = rawId,
                                    TagId = tagId,
                                    Success = true
                                });
                            }
                            else
                            {
                                items.Add(new TagOperationItemResult
                                {
                                    ElementId = rawId,
                                    Success = false,
                                    Message = "Revit returned null tag (check loaded tag family for this category)."
                                });
                            }
                        }
                        catch (Exception ex)
                        {
                            items.Add(new TagOperationItemResult
                            {
                                ElementId = rawId,
                                Success = false,
                                Message = ex.Message
                            });
                        }
                    }
                    if (pendingLeaders.Count > 0)
                    {
                        doc.Regenerate();
                        foreach (var (itTag, anchorPt) in pendingLeaders)
                        {
                            UvBoxMm? pureBox = TryGetUvBox(itTag, view);
                            itTag.HasLeader = true;
                            ApplyLeaderStyle(doc, itTag, view, anchorPt, pureBox, request.LeaderStyle, request.LeaderShelfMm, request.LeaderEndCondition);
                        }
                    }
                }

                if (request.AutoStagger && createdTags.Count > 0)
                {
                    doc.Regenerate();
                    result.StaggeredCount = AutoStaggerTags(doc, view, createdTags, request.StaggerStepMm, request.LeaderStyle, request.LeaderShelfMm, request.LeaderEndCondition);
                }
                else if (createdTags.Count > 0)
                {
                    doc.Regenerate();
                }

                // Populate actual TagText after regeneration so agent immediately sees '?' or blank tags without PNG export
                int blankOrQuestionTags = 0;
                foreach (TagOperationItemResult item in items)
                {
                    if (!item.Success || !item.TagId.HasValue) continue;
                    Element? tagEl = doc.GetElement(ElementIdExtensions.FromLongId(item.TagId.Value));
                    string? text = TryGetTagDisplayText(tagEl);
                    item.TagText = text;
                    if (string.IsNullOrWhiteSpace(text) || text!.Trim() == "?")
                    {
                        blankOrQuestionTags++;
                    }
                }

                if (blankOrQuestionTags > 0)
                {
                    warnings.Add(new WarningRecord
                    {
                        Severity = "Warning",
                        Message = $"{blankOrQuestionTags} created tag(s) display '?' or empty text (this tag family reads a blank/different parameter). " +
                                  "DO NOT open/edit tag .rfa families (do not call EditFamily; Revit API cannot edit Tag Labels) and DO NOT invent/overwrite model element parameters unless the user explicitly asked for it. " +
                                  "Instead, pick another loaded tagTypeId from SQL table tag_types (including Multi-Category tags with built_in_category='OST_MultiCategoryTags'), or report the blank parameter to the user."
                    });
                }

                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            result.CreatedTagIds = createdIds;
            result.CreatedCount = createdIds.Count;
            result.Items = items;
            result.Warnings = warnings.Count > 0 ? warnings : null;

            var allTags = CollectViewTags(doc, view);
            result.Overlaps = DetectTagOverlaps(doc, view, allTags);
            result.Success = createdIds.Count > 0 || result.SkippedCount > 0;
            result.Message = $"Created {result.CreatedCount} tag(s), skipped {result.SkippedCount}, staggered {result.StaggeredCount}, remaining overlaps: {result.Overlaps.Count}.";
            if (!result.Success && items.Count > 0)
            {
                result.ErrorMessage = items.FirstOrDefault(i => !i.Success)?.Message ?? "Failed to create tags.";
            }
        }

        private static void CreateMultiLeaderTag(
            Document doc,
            View view,
            Document sourceDoc,
            RevitLinkInstance? linkInstance,
            Transform linkTransform,
            ManageTagsRequest request,
            FamilySymbol? requestedSymbol,
            TagOrientation orientation,
            List<long> createdIds,
            List<Element> createdTags,
            List<TagOperationItemResult> items)
        {
#if REVIT_2019 || REVIT_2020 || REVIT_2021
            items.Add(new TagOperationItemResult
            {
                ElementId = request.ElementIds!.First(),
                Success = false,
                Message = "tagMode='multi_leader' (IndependentTag.AddReferences) requires Revit 2022 or newer."
            });
#else
            var refs = new List<Reference>();
            var anchors = new List<XYZ>();
            foreach (long rawId in request.ElementIds!.Distinct())
            {
                Element? elem = sourceDoc.GetElement(ElementIdExtensions.FromLongId(rawId));
                if (elem == null) continue;
                Reference r = linkInstance != null ? new Reference(elem).CreateLinkReference(linkInstance) : new Reference(elem);
                refs.Add(r);
                XYZ? a = TryGetElementAnchor(elem, view, linkTransform);
                if (a != null) anchors.Add(a);
            }

            if (refs.Count == 0)
            {
                items.Add(new TagOperationItemResult
                {
                    ElementId = request.ElementIds!.First(),
                    Success = false,
                    Message = "None of the specified elements were found."
                });
                return;
            }

            XYZ headPoint;
            if (request.HeadPositionUvMm != null)
            {
                headPoint = UvToWorld(view, request.HeadPositionUvMm.U, request.HeadPositionUvMm.V);
            }
            else if (anchors.Count > 0)
            {
                XYZ avg = new XYZ(
                    anchors.Average(p => p.X),
                    anchors.Average(p => p.Y),
                    anchors.Average(p => p.Z));
                headPoint = ApplyUvOffset(avg, view, request.OffsetUvMm);
            }
            else
            {
                headPoint = view.Origin;
            }

            IndependentTag tag = requestedSymbol != null
                ? IndependentTag.Create(doc, requestedSymbol.Id, view.Id, refs[0], true, orientation, headPoint)
                : IndependentTag.Create(doc, view.Id, refs[0], true, TagMode.TM_ADDBY_CATEGORY, orientation, headPoint);

            if (refs.Count > 1)
            {
                tag.AddReferences(refs.Skip(1).ToList());
            }

            long tagId = tag.Id.ToLongId();
            createdIds.Add(tagId);
            createdTags.Add(tag);
            items.Add(new TagOperationItemResult
            {
                ElementId = request.ElementIds!.First(),
                TagId = tagId,
                Success = true,
                Message = $"Created multi-leader tag referencing {refs.Count} element(s)."
            });
#endif
        }

        private static Element? CreateSingleTag(
            Document doc,
            View view,
            Element elem,
            RevitLinkInstance? linkInstance,
            XYZ headPoint,
            bool hasLeader,
            TagMode tagMode,
            TagOrientation orientation,
            FamilySymbol? requestedSymbol)
        {
            if (elem is Room room)
            {
                LinkElementId linkElemId = linkInstance != null
                    ? new LinkElementId(linkInstance.Id, room.Id)
                    : new LinkElementId(room.Id);
                RoomTag rt = doc.Create.NewRoomTag(linkElemId, new UV(headPoint.X, headPoint.Y), view.Id);
                if (rt != null)
                {
                    if (requestedSymbol != null && rt.GetTypeId() != requestedSymbol.Id)
                    {
                        try { rt.ChangeTypeId(requestedSymbol.Id); } catch { }
                    }
                    rt.HasLeader = hasLeader;
                }
                return rt;
            }

            if (elem is Space space && linkInstance == null)
            {
                SpaceTag st = doc.Create.NewSpaceTag(space, new UV(headPoint.X, headPoint.Y), view);
                if (st != null)
                {
                    if (requestedSymbol != null && st.GetTypeId() != requestedSymbol.Id)
                    {
                        try { st.ChangeTypeId(requestedSymbol.Id); } catch { }
                    }
                    st.HasLeader = hasLeader;
                }
                return st;
            }

            if (elem is Area area && linkInstance == null && view is ViewPlan viewPlan)
            {
                AreaTag at = doc.Create.NewAreaTag(viewPlan, area, new UV(headPoint.X, headPoint.Y));
                if (at != null)
                {
                    if (requestedSymbol != null && at.GetTypeId() != requestedSymbol.Id)
                    {
                        try { at.ChangeTypeId(requestedSymbol.Id); } catch { }
                    }
                    at.HasLeader = hasLeader;
                }
                return at;
            }

            Reference reference = linkInstance != null
                ? new Reference(elem).CreateLinkReference(linkInstance)
                : new Reference(elem);

            if (requestedSymbol != null)
            {
                return IndependentTag.Create(doc, requestedSymbol.Id, view.Id, reference, hasLeader, orientation, headPoint);
            }

            try
            {
                IndependentTag? created = IndependentTag.Create(doc, view.Id, reference, hasLeader, tagMode, orientation, headPoint);
                if (created != null) return created;
            }
            catch
            {
                // Fallback below when Revit has no default tag registered for this category (e.g. right after LoadFamily).
            }

            FamilySymbol? fallbackSymbol = TryFindFallbackTagSymbol(doc, elem, tagMode);
            if (fallbackSymbol != null)
            {
                if (!fallbackSymbol.IsActive)
                {
                    fallbackSymbol.Activate();
                }
                return IndependentTag.Create(doc, fallbackSymbol.Id, view.Id, reference, hasLeader, orientation, headPoint);
            }

            // Re-throw the original Revit error when no suitable tag family exists in the document.
            return IndependentTag.Create(doc, view.Id, reference, hasLeader, tagMode, orientation, headPoint);
        }

        private static readonly Dictionary<BuiltInCategory, BuiltInCategory> ElementToTagCategoryMap = new()
        {
            [BuiltInCategory.OST_Walls] = BuiltInCategory.OST_WallTags,
            [BuiltInCategory.OST_Doors] = BuiltInCategory.OST_DoorTags,
            [BuiltInCategory.OST_Windows] = BuiltInCategory.OST_WindowTags,
            [BuiltInCategory.OST_Floors] = BuiltInCategory.OST_FloorTags,
            [BuiltInCategory.OST_Roofs] = BuiltInCategory.OST_RoofTags,
            [BuiltInCategory.OST_Ceilings] = BuiltInCategory.OST_CeilingTags,
            [BuiltInCategory.OST_StructuralColumns] = BuiltInCategory.OST_StructuralColumnTags,
            [BuiltInCategory.OST_StructuralFraming] = BuiltInCategory.OST_StructuralFramingTags,
            [BuiltInCategory.OST_StructuralFoundation] = BuiltInCategory.OST_StructuralFoundationTags,
            [BuiltInCategory.OST_GenericModel] = BuiltInCategory.OST_GenericModelTags,
            [BuiltInCategory.OST_Furniture] = BuiltInCategory.OST_FurnitureTags,
            [BuiltInCategory.OST_Casework] = BuiltInCategory.OST_CaseworkTags,
            [BuiltInCategory.OST_PlumbingFixtures] = BuiltInCategory.OST_PlumbingFixtureTags,
            [BuiltInCategory.OST_MechanicalEquipment] = BuiltInCategory.OST_MechanicalEquipmentTags,
            [BuiltInCategory.OST_ElectricalEquipment] = BuiltInCategory.OST_ElectricalEquipmentTags,
            [BuiltInCategory.OST_ElectricalFixtures] = BuiltInCategory.OST_ElectricalFixtureTags,
            [BuiltInCategory.OST_LightingFixtures] = BuiltInCategory.OST_LightingFixtureTags,
            [BuiltInCategory.OST_DuctCurves] = BuiltInCategory.OST_DuctTags,
            [BuiltInCategory.OST_PipeCurves] = BuiltInCategory.OST_PipeTags,
            [BuiltInCategory.OST_Rebar] = BuiltInCategory.OST_RebarTags,
            [BuiltInCategory.OST_Stairs] = BuiltInCategory.OST_StairsTags,
            [BuiltInCategory.OST_Parking] = BuiltInCategory.OST_ParkingTags,
            [BuiltInCategory.OST_CurtainWallPanels] = BuiltInCategory.OST_CurtainWallPanelTags,
            [BuiltInCategory.OST_SpecialityEquipment] = BuiltInCategory.OST_SpecialityEquipmentTags,
            [BuiltInCategory.OST_Rooms] = BuiltInCategory.OST_RoomTags,
            [BuiltInCategory.OST_Areas] = BuiltInCategory.OST_AreaTags,
            [BuiltInCategory.OST_MEPSpaces] = BuiltInCategory.OST_MEPSpaceTags
        };

        private static FamilySymbol? TryFindFallbackTagSymbol(Document doc, Element elem, TagMode tagMode)
        {
            if (tagMode == TagMode.TM_ADDBY_MATERIAL)
            {
                return FindFirstTagSymbolOfCategory(doc, BuiltInCategory.OST_MaterialTags);
            }

            Category? elemCat = elem.Category;
            if (elemCat != null)
            {
                long rawCat = elemCat.Id.ToLongId();
                BuiltInCategory elemBic = (BuiltInCategory)rawCat;
                if (Enum.IsDefined(typeof(BuiltInCategory), elemBic))
                {
                    if (ElementToTagCategoryMap.TryGetValue(elemBic, out BuiltInCategory mappedTagBic))
                    {
                        FamilySymbol? exact = FindFirstTagSymbolOfCategory(doc, mappedTagBic);
                        if (exact != null) return exact;
                    }
                    else
                    {
                        // Heuristic for unmapped BuiltInCategory: OST_<Name>s -> OST_<Name>Tags or OST_<Name> -> OST_<Name>Tags
                        string bicName = elemBic.ToString();
                        string stem = bicName.EndsWith("s", StringComparison.Ordinal) ? bicName.Substring(0, bicName.Length - 1) : bicName;
                        if (Enum.TryParse<BuiltInCategory>(stem + "Tags", out BuiltInCategory guessedTagBic))
                        {
                            FamilySymbol? guessed = FindFirstTagSymbolOfCategory(doc, guessedTagBic);
                            if (guessed != null) return guessed;
                        }
                    }
                }
            }

            return FindFirstTagSymbolOfCategory(doc, BuiltInCategory.OST_MultiCategoryTags);
        }

        private static string? TryGetTagDisplayText(Element? tagEl)
        {
            if (tagEl == null) return null;
            try
            {
                if (tagEl is IndependentTag it) return it.TagText;
                if (tagEl is RoomTag rt) return rt.TagText;
                if (tagEl is SpaceTag st) return st.TagText;
                if (tagEl is AreaTag at) return at.TagText;
            }
            catch { }
            return null;
        }

        private static FamilySymbol? FindFirstTagSymbolOfCategory(Document doc, BuiltInCategory tagCategory)
        {
            try
            {
                ElementId catId = new ElementId(tagCategory);
                ElementId defaultId = doc.GetDefaultFamilyTypeId(catId);
                if (defaultId != null && defaultId != ElementId.InvalidElementId &&
                    doc.GetElement(defaultId) is FamilySymbol defaultSym)
                {
                    return defaultSym;
                }

                var symbols = new FilteredElementCollector(doc)
                    .OfClass(typeof(FamilySymbol))
                    .OfCategory(tagCategory)
                    .WhereElementIsElementType()
                    .Cast<FamilySymbol>()
                    .ToList();

                return symbols.FirstOrDefault(s => s.IsActive) ?? symbols.FirstOrDefault();
            }
            catch
            {
                return null;
            }
        }

        private static void ExecuteCreateMultiReference(Document doc, View view, ManageTagsRequest request, ManageTagsResult result)
        {
            MultiReferenceAnnotationSpec? spec = request.MultiReference;
            List<long>? ids = spec?.ElementIds ?? request.ElementIds;
            if (ids == null || ids.Count == 0)
            {
                result.Success = false;
                result.ErrorMessage = "multiReference.elementIds (or elementIds) is required for 'create_multi_reference'.";
                return;
            }

            MultiReferenceAnnotationType? mraType = ResolveMultiReferenceType(doc, spec?.TypeId ?? request.TagTypeId, spec?.TypeName ?? request.TagTypeName);
            if (mraType == null)
            {
                result.Success = false;
                result.ErrorMessage = "No MultiReferenceAnnotationType found in the document.";
                return;
            }

            var elemIds = new List<ElementId>();
            var anchors = new List<XYZ>();
            foreach (long rawId in ids.Distinct())
            {
                ElementId eid = ElementIdExtensions.FromLongId(rawId);
                Element? elem = doc.GetElement(eid);
                if (elem == null) continue;
                elemIds.Add(eid);
                XYZ? a = TryGetElementAnchor(elem, view, Transform.Identity);
                if (a != null) anchors.Add(a);
            }

            if (elemIds.Count == 0)
            {
                result.Success = false;
                result.ErrorMessage = "None of the specified elements were found for MultiReferenceAnnotation.";
                return;
            }

            XYZ avg = anchors.Count > 0
                ? new XYZ(anchors.Average(p => p.X), anchors.Average(p => p.Y), anchors.Average(p => p.Z))
                : view.Origin;

            XYZ dimOrigin = spec?.DimensionLineOriginUvMm != null
                ? UvToWorld(view, spec.DimensionLineOriginUvMm.U, spec.DimensionLineOriginUvMm.V)
                : avg;

            string dirStr = spec?.Direction?.Trim().ToLowerInvariant() ?? "horizontal";
            XYZ dimDir = dirStr == "vertical" ? view.UpDirection : view.RightDirection;

            XYZ tagHead = spec?.TagHeadUvMm != null
                ? UvToWorld(view, spec.TagHeadUvMm.U, spec.TagHeadUvMm.V)
                : dimOrigin + view.UpDirection * (500.0 * MmToFeet);

            var options = new MultiReferenceAnnotationOptions(mraType)
            {
                DimensionLineOrigin = dimOrigin,
                DimensionLineDirection = dimDir,
                DimensionPlaneNormal = view.ViewDirection,
                TagHeadPosition = tagHead
            };
            options.SetElementsToDimension(elemIds);

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                "Create multi-reference annotation");

            var warnings = new List<WarningRecord>();
            long createdId;

            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

                MultiReferenceAnnotation mra = MultiReferenceAnnotation.Create(doc, view.Id, options);
                createdId = mra.Id.ToLongId();

                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            result.CreatedTagIds = new List<long> { createdId };
            result.CreatedCount = 1;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Created MultiReferenceAnnotation {createdId} for {elemIds.Count} element(s).";
        }

        private static void ExecuteMove(Document doc, View view, ManageTagsRequest request, ManageTagsResult result)
        {
            List<long>? tagIds = request.TagIds ?? request.ElementIds;
            if (tagIds == null || tagIds.Count == 0)
            {
                result.Success = false;
                result.ErrorMessage = "tagIds is required for action 'move'.";
                return;
            }

            FamilySymbol? newSymbol = (request.TagTypeId.HasValue || !string.IsNullOrWhiteSpace(request.TagTypeName))
                ? ResolveTagSymbol(doc, request.TagTypeId, request.TagTypeName)
                : null;

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                "Move tags");

            var updatedIds = new List<long>();
            var warnings = new List<WarningRecord>();

            using (var tx = new Transaction(doc, txName))
            {
                var failureHandler = new SmartFailuresPreprocessor();
                tx.Start();
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(failureHandler);
                tx.SetFailureHandlingOptions(fho);

                foreach (long rawId in tagIds.Distinct())
                {
                    Element? elem = doc.GetElement(ElementIdExtensions.FromLongId(rawId));
                    if (elem == null) continue;

                    if (elem is IndependentTag tag)
                    {
                        if (newSymbol != null && tag.GetTypeId() != newSymbol.Id)
                        {
                            try { tag.ChangeTypeId(newSymbol.Id); } catch { }
                        }

                        if (request.HeadPositionUvMm != null)
                        {
                            tag.TagHeadPosition = UvToWorld(view, request.HeadPositionUvMm.U, request.HeadPositionUvMm.V);
                        }
                        else if (request.OffsetUvMm != null)
                        {
                            tag.TagHeadPosition = ApplyUvOffset(tag.TagHeadPosition, view, request.OffsetUvMm);
                        }

                        if (request.HasLeader)
                        {
                            tag.HasLeader = true;
                        }

                        if (request.LeaderElbowUvMm != null && tag.HasLeader)
                        {
                            XYZ elbow = UvToWorld(view, request.LeaderElbowUvMm.U, request.LeaderElbowUvMm.V);
                            TrySetLeaderElbow(tag, elbow);
                        }
                        else if (tag.HasLeader)
                        {
                            XYZ? anchorHint = TryGetTaggedElementAnchor(doc, tag, view);
                            ApplyLeaderStyle(doc, tag, view, anchorHint, null, request.LeaderStyle, request.LeaderShelfMm, request.LeaderEndCondition);
                        }

                        updatedIds.Add(rawId);
                    }
                    else if (elem is SpatialElementTag spatialTag)
                    {
                        if (request.HeadPositionUvMm != null)
                        {
                            spatialTag.TagHeadPosition = UvToWorld(view, request.HeadPositionUvMm.U, request.HeadPositionUvMm.V);
                        }
                        else if (request.OffsetUvMm != null)
                        {
                            spatialTag.TagHeadPosition = ApplyUvOffset(spatialTag.TagHeadPosition, view, request.OffsetUvMm);
                        }

                        if (request.HasLeader)
                        {
                            spatialTag.HasLeader = true;
                        }

                        updatedIds.Add(rawId);
                    }
                }

                tx.Commit();
                warnings.AddRange(failureHandler.CapturedWarnings);
            }

            result.UpdatedTagIds = updatedIds;
            result.UpdatedCount = updatedIds.Count;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = updatedIds.Count > 0;
            result.Message = $"Updated {updatedIds.Count} tag(s).";
        }

        private static void ExecuteDelete(Document doc, ManageTagsRequest request, ManageTagsResult result)
        {
            List<long>? tagIds = request.TagIds ?? request.ElementIds;
            if (tagIds == null || tagIds.Count == 0)
            {
                result.Success = false;
                result.ErrorMessage = "tagIds is required for action 'delete'.";
                return;
            }

            var toDelete = tagIds
                .Distinct()
                .Select(ElementIdExtensions.FromLongId)
                .Where(id => doc.GetElement(id) != null)
                .ToList();

            if (toDelete.Count == 0)
            {
                result.Success = false;
                result.ErrorMessage = "None of the specified tag IDs were found.";
                return;
            }

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName,
                request.ActionSummary,
                "Delete tags");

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

            result.DeletedTagIds = deleted.Select(id => id.ToLongId()).ToList();
            result.DeletedCount = result.DeletedTagIds.Count;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Deleted {result.DeletedCount} tag element(s).";
        }

        private static int AutoStaggerTags(
            Document doc,
            View view,
            List<Element> createdTags,
            double? staggerStepMm,
            string? leaderStyle = null,
            double? leaderShelfMm = null,
            string? leaderEndCondition = null)
        {
            double stepMm = staggerStepMm.HasValue && staggerStepMm.Value > 1.0
                ? staggerStepMm.Value
                : Math.Max(150.0, view.Scale * 3.5);

            var fixedBoxes = new List<(long Id, UvBoxMm Box)>();
            var createdSet = new HashSet<long>(createdTags.Select(t => t.Id.ToLongId()));

            // Collect existing tags and dimensions as obstacles
            foreach (TagInfo t in CollectViewTags(doc, view))
            {
                if (!createdSet.Contains(t.TagId) && t.BoundsUvMm != null)
                {
                    fixedBoxes.Add((t.TagId, t.BoundsUvMm));
                }
            }

            foreach (Dimension dim in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>())
            {
                UvBoxMm? box = TryGetUvBox(dim, view);
                if (box != null) fixedBoxes.Add((dim.Id.ToLongId(), box));
            }

            int staggered = 0;
            (double du, double dv)[] dirs =
            {
                (0, 1), (0, -1), (1, 0), (-1, 0),
                (1, 1), (-1, 1), (1, -1), (-1, -1)
            };

            foreach (Element tagElem in createdTags)
            {
                UvBoxMm? box = TryGetUvBox(tagElem, view);
                if (box == null) continue;

                if (!OverlapsAny(box, fixedBoxes))
                {
                    fixedBoxes.Add((tagElem.Id.ToLongId(), box));
                    continue;
                }

                XYZ? origHead = GetTagHead(tagElem);
                if (origHead == null)
                {
                    fixedBoxes.Add((tagElem.Id.ToLongId(), box));
                    continue;
                }

                bool placed = false;
                for (int ring = 1; ring <= 4 && !placed; ring++)
                {
                    foreach (var (du, dv) in dirs)
                    {
                        double shiftU = du * stepMm * ring;
                        double shiftV = dv * stepMm * ring;
                        var candidateBox = new UvBoxMm
                        {
                            MinU = box.MinU + shiftU,
                            MaxU = box.MaxU + shiftU,
                            MinV = box.MinV + shiftV,
                            MaxV = box.MaxV + shiftV
                        };

                        if (!OverlapsAny(candidateBox, fixedBoxes))
                        {
                            XYZ newHead = origHead + view.RightDirection * (shiftU * MmToFeet) + view.UpDirection * (shiftV * MmToFeet);
                            SetTagHead(tagElem, newHead, enableLeader: true);
                            if (tagElem is IndependentTag itMoved)
                            {
                                ApplyLeaderStyle(doc, itMoved, view, origHead, null, leaderStyle, leaderShelfMm, leaderEndCondition);
                            }
                            fixedBoxes.Add((tagElem.Id.ToLongId(), candidateBox));
                            staggered++;
                            placed = true;
                            break;
                        }
                    }
                }

                if (!placed)
                {
                    fixedBoxes.Add((tagElem.Id.ToLongId(), box));
                }
            }

            return staggered;
        }

        private static bool OverlapsAny(UvBoxMm box, List<(long Id, UvBoxMm Box)> obstacles)
        {
            for (int i = 0; i < obstacles.Count; i++)
            {
                if (ComputeOverlapArea(box, obstacles[i].Box) > 1.0)
                {
                    return true;
                }
            }
            return false;
        }

        private static List<TagOverlapInfo> DetectTagOverlaps(Document doc, View view, List<TagInfo> tags)
        {
            var overlaps = new List<TagOverlapInfo>();

            // Tag-to-tag overlaps
            for (int i = 0; i < tags.Count; i++)
            {
                if (tags[i].BoundsUvMm == null) continue;
                for (int j = i + 1; j < tags.Count; j++)
                {
                    if (tags[j].BoundsUvMm == null) continue;
                    double area = ComputeOverlapArea(tags[i].BoundsUvMm!, tags[j].BoundsUvMm!);
                    if (area > 1.0)
                    {
                        overlaps.Add(new TagOverlapInfo
                        {
                            FirstId = tags[i].TagId,
                            SecondId = tags[j].TagId,
                            SecondKind = "tag",
                            OverlapAreaMm2 = Math.Round(area, 1)
                        });
                    }
                }
            }

            // Tag-to-dimension overlaps
            var dims = new FilteredElementCollector(doc, view.Id)
                .OfClass(typeof(Dimension))
                .Cast<Dimension>()
                .Select(d => (Id: d.Id.ToLongId(), Box: TryGetUvBox(d, view)))
                .Where(x => x.Box != null)
                .ToList();

            foreach (TagInfo t in tags)
            {
                if (t.BoundsUvMm == null) continue;
                foreach (var d in dims)
                {
                    double area = ComputeOverlapArea(t.BoundsUvMm, d.Box!);
                    if (area > 1.0)
                    {
                        overlaps.Add(new TagOverlapInfo
                        {
                            FirstId = t.TagId,
                            SecondId = d.Id,
                            SecondKind = "dimension",
                            OverlapAreaMm2 = Math.Round(area, 1)
                        });
                    }
                }
            }

            return overlaps;
        }

        private static double ComputeOverlapArea(UvBoxMm a, UvBoxMm b)
        {
            double du = Math.Min(a.MaxU, b.MaxU) - Math.Max(a.MinU, b.MinU);
            double dv = Math.Min(a.MaxV, b.MaxV) - Math.Max(a.MinV, b.MinV);
            return (du > 0 && dv > 0) ? du * dv : 0.0;
        }

        private static List<TagInfo> CollectViewTags(Document doc, View view)
        {
            var list = new List<TagInfo>();

            foreach (IndependentTag tag in new FilteredElementCollector(doc, view.Id).OfClass(typeof(IndependentTag)).Cast<IndependentTag>())
            {
                var taggedIds = GetTaggedIds(tag);
                string? text = null;
                try { text = tag.TagText; } catch { }

                list.Add(new TagInfo
                {
                    TagId = tag.Id.ToLongId(),
                    TagKind = "independent",
                    TypeName = doc.GetElement(tag.GetTypeId())?.Name,
                    TagText = text,
                    TaggedElementIds = taggedIds,
                    HasLeader = tag.HasLeader,
                    HeadUvMm = WorldToUv(view, tag.TagHeadPosition),
                    BoundsUvMm = TryGetUvBox(tag, view)
                });
            }

            foreach (SpatialElementTag stag in new FilteredElementCollector(doc, view.Id).OfClass(typeof(SpatialElementTag)).Cast<SpatialElementTag>())
            {
                string kind = stag is RoomTag ? "room" : stag is SpaceTag ? "space" : stag is AreaTag ? "area" : "spatial";
                var taggedIds = new List<long>();
                if (stag is RoomTag rt && rt.Room != null) taggedIds.Add(rt.Room.Id.ToLongId());
                else if (stag is SpaceTag st && st.Space != null) taggedIds.Add(st.Space.Id.ToLongId());
                else if (stag is AreaTag at && at.Area != null) taggedIds.Add(at.Area.Id.ToLongId());

                string? text = null;
                try { text = stag.TagText; } catch { }

                list.Add(new TagInfo
                {
                    TagId = stag.Id.ToLongId(),
                    TagKind = kind,
                    TypeName = doc.GetElement(stag.GetTypeId())?.Name,
                    TagText = text,
                    TaggedElementIds = taggedIds,
                    HasLeader = stag.HasLeader,
                    HeadUvMm = WorldToUv(view, stag.TagHeadPosition),
                    BoundsUvMm = TryGetUvBox(stag, view)
                });
            }

            return list;
        }

        private static HashSet<long> CollectTaggedElementIds(Document doc, View view)
        {
            var set = new HashSet<long>();
            foreach (TagInfo t in CollectViewTags(doc, view))
            {
                foreach (long id in t.TaggedElementIds) set.Add(id);
            }
            return set;
        }

        private static List<long> GetTaggedIds(IndependentTag tag)
        {
            var ids = new List<long>();
#if REVIT_2019 || REVIT_2020 || REVIT_2021
            if (tag.TaggedLocalElementId != null && tag.TaggedLocalElementId != ElementId.InvalidElementId)
            {
                ids.Add(tag.TaggedLocalElementId.ToLongId());
            }
            else if (tag.TaggedElementId != null && tag.TaggedElementId.LinkedElementId != ElementId.InvalidElementId)
            {
                ids.Add(tag.TaggedElementId.LinkedElementId.ToLongId());
            }
#else
            foreach (ElementId lid in tag.GetTaggedLocalElementIds())
            {
                if (lid != null && lid != ElementId.InvalidElementId)
                    ids.Add(lid.ToLongId());
            }
            if (ids.Count == 0)
            {
                foreach (LinkElementId lei in tag.GetTaggedElementIds())
                {
                    if (lei.LinkedElementId != null && lei.LinkedElementId != ElementId.InvalidElementId)
                        ids.Add(lei.LinkedElementId.ToLongId());
                }
            }
#endif
            return ids;
        }

        private static void TrySetLeaderElbow(IndependentTag tag, XYZ elbow)
        {
            try
            {
#if REVIT_2019 || REVIT_2020 || REVIT_2021
                tag.LeaderElbow = elbow;
#else
                IList<Reference> refs = tag.GetTaggedReferences();
                if (refs != null && refs.Count > 0)
                {
                    tag.SetLeaderElbow(refs[0], elbow);
                }
#endif
            }
            catch { }
        }

        private static XYZ? TryGetLeaderEnd(IndependentTag tag)
        {
            try
            {
                if (tag.LeaderEndCondition != LeaderEndCondition.Free) return null;
#if REVIT_2019 || REVIT_2020 || REVIT_2021
                return tag.LeaderEnd;
#else
                IList<Reference> refs = tag.GetTaggedReferences();
                if (refs != null && refs.Count > 0)
                {
                    return tag.GetLeaderEnd(refs[0]);
                }
#endif
            }
            catch { }
            return null;
        }

        private static XYZ? TryGetTaggedElementAnchor(Document doc, IndependentTag tag, View view)
        {
            try
            {
                List<long> ids = GetTaggedIds(tag);
                if (ids.Count > 0)
                {
                    Element? el = doc.GetElement(ElementIdExtensions.FromLongId(ids[0]));
                    if (el != null)
                    {
                        return TryGetElementAnchor(el, view, Transform.Identity);
                    }
                }
            }
            catch { }
            return null;
        }

        private static void ApplyLeaderStyle(
            Document doc,
            IndependentTag tag,
            View view,
            XYZ? anchorHint,
            UvBoxMm? pureBoxNoLeader,
            string? leaderStyle,
            double? shelfPaperMm,
            string? endCondition)
        {
            if (!tag.HasLeader) return;

            string style = string.IsNullOrWhiteSpace(leaderStyle) ? "shelf" : leaderStyle!.Trim().ToLowerInvariant();
            if (style == "default" || style == "revit")
            {
                ApplyLeaderEndCondition(tag, endCondition);
                return;
            }

            // Capture current free end before toggling HasLeader for BBox calibration
            LeaderEndCondition prevCond = tag.LeaderEndCondition;
            XYZ? savedFreeEnd = TryGetLeaderEnd(tag);

            if (pureBoxNoLeader == null && style != "straight")
            {
                try
                {
                    tag.HasLeader = false;
                    doc.Regenerate();
                    pureBoxNoLeader = TryGetUvBox(tag, view);
                    tag.HasLeader = true;
                    if (prevCond == LeaderEndCondition.Free && savedFreeEnd != null)
                    {
                        tag.LeaderEndCondition = LeaderEndCondition.Free;
                        TrySetLeaderEnd(tag, savedFreeEnd);
                    }
                }
                catch
                {
                    try { tag.HasLeader = true; } catch { }
                }
            }

            ApplyLeaderEndCondition(tag, endCondition);

            if (style == "straight")
            {
                // Keep leader strictly straight (no elbow kink): clear any existing elbow by toggling HasLeader
                try
                {
                    tag.HasLeader = false;
                    tag.HasLeader = true;
                    if (tag.LeaderEndCondition == LeaderEndCondition.Free && savedFreeEnd != null)
                    {
                        TrySetLeaderEnd(tag, savedFreeEnd);
                    }
                }
                catch { }
                return;
            }

            // 'shelf' / 'elbow': align elbow.V to pure graphic BoundingBox centerV and place elbow.U
            // strictly outside the nearest BoundingBox edge (minU - shelf or maxU + shelf) on the same view-depth plane.
            XYZ head = tag.TagHeadPosition;
            XYZ? endPt = savedFreeEnd ?? TryGetLeaderEnd(tag) ?? anchorHint;
            if (endPt == null) return;
            if (head.DistanceTo(endPt) < 1e-4) return;

            XYZ origin = view.Origin;
            XYZ right = view.RightDirection;
            XYZ up = view.UpDirection;
            XYZ viewDir = view.ViewDirection;

            double headU = (head - origin).DotProduct(right) * FeetToMm;
            double headV = (head - origin).DotProduct(up) * FeetToMm;
            double headW = (head - origin).DotProduct(viewDir) * FeetToMm;
            double endU = (endPt - origin).DotProduct(right) * FeetToMm;

            double minU = pureBoxNoLeader?.MinU ?? headU;
            double maxU = pureBoxNoLeader?.MaxU ?? headU;
            double centerV = pureBoxNoLeader != null
                ? (pureBoxNoLeader.MinV + pureBoxNoLeader.MaxV) * 0.5
                : headV;
            double boxCenterU = (minU + maxU) * 0.5;

            double paperMm = Math.Max(2.0, shelfPaperMm ?? 6.0);
            double scale = Math.Max(1, view.Scale);
            double desiredShelfMm = paperMm * scale;

            double elbowU;
            if (boxCenterU >= endU)
            {
                double avail = minU - endU;
                double usedShelf = Math.Min(desiredShelfMm, Math.Max(0.0, avail * 0.8));
                elbowU = minU - usedShelf;
            }
            else
            {
                double avail = endU - maxU;
                double usedShelf = Math.Min(desiredShelfMm, Math.Max(0.0, avail * 0.8));
                elbowU = maxU + usedShelf;
            }

            XYZ elbow = origin
                + right * (elbowU * MmToFeet)
                + up * (centerV * MmToFeet)
                + viewDir * (headW * MmToFeet);

            TrySetLeaderElbow(tag, elbow);
        }

        private static void ApplyLeaderEndCondition(IndependentTag tag, string? endCondition)
        {
            if (string.IsNullOrWhiteSpace(endCondition)) return;
            string ec = endCondition!.Trim().ToLowerInvariant();
            try
            {
                if (ec == "free") tag.LeaderEndCondition = LeaderEndCondition.Free;
                else if (ec == "attached") tag.LeaderEndCondition = LeaderEndCondition.Attached;
            }
            catch { }
        }

        private static void TrySetLeaderEnd(IndependentTag tag, XYZ endPt)
        {
            try
            {
#if REVIT_2019 || REVIT_2020 || REVIT_2021
                tag.LeaderEnd = endPt;
#else
                IList<Reference> refs = tag.GetTaggedReferences();
                if (refs != null && refs.Count > 0)
                {
                    tag.SetLeaderEnd(refs[0], endPt);
                }
#endif
            }
            catch { }
        }

        private static XYZ? GetTagHead(Element tagElem)
        {
            if (tagElem is IndependentTag it) return it.TagHeadPosition;
            if (tagElem is SpatialElementTag st) return st.TagHeadPosition;
            return null;
        }

        private static void SetTagHead(Element tagElem, XYZ newHead, bool enableLeader)
        {
            if (tagElem is IndependentTag it)
            {
                if (enableLeader) it.HasLeader = true;
                it.TagHeadPosition = newHead;
            }
            else if (tagElem is SpatialElementTag st)
            {
                if (enableLeader) st.HasLeader = true;
                st.TagHeadPosition = newHead;
            }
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

        private static FamilySymbol? ResolveTagSymbol(Document doc, long? typeId, string? typeName)
        {
            if (typeId.HasValue && typeId.Value > 0)
            {
                return doc.GetElement(ElementIdExtensions.FromLongId(typeId.Value)) as FamilySymbol;
            }

            if (string.IsNullOrWhiteSpace(typeName)) return null;

            string query = typeName!.Trim();
            var symbols = new FilteredElementCollector(doc)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .Where(s => s.Category != null && s.Category.CategoryType == CategoryType.Annotation)
                .ToList();

            return symbols.FirstOrDefault(s =>
                       string.Equals(s.Name, query, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals($"{s.FamilyName}: {s.Name}", query, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(s.FamilyName, query, StringComparison.OrdinalIgnoreCase))
                   ?? symbols.FirstOrDefault(s =>
                       (s.Name?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0 ||
                       (s.FamilyName?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0);
        }

        private static MultiReferenceAnnotationType? ResolveMultiReferenceType(Document doc, long? typeId, string? typeName)
        {
            if (typeId.HasValue && typeId.Value > 0)
            {
                return doc.GetElement(ElementIdExtensions.FromLongId(typeId.Value)) as MultiReferenceAnnotationType;
            }

            var types = new FilteredElementCollector(doc)
                .OfClass(typeof(MultiReferenceAnnotationType))
                .Cast<MultiReferenceAnnotationType>()
                .ToList();

            if (types.Count == 0) return null;
            if (string.IsNullOrWhiteSpace(typeName)) return types[0];

            string query = typeName!.Trim();
            return types.FirstOrDefault(t => string.Equals(t.Name, query, StringComparison.OrdinalIgnoreCase))
                   ?? types.FirstOrDefault(t => (t.Name?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0)
                   ?? types[0];
        }

        private static TagOrientation ParseOrientation(string? value)
        {
            switch (value?.Trim().ToLowerInvariant())
            {
                case "vertical": return TagOrientation.Vertical;
#if !REVIT_2019 && !REVIT_2020 && !REVIT_2021
                case "model": return TagOrientation.AnyModelDirection;
#endif
                default: return TagOrientation.Horizontal;
            }
        }

        private static XYZ? TryGetElementAnchor(Element elem, View view, Transform transform)
        {
            if (elem.Location is LocationPoint lp && lp.Point != null)
            {
                return transform.OfPoint(lp.Point);
            }

            if (elem.Location is LocationCurve lc && lc.Curve != null)
            {
                return transform.OfPoint(lc.Curve.Evaluate(0.5, true));
            }

            BoundingBoxXYZ? bb = elem.get_BoundingBox(view) ?? elem.get_BoundingBox(null);
            if (bb != null)
            {
                XYZ mid = (bb.Min + bb.Max) * 0.5;
                return transform.OfPoint(mid);
            }

            return null;
        }

        private static XYZ ApplyUvOffset(XYZ point, View view, UvOffsetMm? offset)
        {
            if (offset == null) return point;
            return point
                + view.RightDirection * (offset.Du * MmToFeet)
                + view.UpDirection * (offset.Dv * MmToFeet);
        }

        private static XYZ UvToWorld(View view, double uMm, double vMm)
        {
            return view.Origin
                + view.RightDirection * (uMm * MmToFeet)
                + view.UpDirection * (vMm * MmToFeet);
        }

        private static UvPointMm WorldToUv(View view, XYZ p)
        {
            XYZ d = p - view.Origin;
            return new UvPointMm(
                Math.Round(d.DotProduct(view.RightDirection) * FeetToMm, 2),
                Math.Round(d.DotProduct(view.UpDirection) * FeetToMm, 2));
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
                UvPointMm uv = WorldToUv(view, new XYZ(x, y, z));
                if (uv.U < minU) minU = uv.U;
                if (uv.U > maxU) maxU = uv.U;
                if (uv.V < minV) minV = uv.V;
                if (uv.V > maxV) maxV = uv.V;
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
