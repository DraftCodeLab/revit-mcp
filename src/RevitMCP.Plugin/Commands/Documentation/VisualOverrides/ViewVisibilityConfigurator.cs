using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;

namespace RevitMCP.Plugin.Commands
{
    internal static class ViewVisibilityConfigurator
    {
        public static void ExecuteConfigureView(Document doc, View view, VisualOverrideRequest request, VisualOverrideResult result)
        {
            var applied = new List<string>();
            var warnings = new List<string>();
            ConfigureViewInTransaction(doc, view, request, applied, warnings);
            result.AffectedElementIds = new List<long> { view.Id.ToLongId() };
            result.ViewSettings = CollectViewSettings(doc, view, applied, warnings);
        }

        public static ViewSettingsInfo CollectViewSettings(
            Document doc,
            View view,
            List<string>? appliedChanges = null,
            List<string>? warnings = null)
        {
            var info = new ViewSettingsInfo
            {
                ViewType = view.ViewType.ToString(),
                Scale = view.Scale,
                DisplayStyle = SafeGetEnumString(() => view.DisplayStyle.ToString()),
                DetailLevel = SafeGetEnumString(() => view.DetailLevel.ToString()),
                Discipline = SafeGetEnumString(() => view.Discipline.ToString()),
                AppliedChanges = appliedChanges != null && appliedChanges.Count > 0 ? appliedChanges : null,
                Warnings = warnings != null && warnings.Count > 0 ? warnings : null
            };

            if (view.ViewTemplateId != null && view.ViewTemplateId != ElementId.InvalidElementId)
            {
                info.ViewTemplateId = view.ViewTemplateId.ToLongId();
                info.ViewTemplateName = doc.GetElement(view.ViewTemplateId)?.Name;
            }

            try
            {
                var hiddenCats = new List<string>();
                foreach (Category cat in doc.Settings.Categories)
                {
                    if (cat == null) continue;
                    try
                    {
                        if (view.CanCategoryBeHidden(cat.Id) && view.GetCategoryHidden(cat.Id)) hiddenCats.Add(cat.Name);
                    }
                    catch (Exception caughtEx) { ExceptionTrace.Log(nameof(ViewVisibilityConfigurator), caughtEx); }
                }
                if (hiddenCats.Count > 0)
                {
                    hiddenCats.Sort(StringComparer.OrdinalIgnoreCase);
                    info.HiddenCategories = hiddenCats;
                }
            }
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(ViewVisibilityConfigurator), caughtEx); }

