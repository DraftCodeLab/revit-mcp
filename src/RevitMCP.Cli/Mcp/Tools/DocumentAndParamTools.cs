using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.ModelFiles;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Session;

namespace RevitMCP.Cli.Mcp.Tools
{
    public class ManageParametersTool : RevitProxyToolBase<ManageParametersRequest, ManageParametersResult>
    {
        public override string Name => "manage_parameters";
        public override string Description => "Batch read or write INSTANCE parameters on project elements (walls, floors, beams, columns, family instances, rooms, ...) by name, BuiltInParameter, or GUID, with automatic metric/SI unit conversion (e.g. mm, m, m2, degrees). Operates on elements in the active document, not on family type definitions. To add/update/rename/remove parameters or formulas inside a FAMILY (shared parameters, per-type values, family types), use family_parameters instead.";
        public override object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new
                {
                    type = "string",
                    description = McpToolSchema.ActionSummaryDescription
                },
                transactionName = new
                {
                    type = "string",
                    description = "Short human-readable transaction name in user's language for Revit Undo (e.g. 'Set Parameters', 'Parameter ändern')."
                },
                action = new
                {
                    type = "string",
                    description = "'get' to read parameters, 'set' to modify parameters (default 'get').",
                    @enum = new[] { "get", "set" }
                },
                elementIds = new
                {
                    type = "array",
                    items = new { type = "integer" },
                    description = "Array of element IDs."
                },
                parameters = new
                {
                    type = "array",
                    description = "Array of parameter specs: { name?: string, builtInName?: string, guid?: string, value?: any, unit?: string }.",
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            name = new { type = "string", description = "Parameter name (e.g. 'Mark', 'Comments', 'Base Level')." },
                            builtInName = new { type = "string", description = "BuiltInParameter name (e.g. 'ALL_MODEL_MARK', 'WALL_USER_HEIGHT_PARAM')." },
                            guid = new { type = "string", description = "Shared parameter GUID." },
                            value = new { description = "Value to set (string, number, boolean, elementId)." },
                            unit = new { type = "string", description = "User unit for automatic conversion (e.g. 'mm', 'm', 'm2', 'm3', 'degrees')." }
                        }
                    }
                }
            },
            required = new[] { "actionSummary", "elementIds" }
        };
    }

    public class ManageDocumentsTool : IMcpTool
    {
        public string Name => "manage_documents";
        public string Description =>
            "Manage Revit documents, including creating the first one when no document is open: list, open .rvt/.rfa files, create a new_project or new_family, " +
            "edit_family (open a loadable family from a project in the Family Editor UI via a scratch .rfa copy or in-memory with activate=false), " +
            "activate an already-open document, save, save_as, close, or synchronize with central. " +
            "Use documentTitle to target a non-active document; open with activate=true to bring the opened document to the foreground. " +
            "Before 'open', call inspect_model_file: it checks the saved release (opening an older model is refused unless allowUpgrade=true — upgrading is a last resort requiring explicit user consent) " +
            "and worksharingRole ('non_workshared', 'central', 'local'). " +
            "For a workshared CENTRAL model, pass createLocal=true to create and open a local copy in Revit's configured local files directory (Revit.ini [Directories] ProjectPath), or detachMode ('preserve_worksets'/'discard_worksets') for an isolated detached copy; " +
            "direct opening of a central model is refused by default unless allowDirectCentralOpen=true. " +
            "If the target file — or a local copy / central model sharing the same centralModelPath — is ALREADY open in ANY running Revit instance, 'open' is refused with DOCUMENT_ALREADY_OPEN: switch to that Revit instance and work directly in the open document instead of reopening it. " +
            "In a workshared local copy, 'save' saves only the local file, while 'sync_with_central' pushes changes to central and relinquishes worksets (call 'sync_with_central' only when the user asks).";
        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new
                {
                    type = "string",
                    description = McpToolSchema.ActionSummaryDescription
                },
                action = new
                {
                    type = "string",
                    description = "Action to perform: 'list', 'open', 'new_project', 'new_family', 'edit_family', 'activate', 'save', 'save_as', 'close', 'sync_with_central'.",
                    @enum = new[] { "list", "open", "new_project", "new_family", "edit_family", "activate", "save", "save_as", "close", "sync_with_central" }
                },
                filePath = new
                {
                    type = "string",
                    description = "File path for 'open' or 'save_as'; also a target selector for 'activate' (path of an already-open document)."
                },
                documentTitle = new
                {
                    type = "string",
                    description = "Target an already-open document by title for 'activate', 'save', 'save_as', 'close', 'sync_with_central', or source project for 'edit_family'. Default: the active document."
                },
                familyName = new
                {
                    type = "string",
                    description = "For 'edit_family': loadable family name in the source project (case-insensitive)."
                },
                familyId = new
                {
                    type = "integer",
                    description = "For 'edit_family': optional Family, FamilySymbol, or FamilyInstance element ID in the source project."
                },
                templatePath = new
                {
                    type = "string",
                    description = "Template for 'new_project' (.rte) or 'new_family' (.rft). Optional: new_project uses the Revit default project template (or a metric/imperial blank project), new_family auto-selects a generic template from Application.FamilyTemplatePath."
                },
                savePath = new
                {
                    type = "string",
                    description = "Destination for a document created by 'new_project'/'new_family' or scratch copy of 'edit_family'. Optional: a timestamped file in %LocalAppData%\\RevitMCP\\scratch is used."
                },
                units = new
                {
                    type = "string",
                    description = "Unit system for 'new_project' when no template is available: 'metric' (default) or 'imperial'.",
                    @enum = new[] { "metric", "imperial" }
                },
                save = new
                {
                    type = "boolean",
                    description = "Whether to save changes before closing (for 'close'). Default false."
                },
                comment = new
                {
                    type = "string",
                    description = "Sync comment for 'sync_with_central'."
                },
                showUi = new
                {
                    type = "boolean",
                    description = "Whether to open the document in the Revit UI and activate it (default true). Prefer 'activate' to control activation explicitly."
                },
                activate = new
                {
                    type = "boolean",
                    description = "For 'open', 'new_project'/'new_family', and 'edit_family': bring the document to the foreground in the Revit UI. Default follows showUi (true). When false on 'edit_family', keeps the family open in memory with zero disk writes (use context.UseDocument(doc) in execute_csharp)."
                },
                detachMode = new
                {
                    type = "string",
                    description = "Detach-from-central option for 'open': 'none' (default), 'preserve_worksets' (DetachAndPreserveWorksets), 'discard_worksets' (DetachAndDiscardWorksets). Cannot be combined with createLocal=true.",
                    @enum = new[] { "none", "preserve_worksets", "discard_worksets" }
                },
                createLocal = new
                {
                    type = "boolean",
                    description = "For 'open' on a workshared central model: create a new local copy in Revit's configured local files folder (Revit.ini [Directories] ProjectPath) via WorksharingUtils.CreateNewLocal and open it (default false). Refused with DOCUMENT_ALREADY_OPEN if a local copy or the central model itself is already open in any running Revit instance. Supports both local 'save' and 'sync_with_central'. Cannot be combined with detachMode."
                },
                allowDirectCentralOpen = new
                {
                    type = "boolean",
                    description = "For 'open': allow opening a workshared CENTRAL model directly without createLocal or detachMode (default false -> refuses with CENTRAL_MODEL_REQUIRES_MODE). Set true ONLY when the user explicitly asked to open the central file itself."
                },
                worksets = new
                {
                    description = "Worksets to open for 'open': 'all' (default), 'none', 'editable', or an array of workset names/prefixes."
                },
                audit = new
                {
                    type = "boolean",
                    description = "Whether to run an audit when opening (default false)."
                },
                suppressDialogs = new
                {
                    type = "boolean",
                    description = "Whether to suppress Revit dialogs and warnings during document operations (default true; set false to let Revit show native dialogs)."
                },
                allowUpgrade = new
                {
                    type = "boolean",
                    description = "For 'open': allow opening a model saved in an older Revit, which upgrades the file format irreversibly on save. Last resort only: default false makes the call fail with UPGRADE_REQUIRES_CONFIRMATION. Set true only when the user explicitly asked for the upgrade; never decide this on your own."
                }
            },
            required = new[] { "actionSummary", "action" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<ManageDocumentsRequest>(json, context.JsonOptions) ?? new ManageDocumentsRequest();

            if (string.Equals(req.Action, "open", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(req.FilePath))
            {
                ManageDocumentsResult? alreadyOpenRejection = TryBuildAlreadyOpenRejection(context, req.FilePath!);
                if (alreadyOpenRejection != null)
                {
                    return context.FormatMcpTextResult(
                        idValue,
                        JsonSerializer.Serialize(alreadyOpenRejection, context.JsonOptions),
                        isError: true);
                }
            }

            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            var result = await client.ManageDocumentsAsync(req, cancellationToken).ConfigureAwait(false);
            bool isFamilyContext =
                (result.ActiveDocument?.IsFamilyDocument == true) ||
                (result.CreatedDocument?.IsFamilyDocument == true);
            if (isFamilyContext && string.IsNullOrWhiteSpace(result.Hint))
            {
                result.Hint = "Active document is a Family (.rfa). Call describe_tool(group: \"family\") to inspect inspect_family, family_parameters (incl. copy, lookup tables, flex_test), and manage_family_geometry before writing raw C#.";
            }
            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions), isError: !result.Success);
        }

        internal static ManageDocumentsResult? TryBuildAlreadyOpenRejection(McpToolContext context, string filePath)
        {
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(filePath);
            }
            catch (Exception)
            {
                return null;
            }

            var sessions = context.Router.GetActiveSessions();
            if (sessions.Count == 0)
            {
                return null;
            }

            ModelFileInfo? fileInfo = File.Exists(fullPath)
                ? RevitFileInfoReader.TryRead(fullPath, out _)
                : null;

            RevitSessionInfo? targetSession = context.Router.TryGetTargetSession();
            OpenDocumentMatch? match = OpenDocumentMatcher.FindMatch(sessions, fullPath, fileInfo);
            if (match == null)
            {
                return null;
            }

            bool isSameInstance = targetSession != null && targetSession.ProcessId == match.Session.ProcessId;
            return new ManageDocumentsResult
            {
                Success = false,
                Action = "open",
                ErrorCode = "DOCUMENT_ALREADY_OPEN",
                SavedInVersion = fileInfo?.SavedInVersion,
                SavedInBuild = fileInfo?.Build,
                Message = OpenDocumentMatcher.FormatAlreadyOpenRejectionMessage(match, fullPath, isSameInstance)
            };
        }
    }

    public class ExportScheduleTool : RevitProxyToolBase<ExportScheduleRequest, ExportScheduleResult>
    {
        public override string Name => "export_schedule";
        public override string Description => "Read Revit schedule tables (ViewSchedule) into structured rows and columns (e.g. steel takeoffs, room finishes, door/window schedules, material takeoffs). Action 'list' returns available schedules, action 'get_data' returns table headers and rows.";
        public override object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new
                {
                    type = "string",
                    description = McpToolSchema.ActionSummaryDescription
                },
                action = new
                {
                    type = "string",
                    description = "'list' to view all schedules in the model, or 'get_data' to extract table rows (default 'get_data').",
                    @enum = new[] { "list", "get_data" }
                },
                scheduleName = new
                {
                    type = "string",
                    description = "Name of the schedule to read (fuzzy match supported, e.g. 'Steel Takeoff', 'Door Schedule')."
                },
                scheduleId = new
                {
                    type = "integer",
                    description = "Optional explicit ViewSchedule element ID."
                },
                maxRows = new
                {
                    type = "integer",
                    description = "Maximum number of rows to return (default 500, max 5000)."
                }
            },
            required = new[] { "actionSummary" }
        };
    }
}
