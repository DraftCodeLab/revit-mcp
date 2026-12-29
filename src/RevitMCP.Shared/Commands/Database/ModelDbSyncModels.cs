using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace RevitMCP.Shared.Commands
{
    public class SyncDbRequest : IAgentAction
    {
        [JsonPropertyName("actionSummary")]
        public string? ActionSummary { get; set; }

        [JsonPropertyName("agentName")]
        public string? AgentName { get; set; }

        [JsonPropertyName("categories")]
        public List<string>? Categories { get; set; }

        [JsonPropertyName("activeViewOnly")]
        public bool ActiveViewOnly { get; set; }

        [JsonPropertyName("includeParams")]
        public bool IncludeParams { get; set; } = true;

        [JsonPropertyName("paramNames")]
        public List<string>? ParamNames { get; set; }

        [JsonPropertyName("includeLinks")]
        public bool IncludeLinks { get; set; }

        [JsonPropertyName("linkNames")]
        public List<string>? LinkNames { get; set; }

        [JsonPropertyName("includeViews")]
        public bool IncludeViews { get; set; }

        [JsonPropertyName("includeGeometry")]
        public bool IncludeGeometry { get; set; }

        [JsonPropertyName("includeRelations")]
        public bool IncludeRelations { get; set; }

        [JsonPropertyName("includeWarnings")]
        public bool IncludeWarnings { get; set; }

        [JsonPropertyName("forceFull")]
        public bool ForceFull { get; set; }

        /// <summary>
        /// Stage 4: freshness metadata read from local model.db by CLI before calling plugin.
        /// Used to skip export ("up_to_date") or perform delta export ("delta").
        /// </summary>
        [JsonPropertyName("knownState")]
        public SyncDbKnownState? KnownState { get; set; }
    }

    public class SyncDbKnownState
    {
        [JsonPropertyName("docKey")]
        public string? DocKey { get; set; }

        [JsonPropertyName("docVersionGuid")]
        public string? DocVersionGuid { get; set; }

        [JsonPropertyName("docNumberOfSaves")]
        public int? DocNumberOfSaves { get; set; }

        [JsonPropertyName("docIsModified")]
        public bool DocIsModified { get; set; }

        [JsonPropertyName("pluginSessionId")]
        public string? PluginSessionId { get; set; }

        [JsonPropertyName("pluginChangeSeq")]
        public long PluginChangeSeq { get; set; }

        [JsonPropertyName("scopeHash")]
        public string? ScopeHash { get; set; }

        [JsonPropertyName("unitsHash")]
        public string? UnitsHash { get; set; }
    }

    public abstract class SyncDbResultBase
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("errorCode")]
        public string? ErrorCode { get; set; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }

        [JsonPropertyName("docKey")]
        public string DocKey { get; set; } = string.Empty;

        [JsonPropertyName("docTitle")]
        public string DocTitle { get; set; } = string.Empty;

        [JsonPropertyName("docPath")]
        public string DocPath { get; set; } = string.Empty;

        [JsonPropertyName("revitVersion")]
        public string RevitVersion { get; set; } = string.Empty;

        [JsonPropertyName("isWorkshared")]
        public bool IsWorkshared { get; set; }

        [JsonPropertyName("worksharingRole")]
        public string WorksharingRole { get; set; } = "non_workshared";

        [JsonPropertyName("activeViewId")]
        public long? ActiveViewId { get; set; }

        [JsonPropertyName("activeViewName")]
        public string? ActiveViewName { get; set; }

        [JsonPropertyName("levelCount")]
        public int LevelCount { get; set; }

        [JsonPropertyName("typeCount")]
        public int TypeCount { get; set; }

        [JsonPropertyName("elementCount")]
        public int ElementCount { get; set; }

        [JsonPropertyName("lookupCount")]
        public int LookupCount { get; set; }

        [JsonPropertyName("paramDefCount")]
        public int ParamDefCount { get; set; }

        [JsonPropertyName("parameterCount")]
        public int ParameterCount { get; set; }

        [JsonPropertyName("linkCount")]
        public int LinkCount { get; set; }

        [JsonPropertyName("viewCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int ViewCount { get; set; }

        [JsonPropertyName("sheetCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int SheetCount { get; set; }

        [JsonPropertyName("viewportCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int ViewportCount { get; set; }

        [JsonPropertyName("scheduleInstanceCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int ScheduleInstanceCount { get; set; }

        [JsonPropertyName("geometryCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int GeometryCount { get; set; }

        [JsonPropertyName("spatialElementCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int SpatialElementCount { get; set; }

        [JsonPropertyName("relationCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int RelationCount { get; set; }

        [JsonPropertyName("warningCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int WarningCount { get; set; }

        [JsonPropertyName("exportDurationMs")]
        public long ExportDurationMs { get; set; }

        [JsonPropertyName("scopeCategories")]
        public List<string>? ScopeCategories { get; set; }

        [JsonPropertyName("activeViewOnly")]
        public bool ActiveViewOnly { get; set; }

        [JsonPropertyName("includeParams")]
        public bool IncludeParams { get; set; }

        [JsonPropertyName("scopeParamNames")]
        public List<string>? ScopeParamNames { get; set; }

        [JsonPropertyName("includeLinks")]
        public bool IncludeLinks { get; set; }

        [JsonPropertyName("scopeLinkNames")]
        public List<string>? ScopeLinkNames { get; set; }

        [JsonPropertyName("includeViews")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IncludeViews { get; set; }

        [JsonPropertyName("includeGeometry")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IncludeGeometry { get; set; }

        [JsonPropertyName("includeRelations")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IncludeRelations { get; set; }

        [JsonPropertyName("includeWarnings")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IncludeWarnings { get; set; }

        [JsonPropertyName("syncMode")]
        public string SyncMode { get; set; } = "full";
    }

    public class SyncDbPluginResult : SyncDbResultBase
    {
        [JsonPropertyName("dumpFilePath")]
        public string DumpFilePath { get; set; } = string.Empty;

        [JsonPropertyName("docVersionGuid")]
        public string? DocVersionGuid { get; set; }

        [JsonPropertyName("docNumberOfSaves")]
        public int? DocNumberOfSaves { get; set; }

        [JsonPropertyName("docIsModified")]
        public bool DocIsModified { get; set; }

        [JsonPropertyName("pluginSessionId")]
        public string? PluginSessionId { get; set; }

        [JsonPropertyName("pluginChangeSeq")]
        public long PluginChangeSeq { get; set; }

        [JsonPropertyName("scopeHash")]
        public string? ScopeHash { get; set; }

        [JsonPropertyName("unitsHash")]
        public string? UnitsHash { get; set; }

        [JsonPropertyName("deletedElementIds")]
        public List<long>? DeletedElementIds { get; set; }
    }

    public class SyncDbResult : SyncDbResultBase
    {
        [JsonPropertyName("dbPath")]
        public string DbPath { get; set; } = string.Empty;

        [JsonPropertyName("dbRevision")]
        public long DbRevision { get; set; }

        [JsonPropertyName("syncedAtUtc")]
        public string SyncedAtUtc { get; set; } = string.Empty;

        [JsonPropertyName("importDurationMs")]
        public long ImportDurationMs { get; set; }

        [JsonPropertyName("totalDurationMs")]
        public long TotalDurationMs { get; set; }

        [JsonPropertyName("deltaUpdatedElements")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int DeltaUpdatedElements { get; set; }

        [JsonPropertyName("deltaDeletedElements")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int DeltaDeletedElements { get; set; }
    }

    /// <summary>
    /// Compact NDJSON line record streamed by the plugin during sync_db.
    /// Kind is:
    ///   "lnk"  - links (RevitLinkInstance)
    ///   "lvl"  - levels
    ///   "lkp"  - lookup_elements (materials, phases, worksets)
    ///   "el"   - elements / types
    ///   "pdef" - param_defs
    ///   "p"    - parameters (if UniqueId is omitted, attaches to the most recently emitted "el")
    ///   "vw"   - Stage 5A views
    ///   "sh"   - Stage 5A sheets
    ///   "vp"   - Stage 5A viewports
    ///   "sci"  - Stage 5A schedule_instances
    ///   "geo"  - Stage 5B geometry (location + bounding box in mm)
    ///   "sp"   - Stage 5B spatial_elements (Room / Space / Area)
    ///   "rel"  - Stage 5C element_relations (host / super_component / group / assembly / room / from_room / to_room)
    /// </summary>
    public class ModelDbDumpRecord
    {
        [JsonPropertyName("k")]
        public string Kind { get; set; } = string.Empty;

        [JsonPropertyName("u")]
        public string? UniqueId { get; set; }

        [JsonPropertyName("eid")]
        public long? ElementId { get; set; }

        // Link reference for levels/elements exported from a RevitLinkInstance (null = host model, link_row_id = 0)
        [JsonPropertyName("lku")]
        public string? LinkUniqueId { get; set; }

        // Link metadata fields (Kind = "lnk")
        [JsonPropertyName("dt")]
        public string? DocTitle { get; set; }

        [JsonPropertyName("dp")]
        public string? DocPath { get; set; }

        [JsonPropertyName("ld")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsLoaded { get; set; }

        // Level / Lookup / ParamDef name
        [JsonPropertyName("n")]
        public string? Name { get; set; }

        [JsonPropertyName("elev")]
        public double? ElevMm { get; set; }

        // Lookup fields
        [JsonPropertyName("lk")]
        public string? LookupKind { get; set; }

        // Element / Type fields
        [JsonPropertyName("t")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsType { get; set; }

        [JsonPropertyName("cat")]
        public string? Category { get; set; }

        [JsonPropertyName("cid")]
        public long? CategoryId { get; set; }

        [JsonPropertyName("fam")]
        public string? FamilyName { get; set; }

        [JsonPropertyName("tn")]
        public string? TypeName { get; set; }

        [JsonPropertyName("tu")]
        public string? TypeUniqueId { get; set; }

        [JsonPropertyName("lu")]
        public string? LevelUniqueId { get; set; }

        [JsonPropertyName("ws")]
        public string? WorksetName { get; set; }

        // ParamDef / Parameter fields
        [JsonPropertyName("pid")]
        public long? ParamId { get; set; }

        [JsonPropertyName("g")]
        public string? Guid { get; set; }

        [JsonPropertyName("bip")]
        public string? BuiltInParam { get; set; }

        [JsonPropertyName("st")]
        public string? StorageType { get; set; }

        [JsonPropertyName("sp")]
        public string? SpecTypeId { get; set; }

        [JsonPropertyName("ut")]
        public string? UnitTypeId { get; set; }

        [JsonPropertyName("us")]
        public string? UnitSymbol { get; set; }

        [JsonPropertyName("vt")]
        public string? ValueText { get; set; }

        [JsonPropertyName("vn")]
        public double? ValueNum { get; set; }

        [JsonPropertyName("ve")]
        public long? ValueElementId { get; set; }

        [JsonPropertyName("ro")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsReadOnly { get; set; }

        // Stage 5A: views / sheets / viewports / schedule_instances
        [JsonPropertyName("vty")]
        public string? ViewType { get; set; }

        [JsonPropertyName("sc")]
        public int? Scale { get; set; }

        [JsonPropertyName("tpl")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsTemplate { get; set; }

        [JsonPropertyName("tplu")]
        public string? TemplateUniqueId { get; set; }

        [JsonPropertyName("disc")]
        public string? Discipline { get; set; }

        [JsonPropertyName("snum")]
        public string? SheetNumber { get; set; }

        [JsonPropertyName("snam")]
        public string? SheetName { get; set; }

        [JsonPropertyName("ph")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsPlaceholder { get; set; }

        [JsonPropertyName("shu")]
        public string? SheetUniqueId { get; set; }

        [JsonPropertyName("vwu")]
        public string? ViewUniqueId { get; set; }

        [JsonPropertyName("dnum")]
        public string? DetailNumber { get; set; }

        [JsonPropertyName("scu")]
        public string? ScheduleUniqueId { get; set; }

        // Stage 5B: geometry & spatial_elements
        [JsonPropertyName("gk")]
        public string? LocKind { get; set; }

        [JsonPropertyName("lx")]
        public double? LocX { get; set; }

        [JsonPropertyName("ly")]
        public double? LocY { get; set; }

        [JsonPropertyName("lz")]
        public double? LocZ { get; set; }

        [JsonPropertyName("ex")]
        public double? EndX { get; set; }

        [JsonPropertyName("ey")]
        public double? EndY { get; set; }

        [JsonPropertyName("ez")]
        public double? EndZ { get; set; }

        [JsonPropertyName("rot")]
        public double? RotationDeg { get; set; }

        [JsonPropertyName("mnx")]
        public double? MinX { get; set; }

        [JsonPropertyName("mny")]
        public double? MinY { get; set; }

        [JsonPropertyName("mnz")]
        public double? MinZ { get; set; }

        [JsonPropertyName("mxx")]
        public double? MaxX { get; set; }

        [JsonPropertyName("mxy")]
        public double? MaxY { get; set; }

        [JsonPropertyName("mxz")]
        public double? MaxZ { get; set; }

        [JsonPropertyName("spk")]
        public string? SpatialKind { get; set; }

        [JsonPropertyName("spn")]
        public string? SpatialNumber { get; set; }

        [JsonPropertyName("area")]
        public double? AreaM2 { get; set; }

        [JsonPropertyName("vol")]
        public double? VolumeM3 { get; set; }

        [JsonPropertyName("pl")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsPlaced { get; set; }

        [JsonPropertyName("enc")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsEnclosed { get; set; }

        // Stage 5C: element_relations
        [JsonPropertyName("hu")]
        public string? HostUniqueId { get; set; }

        [JsonPropertyName("scpu")]
        public string? SuperComponentUniqueId { get; set; }

        [JsonPropertyName("grpu")]
        public string? GroupUniqueId { get; set; }

        [JsonPropertyName("asmu")]
        public string? AssemblyUniqueId { get; set; }

        [JsonPropertyName("rmu")]
        public string? RoomUniqueId { get; set; }

        [JsonPropertyName("frmu")]
        public string? FromRoomUniqueId { get; set; }

        [JsonPropertyName("trmu")]
        public string? ToRoomUniqueId { get; set; }

        // Warnings (doc.GetWarnings())
        [JsonPropertyName("wid")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int WarningId { get; set; }

        [JsonPropertyName("wdef")]
        public string? WarningDefinitionId { get; set; }

        [JsonPropertyName("wsev")]
        public string? WarningSeverity { get; set; }

        [JsonPropertyName("wdesc")]
        public string? WarningDescription { get; set; }

        [JsonPropertyName("wfail")]
        public List<long>? WarningFailingElementIds { get; set; }

        [JsonPropertyName("wadd")]
        public List<long>? WarningAdditionalElementIds { get; set; }

        // Sheet titleblock instance dimensions (Kind = "sh")
        [JsonPropertyName("tbtid")]
        public long? TitleBlockTypeId { get; set; }

        [JsonPropertyName("shw")]
        public double? SheetWidthMm { get; set; }

        [JsonPropertyName("shh")]
        public double? SheetHeightMm { get; set; }

        // Annotation & documentation catalog types (Kind = "at_tag", "at_dim", "at_txt", "at_fr", "at_sym", "at_tb", "at_rev", "at_vft")
        [JsonPropertyName("bic")]
        public string? BuiltInCategoryName { get; set; }

        [JsonPropertyName("act")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsActive { get; set; }

        [JsonPropertyName("sty")]
        public string? StyleType { get; set; }

        [JsonPropertyName("tsz")]
        public double? TextSizeMm { get; set; }

        [JsonPropertyName("fnt")]
        public string? FontName { get; set; }

        [JsonPropertyName("bld")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsBold { get; set; }

        [JsonPropertyName("itl")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsItalic { get; set; }

        [JsonPropertyName("bg")]
        public string? Background { get; set; }

        [JsonPropertyName("msk")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsMasking { get; set; }

        [JsonPropertyName("fgp")]
        public string? FgPatternName { get; set; }

        [JsonPropertyName("fgc")]
        public string? FgColorRgb { get; set; }

        [JsonPropertyName("bgp")]
        public string? BgPatternName { get; set; }

        [JsonPropertyName("bgc")]
        public string? BgColorRgb { get; set; }

        // Revision fields (Kind = "at_rev")
        [JsonPropertyName("rseq")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int RevisionSequence { get; set; }

        [JsonPropertyName("rnum")]
        public string? RevisionNumber { get; set; }

        [JsonPropertyName("rdesc")]
        public string? RevisionDescription { get; set; }

        [JsonPropertyName("rdate")]
        public string? RevisionDate { get; set; }

        [JsonPropertyName("riss")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool RevisionIssued { get; set; }

        [JsonPropertyName("rito")]
        public string? RevisionIssuedTo { get; set; }

        [JsonPropertyName("riby")]
        public string? RevisionIssuedBy { get; set; }

        [JsonPropertyName("rvis")]
        public string? RevisionVisibility { get; set; }

        // ViewFamilyType field (Kind = "at_vft")
        [JsonPropertyName("vfam")]
        public string? ViewFamilyName { get; set; }
    }
}
