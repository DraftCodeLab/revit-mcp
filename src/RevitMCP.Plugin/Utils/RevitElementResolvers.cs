using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitMCP.Shared.Diagnostics;

namespace RevitMCP.Plugin.Utils
{
    internal static class RevitElementResolvers
    {
        public static View? ResolveView(Document doc, long? viewId, out string? error)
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

        public static View? ResolveViewTemplate(Document doc, long? templateId, string? templateName)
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

        public static Category? ResolveCategory(Document doc, string? query)
        {
            if (string.IsNullOrWhiteSpace(query)) return null;
            string q = query!.Trim();

            if (Enum.TryParse<BuiltInCategory>(q, true, out BuiltInCategory exactBic))
            {
                try { return Category.GetCategory(doc, exactBic); } catch (Exception caughtEx) { ExceptionTrace.Log(nameof(RevitElementResolvers), caughtEx); }
            }

            if (CommonCategoryAliases.TryGetValue(q, out BuiltInCategory aliasBic))
            {
                try { return Category.GetCategory(doc, aliasBic); } catch (Exception caughtEx) { ExceptionTrace.Log(nameof(RevitElementResolvers), caughtEx); }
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
    }
}
