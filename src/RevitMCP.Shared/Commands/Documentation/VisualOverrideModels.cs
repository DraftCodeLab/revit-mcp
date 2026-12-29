using System.Collections.Generic;

namespace RevitMCP.Shared.Commands
{
    public class ColorRgb
    {
        public byte R { get; set; }
        public byte G { get; set; }
        public byte B { get; set; }

        public ColorRgb() { }
        public ColorRgb(byte r, byte g, byte b)
        {
            R = r;
            G = g;
            B = b;
        }
    }

    public class CategoryOverrideSpec
    {
        /// <summary>Category name (localized or English) or BuiltInCategory (e.g. 'OST_Levels', 'Levels', 'Уровни', 'OST_SectionBox').</summary>
        public string Category { get; set; } = string.Empty;
        public bool? Visible { get; set; }
        public ColorRgb? Color { get; set; }
        public ColorRgb? LineColor { get; set; }
        public int? LineWeight { get; set; }
        public int? Transparency { get; set; }
        public bool? Halftone { get; set; }
        public bool Reset { get; set; }
    }

    public class WorksetVisibilitySpec
    {
        public string WorksetName { get; set; } = string.Empty;
        /// <summary>'Show' | 'Hide' | 'UseGlobalSetting'.</summary>
        public string Visibility { get; set; } = "Show";
    }

    public class ViewParameterSpec
    {
        public string Name { get; set; } = string.Empty;
        public object? Value { get; set; }
    }

    public class LinkTypeVisibilityInfo
    {
        public long TypeId { get; set; }
        public string Name { get; set; } = string.Empty;
        public bool IsHidden { get; set; }
    }

    public class ViewSettingsInfo
    {
        public string ViewType { get; set; } = string.Empty;
        public int Scale { get; set; }
        public string DisplayStyle { get; set; } = string.Empty;
        public string DetailLevel { get; set; } = string.Empty;
        public string Discipline { get; set; } = string.Empty;
        public long? ViewTemplateId { get; set; }
        public string? ViewTemplateName { get; set; }
        public List<string>? HiddenCategories { get; set; }
        public List<LinkTypeVisibilityInfo>? LinkTypes { get; set; }
        public List<string>? AppliedChanges { get; set; }
        public List<string>? Warnings { get; set; }
    }

    public class VisualOverrideRequest : IAgentTransactionAction
    {
        /// <summary>
        /// 'override_graphics' | 'reset_graphics' | 'isolate' | 'hide' | 'unhide' |
        /// 'reset_isolate' | 'set_rebar_presentation' | 'inspect_view' | 'configure_view'.
        /// </summary>
        public string Action { get; set; } = "override_graphics";
        public string? ActionSummary { get; set; }
        public string? AgentName { get; set; }
        public string? TransactionName { get; set; }
        public List<long> ElementIds { get; set; } = new List<long>();
        public long? ViewId { get; set; }
        public int? Transparency { get; set; } // 0..100
        public ColorRgb? Color { get; set; }
        public bool? Halftone { get; set; }
        public bool? SolidIn3D { get; set; }
        public bool? UnobscuredInView { get; set; }

        // --- View-level settings & VV ('configure_view') ---
        public int? Scale { get; set; }
        /// <summary>'Wireframe' | 'HiddenLine' (HLR) | 'Shading' | 'ShadingWithEdges' | 'ConsistentColors' (FlatColors) | 'Realistic'.</summary>
        public string? DisplayStyle { get; set; }
        /// <summary>'Coarse' | 'Medium' | 'Fine'.</summary>
        public string? DetailLevel { get; set; }
        /// <summary>'Architectural' | 'Structural' | 'Mechanical' | 'Electrical' | 'Plumbing' | 'Coordination'.</summary>
        public string? Discipline { get; set; }
        public long? ViewTemplateId { get; set; }
        public string? ViewTemplateName { get; set; }
        public bool DetachViewTemplate { get; set; }
        /// <summary>Model, annotation, analytical, or import categories to hide in VV (localized name, English name, or OST_*).</summary>
        public List<string>? HideCategories { get; set; }
        /// <summary>Categories to show in VV.</summary>
        public List<string>? ShowCategories { get; set; }
        /// <summary>Per-category graphics/visibility overrides in VV.</summary>
        public List<CategoryOverrideSpec>? CategoryOverrides { get; set; }
        /// <summary>RevitLinkType names or IDs to hide in VV -> Revit Links (controls link TYPE visibility, not instance).</summary>
        public List<string>? HideLinkTypes { get; set; }
        /// <summary>RevitLinkType names or IDs to show in VV -> Revit Links (controls link TYPE visibility, not instance).</summary>
        public List<string>? ShowLinkTypes { get; set; }
        /// <summary>Workset visibility overrides on this view (workshared models).</summary>
        public List<WorksetVisibilitySpec>? WorksetVisibility { get; set; }
        /// <summary>View parameters to set (e.g. 'Title on Sheet', 'View Name', custom project browser grouping parameters).</summary>
        public List<ViewParameterSpec>? ViewParameters { get; set; }
    }

    public class VisualOverrideResult : IRevitCommandResult
    {
        public bool Success { get; set; }
        public string Action { get; set; } = "override_graphics";
        public List<long> AffectedElementIds { get; set; } = new List<long>();
        public long ViewId { get; set; }
        public string? ViewName { get; set; }
        public ViewSettingsInfo? ViewSettings { get; set; }
        public string? ErrorMessage { get; set; }
    }
}
