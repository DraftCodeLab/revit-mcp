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
    internal static class TagLayoutService
    {
        private const double FeetToMm = TagInspectionService.FeetToMm;
        private const double MmToFeet = TagInspectionService.MmToFeet;

        public static void ExecuteMove(Document doc, View view, ManageTagsRequest request, ManageTagsResult result)
        {
            List<long>? tagIds = request.TagIds ?? request.ElementIds;
            if (tagIds == null || tagIds.Count == 0)
            { result.Success = false; result.ErrorMessage = "tagIds is required for action 'move'."; return; }

            FamilySymbol? newSymbol = (request.TagTypeId.HasValue || !string.IsNullOrWhiteSpace(request.TagTypeName))
                ? TagInspectionService.ResolveTagSymbol(doc, request.TagTypeId, request.TagTypeName)
                : null;

            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, request.ActionSummary, "Move tags");
            var updatedIds = new List<long>();
            var warnings = new List<WarningRecord>();

            using (var tx = RevitTransactionHandle.Start(doc, txName))
            {
                foreach (long rawId in tagIds.Distinct())
                {
                    Element? elem = doc.GetElement(ElementIdExtensions.FromLongId(rawId));
                    if (elem == null) continue;

                    if (elem is IndependentTag tag)
                    {
                        if (newSymbol != null && tag.GetTypeId() != newSymbol.Id)
                        {
                            try { tag.ChangeTypeId(newSymbol.Id); } catch (Exception caughtEx) { ExceptionTrace.Log(nameof(TagLayoutService), caughtEx); }
                        }

                        if (request.HeadPositionUvMm != null)
                            tag.TagHeadPosition = TagInspectionService.UvToWorld(view, request.HeadPositionUvMm.U, request.HeadPositionUvMm.V);
                        else if (request.OffsetUvMm != null)
                            tag.TagHeadPosition = TagInspectionService.ApplyUvOffset(tag.TagHeadPosition, view, request.OffsetUvMm);

                        if (request.HasLeader) tag.HasLeader = true;

                        if (request.LeaderElbowUvMm != null && tag.HasLeader)
                            TrySetLeaderElbow(tag, TagInspectionService.UvToWorld(view, request.LeaderElbowUvMm.U, request.LeaderElbowUvMm.V));
                        else if (tag.HasLeader)
                            ApplyLeaderStyle(doc, tag, view, TryGetTaggedElementAnchor(doc, tag, view), null, request.LeaderStyle, request.LeaderShelfMm, request.LeaderEndCondition);

                        updatedIds.Add(rawId);
                    }
                    else if (elem is SpatialElementTag spatialTag)
                    {
                        if (request.HeadPositionUvMm != null)
                            spatialTag.TagHeadPosition = TagInspectionService.UvToWorld(view, request.HeadPositionUvMm.U, request.HeadPositionUvMm.V);
                        else if (request.OffsetUvMm != null)
                            spatialTag.TagHeadPosition = TagInspectionService.ApplyUvOffset(spatialTag.TagHeadPosition, view, request.OffsetUvMm);

                        if (request.HasLeader) spatialTag.HasLeader = true;
                        updatedIds.Add(rawId);
                    }
                }

                tx.Commit();
                warnings.AddRange(tx.CapturedWarnings);
            }

            result.UpdatedTagIds = updatedIds;
            result.UpdatedCount = updatedIds.Count;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = updatedIds.Count > 0;
            result.Message = $"Updated {updatedIds.Count} tag(s).";
        }

        public static int AutoStaggerTags(
            Document doc,
            View view,
            List<Element> createdTags,
            double? staggerStepMm,
            string? leaderStyle = null,
            double? leaderShelfMm = null,
            string? leaderEndCondition = null)
        {
            double stepMm = staggerStepMm.HasValue && staggerStepMm.Value > 1.0 ? staggerStepMm.Value : Math.Max(150.0, view.Scale * 3.5);
            var fixedBoxes = new List<(long Id, UvBoxMm Box)>();
            var createdSet = new HashSet<long>(createdTags.Select(t => t.Id.ToLongId()));

            foreach (TagInfo t in TagInspectionService.CollectViewTags(doc, view))
                if (!createdSet.Contains(t.TagId) && t.BoundsUvMm != null) fixedBoxes.Add((t.TagId, t.BoundsUvMm));

            foreach (Dimension dim in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>())
            {
                UvBoxMm? box = TagInspectionService.TryGetUvBox(dim, view);
                if (box != null) fixedBoxes.Add((dim.Id.ToLongId(), box));
            }

            int staggered = 0;
            (double du, double dv)[] dirs = { (0, 1), (0, -1), (1, 0), (-1, 0), (1, 1), (-1, 1), (1, -1), (-1, -1) };

            foreach (Element tagElem in createdTags)
            {
                UvBoxMm? box = TagInspectionService.TryGetUvBox(tagElem, view);
                if (box == null) continue;
                if (!OverlapsAny(box, fixedBoxes)) { fixedBoxes.Add((tagElem.Id.ToLongId(), box)); continue; }

                XYZ? origHead = GetTagHead(tagElem);
                if (origHead == null) { fixedBoxes.Add((tagElem.Id.ToLongId(), box)); continue; }

                bool placed = false;
                for (int ring = 1; ring <= 4 && !placed; ring++)
                {
                    foreach (var (du, dv) in dirs)
                    {
                        double shiftU = du * stepMm * ring, shiftV = dv * stepMm * ring;
                        var candidateBox = new UvBoxMm { MinU = box.MinU + shiftU, MaxU = box.MaxU + shiftU, MinV = box.MinV + shiftV, MaxV = box.MaxV + shiftV };
                        if (!OverlapsAny(candidateBox, fixedBoxes))
                        {
                            XYZ newHead = origHead + view.RightDirection * (shiftU * MmToFeet) + view.UpDirection * (shiftV * MmToFeet);
                            SetTagHead(tagElem, newHead, enableLeader: true);
                            if (tagElem is IndependentTag itMoved)
                                ApplyLeaderStyle(doc, itMoved, view, origHead, null, leaderStyle, leaderShelfMm, leaderEndCondition);
                            fixedBoxes.Add((tagElem.Id.ToLongId(), candidateBox));
                            staggered++;
                            placed = true;
                            break;
                        }
                    }
                }
                if (!placed) fixedBoxes.Add((tagElem.Id.ToLongId(), box));
            }

            return staggered;
        }

        public static void ApplyLeaderStyle(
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
            if (style == "default" || style == "revit") { ApplyLeaderEndCondition(tag, endCondition); return; }

            LeaderEndCondition prevCond = tag.LeaderEndCondition;
            XYZ? savedFreeEnd = TryGetLeaderEnd(tag);

            if (pureBoxNoLeader == null && style != "straight")
            {
                try
                {
                    tag.HasLeader = false;
                    doc.Regenerate();
                    pureBoxNoLeader = TagInspectionService.TryGetUvBox(tag, view);
                    tag.HasLeader = true;
                    if (prevCond == LeaderEndCondition.Free && savedFreeEnd != null)
                    {
                        tag.LeaderEndCondition = LeaderEndCondition.Free;
                        TrySetLeaderEnd(tag, savedFreeEnd);
                    }
                }
                catch (Exception caughtEx)
                {
                    ExceptionTrace.Log(nameof(TagLayoutService), caughtEx);
                    try { tag.HasLeader = true; } catch (Exception innerCaughtEx) { ExceptionTrace.Log(nameof(TagLayoutService), innerCaughtEx); }
                }
            }

            ApplyLeaderEndCondition(tag, endCondition);

            if (style == "straight")
            {
                try
                {
                    tag.HasLeader = false;
                    tag.HasLeader = true;
                    if (tag.LeaderEndCondition == LeaderEndCondition.Free && savedFreeEnd != null) TrySetLeaderEnd(tag, savedFreeEnd);
                }
                catch (Exception caughtEx) { ExceptionTrace.Log(nameof(TagLayoutService), caughtEx); }
                return;
            }

            XYZ head = tag.TagHeadPosition;
            XYZ? endPt = savedFreeEnd ?? TryGetLeaderEnd(tag) ?? anchorHint;
            if (endPt == null || head.DistanceTo(endPt) < 1e-4) return;

            XYZ origin = view.Origin, right = view.RightDirection, up = view.UpDirection, viewDir = view.ViewDirection;
            double headU = (head - origin).DotProduct(right) * FeetToMm;
            double headV = (head - origin).DotProduct(up) * FeetToMm;
            double headW = (head - origin).DotProduct(viewDir) * FeetToMm;
            double endU = (endPt - origin).DotProduct(right) * FeetToMm;

            double minU = pureBoxNoLeader?.MinU ?? headU;
            double maxU = pureBoxNoLeader?.MaxU ?? headU;
            double centerV = pureBoxNoLeader != null ? (pureBoxNoLeader.MinV + pureBoxNoLeader.MaxV) * 0.5 : headV;
            double boxCenterU = (minU + maxU) * 0.5;
            double desiredShelfMm = Math.Max(2.0, shelfPaperMm ?? 6.0) * Math.Max(1, view.Scale);

            double elbowU = boxCenterU >= endU
                ? minU - Math.Min(desiredShelfMm, Math.Max(0.0, (minU - endU) * 0.8))
                : maxU + Math.Min(desiredShelfMm, Math.Max(0.0, (endU - maxU) * 0.8));

            XYZ elbow = origin + right * (elbowU * MmToFeet) + up * (centerV * MmToFeet) + viewDir * (headW * MmToFeet);
            TrySetLeaderElbow(tag, elbow);
        }

        private static bool OverlapsAny(UvBoxMm box, List<(long Id, UvBoxMm Box)> obstacles)
        {
            for (int i = 0; i < obstacles.Count; i++)
                if (TagInspectionService.ComputeOverlapArea(box, obstacles[i].Box) > 1.0) return true;
            return false;
        }

        private static void TrySetLeaderElbow(IndependentTag tag, XYZ elbow)
        {
            try
            {
#if REVIT_2019 || REVIT_2020 || REVIT_2021
                tag.LeaderElbow = elbow;
#else
                IList<Reference> refs = tag.GetTaggedReferences();
                if (refs != null && refs.Count > 0) tag.SetLeaderElbow(refs[0], elbow);
#endif
            }
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(TagLayoutService), caughtEx); }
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
                if (refs != null && refs.Count > 0) return tag.GetLeaderEnd(refs[0]);
