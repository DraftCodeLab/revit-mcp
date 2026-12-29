using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.Scripting;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Commands
{
    internal static class TagCreationService
    {
        private const double MmToFeet = TagInspectionService.MmToFeet;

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

        public static void ExecuteTagElements(Document doc, View view, ManageTagsRequest request, ManageTagsResult result)
        {
            if (request.ElementIds == null || request.ElementIds.Count == 0)
            { result.Success = false; result.ErrorMessage = "elementIds is required for action 'tag_elements'."; return; }

            string mode = request.TagMode?.Trim().ToLowerInvariant() ?? "by_category";
            TagOrientation orientation = ParseOrientation(request.Orientation);
            FamilySymbol? requestedSymbol = TagInspectionService.ResolveTagSymbol(doc, request.TagTypeId, request.TagTypeName);

            RevitLinkInstance? linkInstance = null;
            Document sourceDoc = doc;
            Transform linkTransform = Transform.Identity;
            if (request.LinkInstanceId.HasValue && request.LinkInstanceId.Value > 0)
            {
                linkInstance = doc.GetElement(ElementIdExtensions.FromLongId(request.LinkInstanceId.Value)) as RevitLinkInstance;
                if (linkInstance == null) { result.Success = false; result.ErrorMessage = $"RevitLinkInstance {request.LinkInstanceId.Value} not found."; return; }
                sourceDoc = linkInstance.GetLinkDocument();
                if (sourceDoc == null) { result.Success = false; result.ErrorMessage = $"Linked document for RevitLinkInstance {request.LinkInstanceId.Value} is not loaded."; return; }
                linkTransform = linkInstance.GetTotalTransform();
            }

            HashSet<long> alreadyTagged = request.SkipAlreadyTagged ? TagInspectionService.CollectTaggedElementIds(doc, view) : new HashSet<long>();
            var items = new List<TagOperationItemResult>();
            var createdIds = new List<long>();
            var createdTags = new List<Element>();
            var warnings = new List<WarningRecord>();
            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, "Tag elements");

            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                if (requestedSymbol != null && !requestedSymbol.IsActive) requestedSymbol.Activate();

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
                            items.Add(new TagOperationItemResult { ElementId = rawId, Success = true, Skipped = true, Message = "Already tagged on this view." });
                            continue;
                        }

                        Element? elem = sourceDoc.GetElement(ElementIdExtensions.FromLongId(rawId));
                        if (elem == null) { items.Add(new TagOperationItemResult { ElementId = rawId, Success = false, Message = "Element not found." }); continue; }

                        XYZ? anchor = TagInspectionService.TryGetElementAnchor(elem, view, linkTransform);
                        if (anchor == null) { items.Add(new TagOperationItemResult { ElementId = rawId, Success = false, Message = "Could not determine element location/bounding box in view." }); continue; }

                        XYZ headPoint = TagInspectionService.ApplyUvOffset(anchor, view, request.OffsetUvMm);
                        try
                        {
                            Element? createdTag = CreateSingleTag(doc, view, elem, linkInstance, headPoint, calibrateLeaderWithBBox ? false : request.HasLeader, revitTagMode, orientation, requestedSymbol);
                            if (createdTag != null)
                            {
                                if (createdTag is IndependentTag itTag && calibrateLeaderWithBBox) pendingLeaders.Add((itTag, anchor));
                                long tagId = createdTag.Id.ToLongId();
                                createdIds.Add(tagId);
                                createdTags.Add(createdTag);
                                items.Add(new TagOperationItemResult { ElementId = rawId, TagId = tagId, Success = true });
                            }
                            else
                            {
                                items.Add(new TagOperationItemResult { ElementId = rawId, Success = false, Message = "Revit returned null tag (check loaded tag family for this category)." });
                            }
                        }
                        catch (Exception ex) { items.Add(new TagOperationItemResult { ElementId = rawId, Success = false, Message = ex.Message }); }
                    }

                    if (pendingLeaders.Count > 0)
                    {
                        doc.Regenerate();
                        foreach (var (itTag, anchorPt) in pendingLeaders)
                        {
                            UvBoxMm? pureBox = TagInspectionService.TryGetUvBox(itTag, view);
                            itTag.HasLeader = true;
                            TagLayoutService.ApplyLeaderStyle(doc, itTag, view, anchorPt, pureBox, request.LeaderStyle, request.LeaderShelfMm, request.LeaderEndCondition);
                        }
                    }
                }

                if (request.AutoStagger && createdTags.Count > 0)
                {
                    doc.Regenerate();
                    result.StaggeredCount = TagLayoutService.AutoStaggerTags(doc, view, createdTags, request.StaggerStepMm, request.LeaderStyle, request.LeaderShelfMm, request.LeaderEndCondition);
                }
                else if (createdTags.Count > 0) doc.Regenerate();

                int blankOrQuestionTags = 0;
                foreach (TagOperationItemResult item in items)
                {
                    if (!item.Success || !item.TagId.HasValue) continue;
                    string? text = TryGetTagDisplayText(doc.GetElement(ElementIdExtensions.FromLongId(item.TagId.Value)));
                    item.TagText = text;
                    if (string.IsNullOrWhiteSpace(text) || text!.Trim() == "?") blankOrQuestionTags++;
                }

                if (blankOrQuestionTags > 0)
                {
                    warnings.Add(new WarningRecord
                    {
                        Severity = "Warning",
                        Message = $"{blankOrQuestionTags} created tag(s) display '?' or empty text (this tag family reads a blank/different parameter). " +
                                  "DO NOT edit/modify tag .rfa families (Revit API cannot edit Tag Labels) and DO NOT invent/overwrite model element parameters unless the user explicitly asked for it. " +
                                  "Instead, pick another loaded tagTypeId from SQL table tag_types (including Multi-Category tags with built_in_category='OST_MultiCategoryTags'), or report the blank parameter to the user."
                    });
                }

                tx.Commit();
                warnings.AddRange(tx.CapturedWarnings);
            }

            result.CreatedTagIds = createdIds;
            result.CreatedCount = createdIds.Count;
            result.Items = items;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Overlaps = TagInspectionService.DetectTagOverlaps(doc, view, TagInspectionService.CollectViewTags(doc, view));
            result.Success = createdIds.Count > 0 || result.SkippedCount > 0;
            result.Message = $"Created {result.CreatedCount} tag(s), skipped {result.SkippedCount}, staggered {result.StaggeredCount}, remaining overlaps: {result.Overlaps.Count}.";
            if (!result.Success && items.Count > 0) result.ErrorMessage = items.FirstOrDefault(i => !i.Success)?.Message ?? "Failed to create tags.";
        }

        public static void ExecuteCreateMultiReference(Document doc, View view, ManageTagsRequest request, ManageTagsResult result)
        {
            MultiReferenceAnnotationSpec? spec = request.MultiReference;
            List<long>? ids = spec?.ElementIds ?? request.ElementIds;
            if (ids == null || ids.Count == 0)
            { result.Success = false; result.ErrorMessage = "multiReference.elementIds (or elementIds) is required for 'create_multi_reference'."; return; }

            MultiReferenceAnnotationType? mraType = ResolveMultiReferenceType(doc, spec?.TypeId ?? request.TagTypeId, spec?.TypeName ?? request.TagTypeName);
            if (mraType == null) { result.Success = false; result.ErrorMessage = "No MultiReferenceAnnotationType found in the document."; return; }

            var elemIds = new List<ElementId>();
            var anchors = new List<XYZ>();
            foreach (long rawId in ids.Distinct())
            {
                ElementId eid = ElementIdExtensions.FromLongId(rawId);
                Element? elem = doc.GetElement(eid);
                if (elem == null) continue;
                elemIds.Add(eid);
                XYZ? a = TagInspectionService.TryGetElementAnchor(elem, view, Transform.Identity);
                if (a != null) anchors.Add(a);
            }

            if (elemIds.Count == 0) { result.Success = false; result.ErrorMessage = "None of the specified elements were found for MultiReferenceAnnotation."; return; }

            XYZ avg = anchors.Count > 0 ? new XYZ(anchors.Average(p => p.X), anchors.Average(p => p.Y), anchors.Average(p => p.Z)) : view.Origin;
            XYZ dimOrigin = spec?.DimensionLineOriginUvMm != null ? TagInspectionService.UvToWorld(view, spec.DimensionLineOriginUvMm.U, spec.DimensionLineOriginUvMm.V) : avg;
            XYZ dimDir = (spec?.Direction?.Trim().ToLowerInvariant() ?? "horizontal") == "vertical" ? view.UpDirection : view.RightDirection;
            XYZ tagHead = spec?.TagHeadUvMm != null ? TagInspectionService.UvToWorld(view, spec.TagHeadUvMm.U, spec.TagHeadUvMm.V) : dimOrigin + view.UpDirection * (500.0 * MmToFeet);

            var options = new MultiReferenceAnnotationOptions(mraType)
            {
                DimensionLineOrigin = dimOrigin,
                DimensionLineDirection = dimDir,
                DimensionPlaneNormal = view.ViewDirection,
                TagHeadPosition = tagHead
            };
            options.SetElementsToDimension(elemIds);

            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, "Create multi-reference annotation");
            var warnings = new List<WarningRecord>();
            long createdId;

            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                createdId = MultiReferenceAnnotation.Create(doc, view.Id, options).Id.ToLongId();
                tx.Commit();
                warnings.AddRange(tx.CapturedWarnings);
            }

            result.CreatedTagIds = new List<long> { createdId };
            result.CreatedCount = 1;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Created MultiReferenceAnnotation {createdId} for {elemIds.Count} element(s).";
        }

        public static void ExecuteDelete(Document doc, ManageTagsRequest request, ManageTagsResult result)
        {
            List<long>? tagIds = request.TagIds ?? request.ElementIds;
            if (tagIds == null || tagIds.Count == 0) { result.Success = false; result.ErrorMessage = "tagIds is required for action 'delete'."; return; }

            var toDelete = tagIds.Distinct().Select(ElementIdExtensions.FromLongId).Where(id => doc.GetElement(id) != null).ToList();
            if (toDelete.Count == 0) { result.Success = false; result.ErrorMessage = "None of the specified tag IDs were found."; return; }

            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, "Delete tags");
            var warnings = new List<WarningRecord>();
            ICollection<ElementId> deleted;

            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                deleted = doc.Delete(toDelete);
                tx.Commit();
                warnings.AddRange(tx.CapturedWarnings);
            }

            result.DeletedTagIds = deleted.Select(id => id.ToLongId()).ToList();
            result.DeletedCount = result.DeletedTagIds.Count;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = true;
            result.Message = $"Deleted {result.DeletedCount} tag element(s).";
        }

        private static void CreateMultiLeaderTag(
            Document doc, View view, Document sourceDoc, RevitLinkInstance? linkInstance, Transform linkTransform,
            ManageTagsRequest request, FamilySymbol? requestedSymbol, TagOrientation orientation,
            List<long> createdIds, List<Element> createdTags, List<TagOperationItemResult> items)
        {
#if REVIT_2019 || REVIT_2020 || REVIT_2021
            items.Add(new TagOperationItemResult { ElementId = request.ElementIds!.First(), Success = false, Message = "tagMode='multi_leader' (IndependentTag.AddReferences) requires Revit 2022 or newer." });
#else
            var refs = new List<Reference>();
            var anchors = new List<XYZ>();
            foreach (long rawId in request.ElementIds!.Distinct())
            {
                Element? elem = sourceDoc.GetElement(ElementIdExtensions.FromLongId(rawId));
                if (elem == null) continue;
                refs.Add(linkInstance != null ? new Reference(elem).CreateLinkReference(linkInstance) : new Reference(elem));
                XYZ? a = TagInspectionService.TryGetElementAnchor(elem, view, linkTransform);
                if (a != null) anchors.Add(a);
            }

            if (refs.Count == 0)
            { items.Add(new TagOperationItemResult { ElementId = request.ElementIds!.First(), Success = false, Message = "None of the specified elements were found." }); return; }

            XYZ headPoint = request.HeadPositionUvMm != null
                ? TagInspectionService.UvToWorld(view, request.HeadPositionUvMm.U, request.HeadPositionUvMm.V)
                : (anchors.Count > 0
                    ? TagInspectionService.ApplyUvOffset(new XYZ(anchors.Average(p => p.X), anchors.Average(p => p.Y), anchors.Average(p => p.Z)), view, request.OffsetUvMm)
                    : view.Origin);

            IndependentTag tag = requestedSymbol != null
                ? IndependentTag.Create(doc, requestedSymbol.Id, view.Id, refs[0], true, orientation, headPoint)
                : IndependentTag.Create(doc, view.Id, refs[0], true, TagMode.TM_ADDBY_CATEGORY, orientation, headPoint);

            if (refs.Count > 1) tag.AddReferences(refs.Skip(1).ToList());

            long tagId = tag.Id.ToLongId();
            createdIds.Add(tagId);
            createdTags.Add(tag);
            items.Add(new TagOperationItemResult { ElementId = request.ElementIds!.First(), TagId = tagId, Success = true, Message = $"Created multi-leader tag referencing {refs.Count} element(s)." });
#endif
        }

        private static Element? CreateSingleTag(Document doc, View view, Element elem, RevitLinkInstance? linkInstance, XYZ headPoint, bool hasLeader, TagMode tagMode, TagOrientation orientation, FamilySymbol? requestedSymbol)
        {
            if (elem is Room room)
            {
                LinkElementId linkElemId = linkInstance != null ? new LinkElementId(linkInstance.Id, room.Id) : new LinkElementId(room.Id);
                RoomTag rt = doc.Create.NewRoomTag(linkElemId, new UV(headPoint.X, headPoint.Y), view.Id);
                if (rt != null)
                {
                    if (requestedSymbol != null && rt.GetTypeId() != requestedSymbol.Id) { try { rt.ChangeTypeId(requestedSymbol.Id); } catch (Exception caughtEx) { ExceptionTrace.Log(nameof(TagCreationService), caughtEx); } }
                    rt.HasLeader = hasLeader;
                }
                return rt;
            }
            if (elem is Space space && linkInstance == null)
            {
                SpaceTag st = doc.Create.NewSpaceTag(space, new UV(headPoint.X, headPoint.Y), view);
                if (st != null)
                {
                    if (requestedSymbol != null && st.GetTypeId() != requestedSymbol.Id) { try { st.ChangeTypeId(requestedSymbol.Id); } catch (Exception caughtEx) { ExceptionTrace.Log(nameof(TagCreationService), caughtEx); } }
                    st.HasLeader = hasLeader;
                }
                return st;
            }
            if (elem is Area area && linkInstance == null && view is ViewPlan viewPlan)
            {
                AreaTag at = doc.Create.NewAreaTag(viewPlan, area, new UV(headPoint.X, headPoint.Y));
                if (at != null)
                {
                    if (requestedSymbol != null && at.GetTypeId() != requestedSymbol.Id) { try { at.ChangeTypeId(requestedSymbol.Id); } catch (Exception caughtEx) { ExceptionTrace.Log(nameof(TagCreationService), caughtEx); } }
                    at.HasLeader = hasLeader;
                }
                return at;
            }

            Reference reference = linkInstance != null ? new Reference(elem).CreateLinkReference(linkInstance) : new Reference(elem);
            if (requestedSymbol != null) return IndependentTag.Create(doc, requestedSymbol.Id, view.Id, reference, hasLeader, orientation, headPoint);

            try
            {
                IndependentTag? created = IndependentTag.Create(doc, view.Id, reference, hasLeader, tagMode, orientation, headPoint);
                if (created != null) return created;
            }
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(TagCreationService), caughtEx); }

            FamilySymbol? fallbackSymbol = TryFindFallbackTagSymbol(doc, elem, tagMode);
            if (fallbackSymbol != null)
            {
                if (!fallbackSymbol.IsActive) fallbackSymbol.Activate();
                return IndependentTag.Create(doc, fallbackSymbol.Id, view.Id, reference, hasLeader, orientation, headPoint);
            }

            return IndependentTag.Create(doc, view.Id, reference, hasLeader, tagMode, orientation, headPoint);
        }

        private static FamilySymbol? TryFindFallbackTagSymbol(Document doc, Element elem, TagMode tagMode)
        {
            if (tagMode == TagMode.TM_ADDBY_MATERIAL) return FindFirstTagSymbolOfCategory(doc, BuiltInCategory.OST_MaterialTags);
            Category? elemCat = elem.Category;
            if (elemCat != null)
            {
                BuiltInCategory elemBic = (BuiltInCategory)elemCat.Id.ToLongId();
                if (Enum.IsDefined(typeof(BuiltInCategory), elemBic))
                {
                    if (ElementToTagCategoryMap.TryGetValue(elemBic, out BuiltInCategory mappedTagBic))
                    {
                        FamilySymbol? exact = FindFirstTagSymbolOfCategory(doc, mappedTagBic);
                        if (exact != null) return exact;
                    }
                    else
                    {
                        string bicName = elemBic.ToString();
                        string stem = bicName.EndsWith("s", StringComparison.Ordinal) ? bicName.Substring(0, bicName.Length - 1) : bicName;
                        if (Enum.TryParse(stem + "Tags", out BuiltInCategory guessedTagBic))
                        {
                            FamilySymbol? guessed = FindFirstTagSymbolOfCategory(doc, guessedTagBic);
                            if (guessed != null) return guessed;
                        }
                    }
                }
            }
            return FindFirstTagSymbolOfCategory(doc, BuiltInCategory.OST_MultiCategoryTags);
        }

        private static FamilySymbol? FindFirstTagSymbolOfCategory(Document doc, BuiltInCategory tagCategory)
        {
            try
            {
                ElementId defaultId = doc.GetDefaultFamilyTypeId(new ElementId(tagCategory));
                if (defaultId != null && defaultId != ElementId.InvalidElementId && doc.GetElement(defaultId) is FamilySymbol defaultSym) return defaultSym;

                var symbols = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).OfCategory(tagCategory).WhereElementIsElementType().Cast<FamilySymbol>().ToList();
                return symbols.FirstOrDefault(s => s.IsActive) ?? symbols.FirstOrDefault();
            }
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(TagCreationService), caughtEx); return null; }
        }

        private static MultiReferenceAnnotationType? ResolveMultiReferenceType(Document doc, long? typeId, string? typeName)
        {
            if (typeId.HasValue && typeId.Value > 0) return doc.GetElement(ElementIdExtensions.FromLongId(typeId.Value)) as MultiReferenceAnnotationType;
            var types = new FilteredElementCollector(doc).OfClass(typeof(MultiReferenceAnnotationType)).Cast<MultiReferenceAnnotationType>().ToList();
            if (types.Count == 0) return null;
            if (string.IsNullOrWhiteSpace(typeName)) return types[0];
            string query = typeName!.Trim();
            return types.FirstOrDefault(t => string.Equals(t.Name, query, StringComparison.OrdinalIgnoreCase))
                   ?? types.FirstOrDefault(t => (t.Name?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0)
                   ?? types[0];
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
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(TagCreationService), caughtEx); }
            return null;
        }

        private static TagOrientation ParseOrientation(string? value) => value?.Trim().ToLowerInvariant() switch
        {
            "vertical" => TagOrientation.Vertical,
#if !REVIT_2019 && !REVIT_2020 && !REVIT_2021
            "model" => TagOrientation.AnyModelDirection,
#endif
            _ => TagOrientation.Horizontal
        };
    }
}
