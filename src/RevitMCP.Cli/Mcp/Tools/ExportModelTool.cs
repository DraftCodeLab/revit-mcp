using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp.Tools
{
    public class ExportModelTool : IMcpTool
    {
        public string Name => "export_model";
        public string Description =>
            "Unified file export for Revit models, views, and sheets: PDF (native vector on Revit 2022+), DWG, DXF, IFC, and NWC (when Navisworks exporter is installed). " +
            "Actions: 'list_setups' (check available exporters and saved ExportPDFSettings/ExportDWGSettings in the document), " +
            "'export' (export to outputDirectory and return created outputFiles[] with byte sizes). " +
            "Note: keep using export_view_image for PNG/JPEG visual inspection and export_schedule for schedule tables.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new { type = "string", description = McpToolSchema.ActionSummaryDescription },
                agentName = new { type = "string", description = "Optional name of the calling agent." },
                action = new { type = "string", description = "'export' (default) or 'list_setups'.", @enum = new[] { "export", "list_setups" } },
                format = new { type = "string", description = "Export format: 'pdf', 'dwg', 'dxf', 'ifc', or 'nwc'.", @enum = new[] { "pdf", "dwg", "dxf", "ifc", "nwc" } },
                outputDirectory = new { type = "string", description = "Absolute destination directory path (created if missing)." },
                fileName = new { type = "string", description = "Optional base file name without extension." },
                viewIds = new { type = "array", items = new { type = "integer" }, description = "Target view/sheet ElementIds (for pdf/dwg/dxf; first ID scopes ifc/nwc)." },
                sheetNumbers = new { type = "array", items = new { type = "string" }, description = "Target sheet numbers (e.g. ['3Д-01', 'A-101']) resolved automatically." },
                viewId = new { type = "integer", description = "Single target view/sheet ID." },
                viewName = new { type = "string", description = "Single target view/sheet name." },
                setupName = new { type = "string", description = "Saved ExportPDFSettings or ExportDWGSettings name." },
                combine = new { type = "boolean", description = "PDF: combine all views/sheets into one file (default true)." },
                colorDepth = new { type = "string", description = "PDF: 'color', 'grayscale', or 'black_line'.", @enum = new[] { "color", "grayscale", "black_line" } },
                exportQuality = new { type = "integer", description = "PDF DPI: 72, 144, 300, 600, 1200, or 2400." },
                zoomType = new { type = "string", description = "PDF: 'fit_to_page' or 'zoom'.", @enum = new[] { "fit_to_page", "zoom" } },
                zoomPercentage = new { type = "integer", description = "PDF zoom percentage when zoomType='zoom'." },
                paperFormat = new { type = "string", description = "PDF ExportPaperFormat enum name (e.g. 'Default', 'ISO_A4', 'ISO_A3', 'ISO_A2', 'ISO_A1', 'ISO_A0')." },
                hideCropBoundaries = new { type = "boolean", description = "PDF: hide crop boundaries." },
                hideScopeBoxes = new { type = "boolean", description = "PDF: hide scope boxes." },
                hideReferencePlanes = new { type = "boolean", description = "PDF: hide reference planes." },
                stopOnError = new { type = "boolean", description = "PDF: stop on first export error." },
                dwgVersion = new { type = "string", description = "DWG ACADVersion (e.g. 'R2018', 'R2013', 'R2010', 'R2007', 'Default')." },
                mergedViews = new { type = "boolean", description = "DWG: merge views into a single file." },
                exportOfSolids = new { type = "string", description = "DWG SolidGeometry enum name." },
                ifcVersion = new { type = "string", description = "IFCVersion (e.g. 'IFC2x3', 'IFC2x3CV2', 'IFC4', 'IFC4RV', 'IFC4DTV')." },
                exportBaseQuantities = new { type = "boolean", description = "IFC: export base quantities." },
                spaceBoundaryLevel = new { type = "integer", description = "IFC: space boundary level (0, 1, or 2)." },
                wallAndColumnSplitting = new { type = "boolean", description = "IFC: split walls and columns by level." },
                ifcOptions = new { type = "object", description = "IFC: extra key/value pairs passed to IFCExportOptions.AddOption." },
                nwcScope = new { type = "string", description = "NWC: 'model' or 'view'.", @enum = new[] { "model", "view" } },
                nwcCoordinates = new { type = "string", description = "NWC: 'shared' or 'internal'.", @enum = new[] { "shared", "internal" } },
                exportLinks = new { type = "boolean", description = "NWC: export linked models." },
                exportRoomGeometry = new { type = "boolean", description = "NWC: export room geometry." },
                exportElementIds = new { type = "boolean", description = "NWC: export element IDs." }
            },
            required = new[] { "actionSummary" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<ExportModelRequest>(json, context.JsonOptions) ?? new ExportModelRequest();
            var result = await client.ExportModelAsync(req, cancellationToken).ConfigureAwait(false);
            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions), isError: !result.Success);
        }
    }
}