#endif
            }
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(TagLayoutService), caughtEx); }
            return null;
        }

        private static void TrySetLeaderEnd(IndependentTag tag, XYZ endPt)
        {
            try
            {
#if REVIT_2019 || REVIT_2020 || REVIT_2021
                tag.LeaderEnd = endPt;
#else
                IList<Reference> refs = tag.GetTaggedReferences();
                if (refs != null && refs.Count > 0) tag.SetLeaderEnd(refs[0], endPt);
#endif
            }
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(TagLayoutService), caughtEx); }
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
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(TagLayoutService), caughtEx); }
        }

        private static XYZ? TryGetTaggedElementAnchor(Document doc, IndependentTag tag, View view)
        {
            try
            {
                List<long> ids = TagInspectionService.GetTaggedIds(tag);
                if (ids.Count > 0 && doc.GetElement(ElementIdExtensions.FromLongId(ids[0])) is Element el)
                    return TagInspectionService.TryGetElementAnchor(el, view, Transform.Identity);
            }
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(TagLayoutService), caughtEx); }
            return null;
        }

        private static XYZ? GetTagHead(Element tagElem) => tagElem is IndependentTag it ? it.TagHeadPosition : (tagElem as SpatialElementTag)?.TagHeadPosition;

        private static void SetTagHead(Element tagElem, XYZ newHead, bool enableLeader)
        {
            if (tagElem is IndependentTag it) { if (enableLeader) it.HasLeader = true; it.TagHeadPosition = newHead; }
            else if (tagElem is SpatialElementTag st) { if (enableLeader) st.HasLeader = true; st.TagHeadPosition = newHead; }
        }
    }
}
