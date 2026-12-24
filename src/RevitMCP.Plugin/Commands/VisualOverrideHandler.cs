using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Failures;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Commands
{
    public class VisualOverrideHandler
    {
        public VisualOverrideResult Execute(UIApplication app, VisualOverrideRequest request)
            => Execute(app, request, null);

        public VisualOverrideResult Execute(UIApplication app, VisualOverrideRequest request, Document? docOverride)
        {
            if (app == null) throw new ArgumentNullException(nameof(app));
            if (request == null) throw new ArgumentNullException(nameof(request));

            var doc = docOverride ?? app.ActiveUIDocument?.Document;
            if (doc == null)
            {
                return new VisualOverrideResult
                {
                    Success = false,
                    ErrorMessage = "No active document found in Revit."
                };
            }

            // Resolve target view
            View view;
            if (request.ViewId.HasValue && request.ViewId.Value > 0)
            {
                var vElem = doc.GetElement(ElementIdExtensions.FromLongId(request.ViewId.Value));
                if (vElem is View v)
                {
                    view = v;
                }
                else
                {
                    return new VisualOverrideResult
                    {
                        Success = false,
                        ErrorMessage = $"View with ID {request.ViewId.Value} not found or is not a View."
                    };
                }
            }
            else
            {
                view = doc.ActiveView;
                if (view == null)
                {
                    return new VisualOverrideResult
                    {
                        Success = false,
                        ErrorMessage = "No active view found."
                    };
                }
            }

            string action = request.Action?.Trim().ToLowerInvariant() ?? "override_graphics";
            var targetIds = new List<ElementId>();
            if (request.ElementIds != null)
            {
                foreach (var id in request.ElementIds)
                {
                    var elem = doc.GetElement(ElementIdExtensions.FromLongId(id));
                    if (elem != null)
                    {
                        targetIds.Add(elem.Id);
                    }
                }
            }

            var result = new VisualOverrideResult
            {
                Action = action,
                ViewId = view.Id.ToLongId(),
                ViewName = view.Name
            };

            // Read-only view inspection (no transaction required)
            if (action == "inspect_view")
            {
                result.ViewSettings = CollectViewSettings(doc, view);
                result.Success = true;
                return result;
            }

            // Temporary Hide/Isolate does not require transaction
            if (action == "isolate")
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

            if (action == "reset_isolate" || action == "reset_temporary_isolate")
            {
                if (view.IsInTemporaryViewMode(TemporaryViewMode.TemporaryHideIsolate))
                {
                    view.DisableTemporaryViewMode(TemporaryViewMode.TemporaryHideIsolate);
                }
                result.Success = true;
                return result;
            }

            // Other actions modify document view graphics and require transaction
            string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, action, "visual_override");
            using var tx = RevitTransactionHandle.Start(doc, txName);

            try
            {
                switch (action)
                {
                    case "override_graphics":
                    {
                        var ogs = new OverrideGraphicSettings();

                        if (request.Transparency.HasValue)
                        {
                            int trans = Math.Max(0, Math.Min(100, request.Transparency.Value));
                            ogs.SetSurfaceTransparency(trans);
                        }

                        if (request.Halftone.HasValue)
                        {
                            ogs.SetHalftone(request.Halftone.Value);
                        }

                        if (request.Color != null)
                        {
                            var c = new Color(request.Color.R, request.Color.G, request.Color.B);
                            ogs.SetProjectionLineColor(c);
                            ogs.SetCutLineColor(c);

                            // Find a solid fill pattern if possible
                            var fillPatterns = new FilteredElementCollector(doc)
                                .OfClass(typeof(FillPatternElement))
                                .Cast<FillPatternElement>()
                                .FirstOrDefault(fp => fp.GetFillPattern().IsSolidFill);

                            if (fillPatterns != null)
                            {
                                ogs.SetSurfaceForegroundPatternId(fillPatterns.Id);
                                ogs.SetSurfaceForegroundPatternColor(c);
                                ogs.SetCutForegroundPatternId(fillPatterns.Id);
                                ogs.SetCutForegroundPatternColor(c);
                            }
                        }

                        foreach (var id in targetIds)
                        {
                            view.SetElementOverrides(id, ogs);
                        }

                        result.AffectedElementIds = targetIds.Select(x => x.ToLongId()).ToList();
                        break;
                    }

                    case "reset_graphics":
                    {
                        var defaultOgs = new OverrideGraphicSettings();
                        foreach (var id in targetIds)
                        {
                            view.SetElementOverrides(id, defaultOgs);
                        }
                        result.AffectedElementIds = targetIds.Select(x => x.ToLongId()).ToList();
                        break;
                    }

                    case "hide":
                    {
                        var validToHide = targetIds.Where(id =>
                        {
                            var elem = doc.GetElement(id);
                            return elem != null && elem.CanBeHidden(view);
                        }).ToList();

                        if (validToHide.Count > 0)
                        {
                            view.HideElements(validToHide);
                        }
                        result.AffectedElementIds = validToHide.Select(x => x.ToLongId()).ToList();
                        break;
                    }

                    case "unhide":
                    {
                        if (targetIds.Count > 0)
                        {
                            view.UnhideElements(targetIds);
                        }
                        result.AffectedElementIds = targetIds.Select(x => x.ToLongId()).ToList();
                        break;
                    }

                    case "set_rebar_presentation":
                    {
                        var affected = new List<long>();
                        View3D? view3D = view as View3D;

                        foreach (var id in targetIds)
                        {
                            var elem = doc.GetElement(id);
                            if (elem is Rebar rebar)
                            {
                                if (request.SolidIn3D.HasValue && view3D != null)
                                {
                                    // Use reflection to be safe across 2019..2027 where SetSolidInView might be deprecated or removed
                                    try
                                    {
                                        var method = typeof(Rebar).GetMethod("SetSolidInView", new[] { typeof(View3D), typeof(bool) });
                                        method?.Invoke(rebar, new object[] { view3D, request.SolidIn3D.Value });
                                    }
                                    catch { }
                                }

                                if (request.UnobscuredInView.HasValue)
                                {
                                    try
                                    {
                                        rebar.SetUnobscuredInView(view, request.UnobscuredInView.Value);
                                    }
                                    catch { }
                                }

                                affected.Add(rebar.Id.ToLongId());
                            }
                            else if (elem is AreaReinforcement areaRebar)
                            {
                                if (request.SolidIn3D.HasValue && view3D != null)
                                {
                                    try
                                    {
                                        var method = typeof(AreaReinforcement).GetMethod("SetSolidInView", new[] { typeof(View3D), typeof(bool) });
                                        method?.Invoke(areaRebar, new object[] { view3D, request.SolidIn3D.Value });
                                    }
                                    catch { }
                                }

                                if (request.UnobscuredInView.HasValue)
                                {
                                    try
                                    {
                                        areaRebar.SetUnobscuredInView(view, request.UnobscuredInView.Value);
                                    }
                                    catch { }
                                }

                                affected.Add(areaRebar.Id.ToLongId());
                            }
                        }

                        result.AffectedElementIds = affected;
                        break;
                    }

                    case "configure_view":
                    {
                        var applied = new List<string>();
                        var warnings = new List<string>();
                        ConfigureViewInTransaction(doc, view, request, applied, warnings);
                        result.AffectedElementIds = new List<long> { view.Id.ToLongId() };
                        result.ViewSettings = CollectViewSettings(doc, view, applied, warnings);
                        break;
                    }

                    default:
                        tx.RollBack();
                        return new VisualOverrideResult { Success = false, ErrorMessage = $"Unknown action '{action}'." };
                }

                TransactionStatus commitStatus = tx.Commit();
                if (commitStatus != TransactionStatus.Committed)
                {
                    result.AffectedElementIds.Clear();
                    result.Success = false;
                    result.ErrorMessage = RevitTransactionHandle.FormatCommitFailure(commitStatus, null);
                    return result;
                }

                result.Success = true;
                return result;
            }
            catch (Exception ex)
            {
                if (tx.HasStarted() && !tx.HasEnded())
                {
                    tx.RollBack();
                }
                return new VisualOverrideResult { Success = false, ErrorMessage = ex.Message };
            }
        }

        private static ViewSettingsInfo CollectViewSettings(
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

            // Collect hidden categories (capped to keep payload concise)
            try
            {
                var hiddenCats = new List<string>();
                foreach (Category cat in doc.Settings.Categories)
                {
                    if (cat == null) continue;
                    try
                    {
                        if (view.CanCategoryBeHidden(cat.Id) && view.GetCategoryHidden(cat.Id))
                        {
                            hiddenCats.Add(cat.Name);
                        }
                    }
                    catch { }
                }
                if (hiddenCats.Count > 0)
                {
                    hiddenCats.Sort(StringComparer.OrdinalIgnoreCase);
                    info.HiddenCategories = hiddenCats;
                }
            }
            catch { }

            // Collect RevitLinkType visibility (VV -> Revit Links controls link TYPE visibility)
            try
            {
                var linkTypes = new FilteredElementCollector(doc)
                    .OfClass(typeof(RevitLinkType))
                    .Cast<RevitLinkType>()
                    .Select(lt => new LinkTypeVisibilityInfo
                    {
                        TypeId = lt.Id.ToLongId(),
                        Name = lt.Name ?? string.Empty,
                        IsHidden = lt.IsHidden(view)
                    })
                    .OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (linkTypes.Count > 0)
                {
                    info.LinkTypes = linkTypes;
                }
            }
            catch { }

            return info;
        }

        private static void ConfigureViewInTransaction(
            Document doc,
            View view,
            VisualOverrideRequest request,
            List<string> applied,
            List<string> warnings)
        {
            // 1. View template detach/apply
            if (request.DetachViewTemplate && view.ViewTemplateId != ElementId.InvalidElementId)
            {
                view.ViewTemplateId = ElementId.InvalidElementId;
                applied.Add("Detached view template");
            }
            else if (request.ViewTemplateId.HasValue || !string.IsNullOrWhiteSpace(request.ViewTemplateName))
            {
                View? tmpl = ResolveViewTemplate(doc, request.ViewTemplateId, request.ViewTemplateName);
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

            // 2. Scale / DisplayStyle / DetailLevel / Discipline
            if (request.Scale.HasValue && request.Scale.Value > 0)
            {
                TryApplyViewProp(() => { view.Scale = request.Scale.Value; }, $"scale=1:{request.Scale.Value}", applied, warnings);
            }

            if (!string.IsNullOrWhiteSpace(request.DisplayStyle))
            {
                if (TryParseDisplayStyle(request.DisplayStyle!, out DisplayStyle ds))
                {
                    TryApplyViewProp(() => { view.DisplayStyle = ds; }, $"displayStyle={ds}", applied, warnings);
                }
                else
                {
                    warnings.Add($"Unknown displayStyle '{request.DisplayStyle}'.");
                }
            }

            if (!string.IsNullOrWhiteSpace(request.DetailLevel))
            {
                if (Enum.TryParse<ViewDetailLevel>(request.DetailLevel!.Trim(), true, out ViewDetailLevel dl))
                {
                    TryApplyViewProp(() => { view.DetailLevel = dl; }, $"detailLevel={dl}", applied, warnings);
                }
                else
                {
                    warnings.Add($"Unknown detailLevel '{request.DetailLevel}'.");
                }
            }

            if (!string.IsNullOrWhiteSpace(request.Discipline))
            {
                if (Enum.TryParse<ViewDiscipline>(request.Discipline!.Trim(), true, out ViewDiscipline disc))
                {
                    TryApplyViewProp(() => { view.Discipline = disc; }, $"discipline={disc}", applied, warnings);
                }
                else
                {
                    warnings.Add($"Unknown discipline '{request.Discipline}'.");
                }
            }

            // 3. Hide / Show categories (model, annotation, analytical, import)
            if (request.HideCategories != null)
            {
                foreach (string catQuery in request.HideCategories)
                {
                    Category? cat = ResolveCategory(doc, catQuery);
                    if (cat == null)
                    {
                        warnings.Add($"Category '{catQuery}' not found.");
                        continue;
                    }
                    if (!view.CanCategoryBeHidden(cat.Id))
                    {
                        warnings.Add($"Category '{cat.Name}' cannot be hidden on this view (possibly controlled by View Template).");
                        continue;
                    }
                    TryApplyViewProp(() => { view.SetCategoryHidden(cat.Id, true); }, $"hideCategory={cat.Name}", applied, warnings);
                }
            }

            if (request.ShowCategories != null)
            {
                foreach (string catQuery in request.ShowCategories)
                {
                    Category? cat = ResolveCategory(doc, catQuery);
                    if (cat == null)
                    {
                        warnings.Add($"Category '{catQuery}' not found.");
                        continue;
                    }
                    if (!view.CanCategoryBeHidden(cat.Id))
                    {
                        warnings.Add($"Category '{cat.Name}' visibility cannot be changed on this view.");
                        continue;
                    }
                    TryApplyViewProp(() => { view.SetCategoryHidden(cat.Id, false); }, $"showCategory={cat.Name}", applied, warnings);
                }
            }

            // 4. Per-category graphics overrides in VV
            if (request.CategoryOverrides != null && request.CategoryOverrides.Count > 0)
            {
                FillPatternElement? solidFill = new FilteredElementCollector(doc)
                    .OfClass(typeof(FillPatternElement))
                    .Cast<FillPatternElement>()
                    .FirstOrDefault(fp => fp.GetFillPattern().IsSolidFill);

                foreach (CategoryOverrideSpec spec in request.CategoryOverrides)
                {
                    Category? cat = ResolveCategory(doc, spec.Category);
                    if (cat == null)
                    {
                        warnings.Add($"Category '{spec.Category}' not found.");
                        continue;
                    }

                    if (spec.Visible.HasValue && view.CanCategoryBeHidden(cat.Id))
                    {
                        TryApplyViewProp(() => { view.SetCategoryHidden(cat.Id, !spec.Visible.Value); }, $"categoryVisible({cat.Name})={spec.Visible.Value}", applied, warnings);
                    }

                    if (spec.Reset)
                    {
                        TryApplyViewProp(() => { view.SetCategoryOverrides(cat.Id, new OverrideGraphicSettings()); }, $"resetCategoryOverrides({cat.Name})", applied, warnings);
                        continue;
                    }

                    bool hasGraphicChange = spec.Color != null || spec.LineColor != null || spec.LineWeight.HasValue ||
                                            spec.Transparency.HasValue || spec.Halftone.HasValue;
                    if (!hasGraphicChange) continue;

                    OverrideGraphicSettings ogs = view.GetCategoryOverrides(cat.Id) ?? new OverrideGraphicSettings();
                    if (spec.Transparency.HasValue)
                    {
                        ogs.SetSurfaceTransparency(Math.Max(0, Math.Min(100, spec.Transparency.Value)));
                    }
                    if (spec.Halftone.HasValue)
                    {
                        ogs.SetHalftone(spec.Halftone.Value);
                    }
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
                        if (spec.LineColor == null)
                        {
                            ogs.SetProjectionLineColor(c);
                            ogs.SetCutLineColor(c);
                        }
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

            // 5. RevitLinkType visibility in VV -> Revit Links (hides/shows the link TYPE, not instance)
            if (request.HideLinkTypes != null && request.HideLinkTypes.Count > 0)
            {
                List<ElementId> toHide = ResolveLinkTypeIds(doc, request.HideLinkTypes, warnings)
                    .Where(id =>
                    {
                        Element? el = doc.GetElement(id);
                        return el != null && el.CanBeHidden(view);
                    })
                    .ToList();

                if (toHide.Count > 0)
                {
                    TryApplyViewProp(() => { view.HideElements(toHide); }, $"hideLinkTypes({toHide.Count})", applied, warnings);
                }
            }

            if (request.ShowLinkTypes != null && request.ShowLinkTypes.Count > 0)
            {
                List<ElementId> toShow = ResolveLinkTypeIds(doc, request.ShowLinkTypes, warnings);
                if (toShow.Count > 0)
                {
                    TryApplyViewProp(() => { view.UnhideElements(toShow); }, $"showLinkTypes({toShow.Count})", applied, warnings);
                }
            }

            // 6. Workset visibility (workshared models)
            if (request.WorksetVisibility != null && request.WorksetVisibility.Count > 0)
            {
                if (!doc.IsWorkshared)
                {
                    warnings.Add("Document is not workshared; worksetVisibility skipped.");
                }
                else
                {
                    var worksets = new FilteredWorksetCollector(doc)
                        .OfKind(WorksetKind.UserWorkset)
                        .ToList();

                    foreach (WorksetVisibilitySpec spec in request.WorksetVisibility)
                    {
                        Workset? ws = worksets.FirstOrDefault(w => string.Equals(w.Name, spec.WorksetName?.Trim(), StringComparison.OrdinalIgnoreCase))
                                      ?? worksets.FirstOrDefault(w => (w.Name?.IndexOf(spec.WorksetName?.Trim() ?? "", StringComparison.OrdinalIgnoreCase) ?? -1) >= 0);
                        if (ws == null)
                        {
                            warnings.Add($"Workset '{spec.WorksetName}' not found.");
                            continue;
                        }

                        WorksetVisibility vis = (spec.Visibility ?? "Show").Trim().ToLowerInvariant() switch
                        {
                            "hide" or "hidden" => WorksetVisibility.Hidden,
                            "useglobalsetting" or "global" => WorksetVisibility.UseGlobalSetting,
                            _ => WorksetVisibility.Visible
                        };

                        TryApplyViewProp(() => { view.SetWorksetVisibility(ws.Id, vis); }, $"workset({ws.Name})={vis}", applied, warnings);
                    }
                }
            }

            // 7. View parameters (View Properties)
            if (request.ViewParameters != null && request.ViewParameters.Count > 0)
            {
                foreach (ViewParameterSpec vp in request.ViewParameters)
                {
                    if (string.IsNullOrWhiteSpace(vp.Name)) continue;
                    Parameter? param = view.LookupParameter(vp.Name.Trim());
                    if (param == null && Enum.TryParse<BuiltInParameter>(vp.Name.Trim(), true, out BuiltInParameter bip))
                    {
                        param = view.get_Parameter(bip);
                    }

                    if (param == null)
                    {
                        warnings.Add($"View parameter '{vp.Name}' not found.");
                        continue;
                    }
                    if (param.IsReadOnly)
                    {
                        warnings.Add($"View parameter '{param.Definition?.Name ?? vp.Name}' is read-only (possibly controlled by View Template).");
                        continue;
                    }

                    TryApplyViewProp(() => SetViewParameterValue(param, vp.Value), $"param({param.Definition?.Name ?? vp.Name})", applied, warnings);
                }
            }
        }

        private static void TryApplyViewProp(Action action, string label, List<string> applied, List<string> warnings)
        {
            try
            {
                action();
                applied.Add(label);
            }
            catch (Exception ex)
            {
                warnings.Add($"{label}: {ex.Message}");
            }
        }

        private static string SafeGetEnumString(Func<string> getter)
        {
            try { return getter(); }
            catch { return string.Empty; }
        }

        private static bool TryParseDisplayStyle(string raw, out DisplayStyle result)
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "wireframe": result = DisplayStyle.Wireframe; return true;
                case "hlr":
                case "hiddenline":
                case "hidden_line": result = DisplayStyle.HLR; return true;
                case "shading":
                case "shaded": result = DisplayStyle.Shading; return true;
                case "shadingwithedges":
                case "shading_with_edges": result = DisplayStyle.ShadingWithEdges; return true;
                case "flatcolors":
                case "flat_colors":
                case "consistentcolors":
                case "consistent_colors": result = DisplayStyle.FlatColors; return true;
                case "realistic": result = DisplayStyle.Realistic; return true;
                case "realisticwithedges":
                case "realistic_with_edges": result = DisplayStyle.RealisticWithEdges; return true;
                default: return Enum.TryParse(raw.Trim(), true, out result);
            }
        }

        private static readonly Dictionary<string, BuiltInCategory> CommonCategoryAliases = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Levels"] = BuiltInCategory.OST_Levels,
            ["Grids"] = BuiltInCategory.OST_Grids,
            ["SectionBox"] = BuiltInCategory.OST_SectionBox,
            ["Section Boxes"] = BuiltInCategory.OST_SectionBox,
            ["ScopeBoxes"] = BuiltInCategory.OST_VolumeOfInterest,
            ["Scope Boxes"] = BuiltInCategory.OST_VolumeOfInterest,
            ["ReferencePlanes"] = BuiltInCategory.OST_CLines,
            ["Reference Planes"] = BuiltInCategory.OST_CLines,
            ["RvtLinks"] = BuiltInCategory.OST_RvtLinks,
            ["Revit Links"] = BuiltInCategory.OST_RvtLinks,
            ["Walls"] = BuiltInCategory.OST_Walls,
            ["Floors"] = BuiltInCategory.OST_Floors,
            ["Doors"] = BuiltInCategory.OST_Doors,
            ["Windows"] = BuiltInCategory.OST_Windows,
            ["Roofs"] = BuiltInCategory.OST_Roofs,
            ["Ceilings"] = BuiltInCategory.OST_Ceilings,
            ["Columns"] = BuiltInCategory.OST_Columns,
            ["StructuralColumns"] = BuiltInCategory.OST_StructuralColumns,
            ["StructuralFraming"] = BuiltInCategory.OST_StructuralFraming,
            ["StructuralFoundation"] = BuiltInCategory.OST_StructuralFoundation,
            ["Rooms"] = BuiltInCategory.OST_Rooms,
            ["Dimensions"] = BuiltInCategory.OST_Dimensions,
            ["Sections"] = BuiltInCategory.OST_Sections,
            ["Elevations"] = BuiltInCategory.OST_Elev,
            ["Callouts"] = BuiltInCategory.OST_Callouts,
            ["Cameras"] = BuiltInCategory.OST_Cameras
        };

        private static Category? ResolveCategory(Document doc, string? query)
        {
            if (string.IsNullOrWhiteSpace(query)) return null;
            string q = query!.Trim();

            if (Enum.TryParse<BuiltInCategory>(q, true, out BuiltInCategory exactBic))
            {
                try { return Category.GetCategory(doc, exactBic); } catch { }
            }

            if (CommonCategoryAliases.TryGetValue(q, out BuiltInCategory aliasBic))
            {
                try { return Category.GetCategory(doc, aliasBic); } catch { }
            }

            Category? partial = null;
            foreach (Category cat in doc.Settings.Categories)
            {
                if (cat == null) continue;
                if (string.Equals(cat.Name, q, StringComparison.OrdinalIgnoreCase))
                {
                    return cat;
                }
                if (partial == null && (cat.Name?.IndexOf(q, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0)
                {
                    partial = cat;
                }
            }
            return partial;
        }

        private static List<ElementId> ResolveLinkTypeIds(Document doc, List<string> queries, List<string> warnings)
        {
            var result = new List<ElementId>();
            var allLinkTypes = new FilteredElementCollector(doc)
                .OfClass(typeof(RevitLinkType))
                .Cast<RevitLinkType>()
                .ToList();

            foreach (string raw in queries)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string q = raw.Trim();

                if (long.TryParse(q, out long numericId) && numericId > 0)
                {
                    Element? el = doc.GetElement(ElementIdExtensions.FromLongId(numericId));
                    if (el is RevitLinkType lt)
                    {
                        result.Add(lt.Id);
                        continue;
                    }
                    if (el is RevitLinkInstance li)
                    {
                        ElementId ltId = li.GetTypeId();
                        if (ltId != null && ltId != ElementId.InvalidElementId)
                        {
                            result.Add(ltId);
                            continue;
                        }
                    }
                }

                RevitLinkType? match = allLinkTypes.FirstOrDefault(lt => string.Equals(lt.Name, q, StringComparison.OrdinalIgnoreCase))
                    ?? allLinkTypes.FirstOrDefault(lt => (lt.Name?.IndexOf(q, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0);

                if (match != null)
                {
                    result.Add(match.Id);
                }
                else
                {
                    warnings.Add($"RevitLinkType '{q}' not found.");
                }
            }

            return result.Distinct().ToList();
        }

        private static View? ResolveViewTemplate(Document doc, long? templateId, string? templateName)
        {
            if (templateId.HasValue && templateId.Value > 0)
            {
                return doc.GetElement(ElementIdExtensions.FromLongId(templateId.Value)) as View;
            }
            if (string.IsNullOrWhiteSpace(templateName)) return null;

            string q = templateName!.Trim();
            var templates = new FilteredElementCollector(doc)
                .OfClass(typeof(View))
                .Cast<View>()
                .Where(v => v.IsTemplate)
                .ToList();

            return templates.FirstOrDefault(v => string.Equals(v.Name, q, StringComparison.OrdinalIgnoreCase))
                   ?? templates.FirstOrDefault(v => (v.Name?.IndexOf(q, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0);
        }

        private static void SetViewParameterValue(Parameter param, object? rawVal)
        {
            string strVal = rawVal is System.Text.Json.JsonElement je
                ? (je.ValueKind == System.Text.Json.JsonValueKind.String ? je.GetString() ?? "" : je.ToString())
                : (rawVal?.ToString() ?? "");

            switch (param.StorageType)
            {
                case StorageType.String:
                    param.Set(strVal);
                    break;
                case StorageType.Integer:
                    if (bool.TryParse(strVal, out bool bVal))
                    {
                        param.Set(bVal ? 1 : 0);
                    }
                    else if (int.TryParse(strVal, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out int iVal))
                    {
                        param.Set(iVal);
                    }
                    else
                    {
                        throw new ArgumentException($"Cannot parse '{strVal}' as integer/boolean.");
                    }
                    break;
                case StorageType.Double:
                    if (double.TryParse(strVal, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double dVal))
                    {
                        // Convert mm to feet for Length parameters
                        bool isLength = false;
#if REVIT_2019 || REVIT_2020 || REVIT_2021
                        isLength = param.Definition?.ParameterType == ParameterType.Length;
#else
                        isLength = param.Definition?.GetDataType() == SpecTypeId.Length;
#endif
                        param.Set(isLength ? dVal / 304.8 : dVal);
                    }
                    else
                    {
                        throw new ArgumentException($"Cannot parse '{strVal}' as number.");
                    }
                    break;
                case StorageType.ElementId:
                    if (long.TryParse(strVal, out long eid))
                    {
                        param.Set(ElementIdExtensions.FromLongId(eid));
                    }
                    else
                    {
                        throw new ArgumentException($"Cannot parse '{strVal}' as ElementId.");
                    }
                    break;
            }
        }
    }
}
