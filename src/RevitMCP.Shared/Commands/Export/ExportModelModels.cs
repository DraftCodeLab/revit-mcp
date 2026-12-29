using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Shared.Commands
{
    public class ExportModelRequest : IAgentAction
    {
        /// <summary>Action: 'export' (default) or 'list_setups'.</summary>
        public string Action { get; set; } = "export";

        /// <summary>Export format: 'pdf' | 'dwg' | 'dxf' | 'ifc' | 'nwc'.</summary>
        public string? Format { get; set; }

        /// <summary>Absolute destination directory path.</summary>
        public string? OutputDirectory { get; set; }

        /// <summary>Output base file name (without extension; optional).</summary>
        public string? FileName { get; set; }

        /// <summary>Target view/sheet IDs (for pdf/dwg/dxf). For 'ifc'/'nwc', single viewId/viewIds[0] scopes the export.</summary>
        public List<long>? ViewIds { get; set; }

        /// <summary>Target sheet numbers (e.g. ['A-101', '3Д-01']) resolved automatically to sheet ElementIds.</summary>
        public List<string>? SheetNumbers { get; set; }

        /// <summary>Single target view/sheet ID (convenience alias for single-view export).</summary>
        public long? ViewId { get; set; }

        /// <summary>Single target view/sheet name.</summary>
        public string? ViewName { get; set; }

        /// <summary>Saved Revit export setup name (ExportPDFSettings or ExportDWGSettings).</summary>
        public string? SetupName { get; set; }

        // --- PDF options (Revit 2022+) ---
        /// <summary>Combine all exported views/sheets into a single PDF file (default true).</summary>
        public bool? Combine { get; set; }
        /// <summary>'color' | 'grayscale' | 'black_line'.</summary>
        public string? ColorDepth { get; set; }
        /// <summary>DPI quality: 72, 144, 300, 600, 1200, or 2400.</summary>
        public int? ExportQuality { get; set; }
        /// <summary>'fit_to_page' | 'zoom'.</summary>
        public string? ZoomType { get; set; }
        /// <summary>Zoom percentage (when zoomType='zoom').</summary>
        public int? ZoomPercentage { get; set; }
        /// <summary>Paper format (e.g. 'Default', 'ISO_A4', 'ISO_A3', 'ISO_A2', 'ISO_A1', 'ISO_A0').</summary>
        public string? PaperFormat { get; set; }
        public bool? HideCropBoundaries { get; set; }
        public bool? HideScopeBoxes { get; set; }
        public bool? HideReferencePlanes { get; set; }
        public bool? StopOnError { get; set; }

        // --- DWG / DXF options ---
        /// <summary>ACAD version (e.g. 'R2018', 'R2013', 'R2010', 'R2007', 'Default').</summary>
        public string? DwgVersion { get; set; }
        public bool? MergedViews { get; set; }
        public string? ExportOfSolids { get; set; }

        // --- IFC options ---
        /// <summary>'IFC2x3' | 'IFC2x3CV2' | 'IFC4' | 'IFC4RV' | 'IFC4DTV' | 'IFC2x2' | 'IFC2x3FM'.</summary>
        public string? IfcVersion { get; set; }
        public bool? ExportBaseQuantities { get; set; }
        public int? SpaceBoundaryLevel { get; set; }
        public bool? WallAndColumnSplitting { get; set; }
        /// <summary>Extra key/value options passed to IFCExportOptions.AddOption.</summary>
        public Dictionary<string, string>? IfcOptions { get; set; }

        // --- NWC options ---
        /// <summary>'model' or 'view' (default 'model', or 'view' when viewId is supplied).</summary>
        public string? NwcScope { get; set; }
        /// <summary>'shared' or 'internal' (default 'shared').</summary>
        public string? NwcCoordinates { get; set; }
        public bool? ExportLinks { get; set; }
        public bool? ExportRoomGeometry { get; set; }
        public bool? ExportElementIds { get; set; }

        public string? ActionSummary { get; set; }
        public string? AgentName { get; set; }
    }

    public class ExportedFileInfo
    {
        public string Path { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
    }

    public class ExportSetupInfo
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
    }

    public class ExportModelResult : IRevitCommandResult
    {
        public bool Success { get; set; }
        public string Action { get; set; } = string.Empty;
        public string? Format { get; set; }
        public string? OutputDirectory { get; set; }
        public int ExportedViewCount { get; set; }
        public List<ExportedFileInfo>? OutputFiles { get; set; }

        // list_setups fields
        public bool PdfNativeAvailable { get; set; }
        public bool IfcAvailable { get; set; }
        public bool NwcAvailable { get; set; }
        public List<ExportSetupInfo>? PdfSetups { get; set; }
        public List<ExportSetupInfo>? DwgSetups { get; set; }

        public string? Message { get; set; }
        public string? ErrorMessage { get; set; }
        public List<WarningRecord>? Warnings { get; set; }
    }
}