            try
            {
                var linkTypes = new FilteredElementCollector(doc)
                    .OfClass(typeof(RevitLinkType))
                    .Cast<RevitLinkType>()
                    .Select(lt => new LinkTypeVisibilityInfo { TypeId = lt.Id.ToLongId(), Name = lt.Name ?? string.Empty, IsHidden = lt.IsHidden(view) })
                    .OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (linkTypes.Count > 0) info.LinkTypes = linkTypes;
            }
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(ViewVisibilityConfigurator), caughtEx); }

            return info;
        }

        private static void ConfigureViewInTransaction(Document doc, View view, VisualOverrideRequest request, List<string> applied, List<string> warnings)
        {
            if (request.DetachViewTemplate && view.ViewTemplateId != ElementId.InvalidElementId)
            {
                view.ViewTemplateId = ElementId.InvalidElementId;
                applied.Add("Detached view template");
            }
            else if (request.ViewTemplateId.HasValue || !string.IsNullOrWhiteSpace(request.ViewTemplateName))
            {
                View? tmpl = RevitElementResolvers.ResolveViewTemplate(doc, request.ViewTemplateId, request.ViewTemplateName);
                if (tmpl != null)
                {
                    view.ViewTemplateId = tmpl.Id;
                    applied.Add($"Applied view template '{tmpl.Name}'");
                }
                else
                {
                    warnings.Add($"View template '{request.ViewTemplateName ?? request.ViewTemplateId?.ToString()}' not found.");
                }
            }

            if (request.Scale.HasValue && request.Scale.Value > 0)
                TryApplyViewProp(() => { view.Scale = request.Scale.Value; }, $"scale=1:{request.Scale.Value}", applied, warnings);

            if (!string.IsNullOrWhiteSpace(request.DisplayStyle))
            {
                if (TryParseDisplayStyle(request.DisplayStyle!, out DisplayStyle ds))
                    TryApplyViewProp(() => { view.DisplayStyle = ds; }, $"displayStyle={ds}", applied, warnings);
                else
                    warnings.Add($"Unknown displayStyle '{request.DisplayStyle}'.");
            }

            if (!string.IsNullOrWhiteSpace(request.DetailLevel))
            {
                if (Enum.TryParse(request.DetailLevel!.Trim(), true, out ViewDetailLevel dl))
                    TryApplyViewProp(() => { view.DetailLevel = dl; }, $"detailLevel={dl}", applied, warnings);
                else
                    warnings.Add($"Unknown detailLevel '{request.DetailLevel}'.");
            }

            if (!string.IsNullOrWhiteSpace(request.Discipline))
            {
                if (Enum.TryParse(request.Discipline!.Trim(), true, out ViewDiscipline disc))
                    TryApplyViewProp(() => { view.Discipline = disc; }, $"discipline={disc}", applied, warnings);
                else
                    warnings.Add($"Unknown discipline '{request.Discipline}'.");
            }

            ApplyCategoryVisibility(doc, view, request.HideCategories, hidden: true, applied, warnings);
            ApplyCategoryVisibility(doc, view, request.ShowCategories, hidden: false, applied, warnings);
            ApplyCategoryOverrides(doc, view, request.CategoryOverrides, applied, warnings);
            ApplyLinkVisibility(doc, view, request.HideLinkTypes, request.ShowLinkTypes, applied, warnings);
            ApplyWorksetVisibility(doc, view, request.WorksetVisibility, applied, warnings);
            ApplyViewParameters(view, request.ViewParameters, applied, warnings);
        }

        private static void ApplyCategoryVisibility(Document doc, View view, List<string>? queries, bool hidden, List<string> applied, List<string> warnings)
        {
            if (queries == null) return;
            foreach (string catQuery in queries)
            {
                Category? cat = RevitElementResolvers.ResolveCategory(doc, catQuery);
                if (cat == null) { warnings.Add($"Category '{catQuery}' not found."); continue; }
                if (!view.CanCategoryBeHidden(cat.Id))
                {
                    warnings.Add(hidden
                        ? $"Category '{cat.Name}' cannot be hidden on this view (possibly controlled by View Template)."
                        : $"Category '{cat.Name}' visibility cannot be changed on this view.");
                    continue;
                }
                string label = hidden ? $"hideCategory={cat.Name}" : $"showCategory={cat.Name}";
                TryApplyViewProp(() => { view.SetCategoryHidden(cat.Id, hidden); }, label, applied, warnings);
            }
        }

        private static void ApplyCategoryOverrides(Document doc, View view, List<CategoryOverrideSpec>? overrides, List<string> applied, List<string> warnings)
        {
            if (overrides == null || overrides.Count == 0) return;

            FillPatternElement? solidFill = new FilteredElementCollector(doc)
                .OfClass(typeof(FillPatternElement))
                .Cast<FillPatternElement>()
                .FirstOrDefault(fp => fp.GetFillPattern().IsSolidFill);

            foreach (CategoryOverrideSpec spec in overrides)
            {
                Category? cat = RevitElementResolvers.ResolveCategory(doc, spec.Category);
                if (cat == null) { warnings.Add($"Category '{spec.Category}' not found."); continue; }

                if (spec.Visible.HasValue && view.CanCategoryBeHidden(cat.Id))
                    TryApplyViewProp(() => { view.SetCategoryHidden(cat.Id, !spec.Visible.Value); }, $"categoryVisible({cat.Name})={spec.Visible.Value}", applied, warnings);

                if (spec.Reset)
                {
                    TryApplyViewProp(() => { view.SetCategoryOverrides(cat.Id, new OverrideGraphicSettings()); }, $"resetCategoryOverrides({cat.Name})", applied, warnings);
                    continue;
                }

                bool hasGraphicChange = spec.Color != null || spec.LineColor != null || spec.LineWeight.HasValue || spec.Transparency.HasValue || spec.Halftone.HasValue;
                if (!hasGraphicChange) continue;

                OverrideGraphicSettings ogs = view.GetCategoryOverrides(cat.Id) ?? new OverrideGraphicSettings();
                if (spec.Transparency.HasValue) ogs.SetSurfaceTransparency(Math.Max(0, Math.Min(100, spec.Transparency.Value)));
                if (spec.Halftone.HasValue) ogs.SetHalftone(spec.Halftone.Value);
                if (spec.LineWeight.HasValue)
                {
                    int lw = Math.Max(1, Math.Min(16, spec.LineWeight.Value));
                    ogs.SetProjectionLineWeight(lw);
                    ogs.SetCutLineWeight(lw);
                }
                if (spec.LineColor != null)
                {
                    var lc = new Color(spec.LineColor.R, spec.LineColor.G, spec.LineColor.B);
                    ogs.SetProjectionLineColor(lc);
                    ogs.SetCutLineColor(lc);
                }
                if (spec.Color != null)
                {
                    var c = new Color(spec.Color.R, spec.Color.G, spec.Color.B);
                    if (spec.LineColor == null) { ogs.SetProjectionLineColor(c); ogs.SetCutLineColor(c); }
                    if (solidFill != null)
                    {
                        ogs.SetSurfaceForegroundPatternId(solidFill.Id);
                        ogs.SetSurfaceForegroundPatternColor(c);
                        ogs.SetCutForegroundPatternId(solidFill.Id);
                        ogs.SetCutForegroundPatternColor(c);
                    }
                }

                TryApplyViewProp(() => { view.SetCategoryOverrides(cat.Id, ogs); }, $"overrideCategory({cat.Name})", applied, warnings);
            }
        }

        private static void ApplyLinkVisibility(Document doc, View view, List<string>? hide, List<string>? show, List<string> applied, List<string> warnings)
        {
            if (hide != null && hide.Count > 0)
            {
                List<ElementId> toHide = ResolveLinkTypeIds(doc, hide, warnings).Where(id => doc.GetElement(id)?.CanBeHidden(view) == true).ToList();
                if (toHide.Count > 0) TryApplyViewProp(() => { view.HideElements(toHide); }, $"hideLinkTypes({toHide.Count})", applied, warnings);
            }

            if (show != null && show.Count > 0)
            {
                List<ElementId> toShow = ResolveLinkTypeIds(doc, show, warnings);
                if (toShow.Count > 0) TryApplyViewProp(() => { view.UnhideElements(toShow); }, $"showLinkTypes({toShow.Count})", applied, warnings);
            }
        }

        private static void ApplyWorksetVisibility(Document doc, View view, List<WorksetVisibilitySpec>? specs, List<string> applied, List<string> warnings)
        {
            if (specs == null || specs.Count == 0) return;
            if (!doc.IsWorkshared) { warnings.Add("Document is not workshared; worksetVisibility skipped."); return; }

            var worksets = new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset).ToList();
            foreach (WorksetVisibilitySpec spec in specs)
            {
                Workset? ws = worksets.FirstOrDefault(w => string.Equals(w.Name, spec.WorksetName?.Trim(), StringComparison.OrdinalIgnoreCase))
                              ?? worksets.FirstOrDefault(w => (w.Name?.IndexOf(spec.WorksetName?.Trim() ?? "", StringComparison.OrdinalIgnoreCase) ?? -1) >= 0);
                if (ws == null) { warnings.Add($"Workset '{spec.WorksetName}' not found."); continue; }

                WorksetVisibility vis = (spec.Visibility ?? "Show").Trim().ToLowerInvariant() switch
                {
                    "hide" or "hidden" => WorksetVisibility.Hidden,
                    "useglobalsetting" or "global" => WorksetVisibility.UseGlobalSetting,
                    _ => WorksetVisibility.Visible
                };
                TryApplyViewProp(() => { view.SetWorksetVisibility(ws.Id, vis); }, $"workset({ws.Name})={vis}", applied, warnings);
            }
        }

        private static void ApplyViewParameters(View view, List<ViewParameterSpec>? parameters, List<string> applied, List<string> warnings)
        {
            if (parameters == null || parameters.Count == 0) return;
            foreach (ViewParameterSpec vp in parameters)
            {
                if (string.IsNullOrWhiteSpace(vp.Name)) continue;
                Parameter? param = view.LookupParameter(vp.Name.Trim());
                if (param == null && Enum.TryParse(vp.Name.Trim(), true, out BuiltInParameter bip)) param = view.get_Parameter(bip);
                if (param == null) { warnings.Add($"View parameter '{vp.Name}' not found."); continue; }
                if (param.IsReadOnly) { warnings.Add($"View parameter '{param.Definition?.Name ?? vp.Name}' is read-only (possibly controlled by View Template)."); continue; }

                TryApplyViewProp(() => SetViewParameterValue(param, vp.Value), $"param({param.Definition?.Name ?? vp.Name})", applied, warnings);
            }
        }

        private static void TryApplyViewProp(Action action, string label, List<string> applied, List<string> warnings)
        {
            try { action(); applied.Add(label); }
            catch (Exception ex) { warnings.Add($"{label}: {ex.Message}"); }
        }

        private static string SafeGetEnumString(Func<string> getter)
        {
            try { return getter(); }
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(ViewVisibilityConfigurator), caughtEx); return string.Empty; }
        }

        private static bool TryParseDisplayStyle(string raw, out DisplayStyle result)
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "wireframe": result = DisplayStyle.Wireframe; return true;
                case "hlr": case "hiddenline": case "hidden_line": result = DisplayStyle.HLR; return true;
                case "shading": case "shaded": result = DisplayStyle.Shading; return true;
                case "shadingwithedges": case "shading_with_edges": result = DisplayStyle.ShadingWithEdges; return true;
                case "flatcolors": case "flat_colors": case "consistentcolors": case "consistent_colors": result = DisplayStyle.FlatColors; return true;
                case "realistic": result = DisplayStyle.Realistic; return true;
                case "realisticwithedges": case "realistic_with_edges": result = DisplayStyle.RealisticWithEdges; return true;
                default: return Enum.TryParse(raw.Trim(), true, out result);
            }
        }

        private static List<ElementId> ResolveLinkTypeIds(Document doc, List<string> queries, List<string> warnings)
        {
            var result = new List<ElementId>();
            var allLinkTypes = new FilteredElementCollector(doc).OfClass(typeof(RevitLinkType)).Cast<RevitLinkType>().ToList();

            foreach (string raw in queries)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string q = raw.Trim();

                if (long.TryParse(q, out long numericId) && numericId > 0)
                {
                    Element? el = doc.GetElement(ElementIdExtensions.FromLongId(numericId));
                    if (el is RevitLinkType lt) { result.Add(lt.Id); continue; }
                    if (el is RevitLinkInstance li)
                    {
                        ElementId ltId = li.GetTypeId();
                        if (ltId != null && ltId != ElementId.InvalidElementId) { result.Add(ltId); continue; }
                    }
                }

                RevitLinkType? match = allLinkTypes.FirstOrDefault(lt => string.Equals(lt.Name, q, StringComparison.OrdinalIgnoreCase))
                    ?? allLinkTypes.FirstOrDefault(lt => (lt.Name?.IndexOf(q, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0);

                if (match != null) result.Add(match.Id);
                else warnings.Add($"RevitLinkType '{q}' not found.");
            }

            return result.Distinct().ToList();
        }

        private static void SetViewParameterValue(Parameter param, object? rawVal)
        {
            string strVal = rawVal is JsonElement je
                ? (je.ValueKind == JsonValueKind.String ? je.GetString() ?? "" : je.ToString())
                : (rawVal?.ToString() ?? "");

            switch (param.StorageType)
            {
                case StorageType.String:
                    param.Set(strVal);
                    break;
                case StorageType.Integer:
                    if (bool.TryParse(strVal, out bool bVal)) param.Set(bVal ? 1 : 0);
                    else if (int.TryParse(strVal, NumberStyles.Any, CultureInfo.InvariantCulture, out int iVal)) param.Set(iVal);
                    else throw new ArgumentException($"Cannot parse '{strVal}' as integer/boolean.");
                    break;
                case StorageType.Double:
                    if (!double.TryParse(strVal, NumberStyles.Any, CultureInfo.InvariantCulture, out double dVal))
                        throw new ArgumentException($"Cannot parse '{strVal}' as number.");
                    bool isLength;
#if REVIT_2019 || REVIT_2020 || REVIT_2021
                    isLength = param.Definition?.ParameterType == ParameterType.Length;
#else
                    isLength = param.Definition?.GetDataType() == SpecTypeId.Length;
#endif
                    param.Set(isLength ? dVal / 304.8 : dVal);
                    break;
                case StorageType.ElementId:
                    if (long.TryParse(strVal, out long eid)) param.Set(ElementIdExtensions.FromLongId(eid));
                    else throw new ArgumentException($"Cannot parse '{strVal}' as ElementId.");
                    break;
            }
        }
    }
}
