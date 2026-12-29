using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;

namespace RevitMCP.Plugin.Commands
{
    internal static class ElementGraphicsOverrideService
    {
        public static List<ElementId> ResolveTargetIds(Document doc, List<long>? ids)
        {
            var targetIds = new List<ElementId>();
            if (ids == null) return targetIds;

            foreach (long id in ids)
            {
                if (doc.GetElement(ElementIdExtensions.FromLongId(id)) is Element elem)
                {
                    targetIds.Add(elem.Id);
                }
            }
            return targetIds;
        }

        public static VisualOverrideResult ExecuteIsolate(View view, List<ElementId> targetIds, VisualOverrideResult result)
        {
            if (targetIds.Count == 0)
            {
                return new VisualOverrideResult { Success = false, ErrorMessage = "No valid element IDs provided to isolate." };
            }
            view.IsolateElementsTemporary(targetIds);
            result.Success = true;
            result.AffectedElementIds = targetIds.Select(x => x.ToLongId()).ToList();
            return result;
        }

        public static VisualOverrideResult ExecuteResetIsolate(View view, VisualOverrideResult result)
        {
            if (view.IsInTemporaryViewMode(TemporaryViewMode.TemporaryHideIsolate))
            {
                view.DisableTemporaryViewMode(TemporaryViewMode.TemporaryHideIsolate);
            }
            result.Success = true;
            return result;
        }

        public static void ApplyGraphicsOverride(Document doc, View view, List<ElementId> targetIds, VisualOverrideRequest request, VisualOverrideResult result)
        {
            var ogs = new OverrideGraphicSettings();
            if (request.Transparency.HasValue) ogs.SetSurfaceTransparency(Math.Max(0, Math.Min(100, request.Transparency.Value)));
            if (request.Halftone.HasValue) ogs.SetHalftone(request.Halftone.Value);

            if (request.Color != null)
            {
                var c = new Color(request.Color.R, request.Color.G, request.Color.B);
                ogs.SetProjectionLineColor(c);
                ogs.SetCutLineColor(c);

                FillPatternElement? solidFill = new FilteredElementCollector(doc)
                    .OfClass(typeof(FillPatternElement))
                    .Cast<FillPatternElement>()
                    .FirstOrDefault(fp => fp.GetFillPattern().IsSolidFill);

                if (solidFill != null)
                {
                    ogs.SetSurfaceForegroundPatternId(solidFill.Id);
                    ogs.SetSurfaceForegroundPatternColor(c);
                    ogs.SetCutForegroundPatternId(solidFill.Id);
                    ogs.SetCutForegroundPatternColor(c);
                }
            }

            foreach (ElementId id in targetIds) view.SetElementOverrides(id, ogs);
            result.AffectedElementIds = targetIds.Select(x => x.ToLongId()).ToList();
        }

        public static void ResetGraphicsOverride(View view, List<ElementId> targetIds, VisualOverrideResult result)
        {
            var defaultOgs = new OverrideGraphicSettings();
            foreach (ElementId id in targetIds) view.SetElementOverrides(id, defaultOgs);
            result.AffectedElementIds = targetIds.Select(x => x.ToLongId()).ToList();
        }

        public static void HideElements(Document doc, View view, List<ElementId> targetIds, VisualOverrideResult result)
        {
            List<ElementId> validToHide = targetIds.Where(id => doc.GetElement(id)?.CanBeHidden(view) == true).ToList();
            if (validToHide.Count > 0) view.HideElements(validToHide);
            result.AffectedElementIds = validToHide.Select(x => x.ToLongId()).ToList();
        }

        public static void UnhideElements(View view, List<ElementId> targetIds, VisualOverrideResult result)
        {
            if (targetIds.Count > 0) view.UnhideElements(targetIds);
            result.AffectedElementIds = targetIds.Select(x => x.ToLongId()).ToList();
        }

        public static void SetRebarPresentation(Document doc, View view, List<ElementId> targetIds, VisualOverrideRequest request, VisualOverrideResult result)
        {
            var affected = new List<long>();
            View3D? view3D = view as View3D;

            foreach (ElementId id in targetIds)
            {
                Element? elem = doc.GetElement(id);
                if (elem is Rebar rebar)
                {
                    ApplyRebarSolid(rebar, view3D, request.SolidIn3D);
                    if (request.UnobscuredInView.HasValue)
                    {
                        try { rebar.SetUnobscuredInView(view, request.UnobscuredInView.Value); }
                        catch (Exception caughtEx) { ExceptionTrace.Log(nameof(ElementGraphicsOverrideService), caughtEx); }
                    }
                    affected.Add(rebar.Id.ToLongId());
                }
                else if (elem is AreaReinforcement areaRebar)
                {
                    ApplyRebarSolid(areaRebar, view3D, request.SolidIn3D);
                    if (request.UnobscuredInView.HasValue)
                    {
                        try { areaRebar.SetUnobscuredInView(view, request.UnobscuredInView.Value); }
                        catch (Exception caughtEx) { ExceptionTrace.Log(nameof(ElementGraphicsOverrideService), caughtEx); }
                    }
                    affected.Add(areaRebar.Id.ToLongId());
                }
            }

            result.AffectedElementIds = affected;
        }

        private static void ApplyRebarSolid(Element rebarElement, View3D? view3D, bool? solidIn3D)
        {
            if (!solidIn3D.HasValue || view3D == null) return;
            try
            {
                var method = rebarElement.GetType().GetMethod("SetSolidInView", new[] { typeof(View3D), typeof(bool) });
                method?.Invoke(rebarElement, new object[] { view3D, solidIn3D.Value });
            }
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(ElementGraphicsOverrideService), caughtEx); }
        }
    }
}
