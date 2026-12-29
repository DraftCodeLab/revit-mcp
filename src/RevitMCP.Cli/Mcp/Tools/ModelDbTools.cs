using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp.Tools
{
    internal static class ModelDbToolJson
    {
        public static readonly JsonSerializerOptions CompactOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false
        };
    }

    public class SyncDbTool : IMcpTool
    {
        public string Name => "sync_db";
        public string Description =>
            "Export the active Revit document (and optionally loaded RevitLinkInstance files) into a local SQLite read-model (core tables: meta, links, levels, elements, param_defs, parameters, lookup_elements; annotation/documentation catalogs always included: tag_types, dimension_types, text_note_types, filled_region_types, annotation_symbol_types, title_block_types, revisions, view_family_types; optional extensions: views, sheets, viewports, schedule_instances, geometry, spatial_elements, element_relations, warnings, warning_elements; views: v_types, v_element_params, v_sheet_views, v_warnings). TIP for large models: pass categories + paramNames (or includeParams=false for structure overview) for fast syncs. If an external script (e.g. Python sqlite3) reads the returned dbPath directly, open it read-only (file:<dbPath>?mode=ro) to avoid locking subsequent sync_db calls.";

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
                categories = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "Optional list of category names or BuiltInCategory names (e.g. ['Walls', 'OST_StructuralColumns']). Strongly recommended on large models."
                },
                activeViewOnly = new
                {
                    type = "boolean",
                    description = "If true, export only elements visible in the active view and the types they reference (default false)."
                },
                includeParams = new
                {
                    type = "boolean",
                    description = "If true, export param_defs and element/type parameters (default true). Set false for fast structure-only snapshots."
                },
                paramNames = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "Optional list of parameter names or wildcard patterns (e.g. ['ADSK_*', 'Марка', '*Объем*']) to restrict parameter export for faster syncs."
                },
                includeLinks = new
                {
                    type = "boolean",
                    description = "If true, also export loaded RevitLinkInstance documents (link_row_id > 0, strictly ReadOnly; default false)."
                },
                linkNames = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "Optional list of linked RVT file names or wildcard patterns (e.g. ['АР_Корпус1.rvt', '*АР*']). Implicitly enables includeLinks."
                },
                includeViews = new
                {
                    type = "boolean",
                    description = "If true, export Stage 5A documentation tables (views, sheets, viewports, schedule_instances + v_sheet_views) along with their elements/parameters (default false)."
                },
                includeGeometry = new
                {
                    type = "boolean",
                    description = "If true, export Stage 5B spatial metadata: geometry (location + BoundingBox in mm, Internal Origin) and spatial_elements (Room/Space/Area status, area_m2, volume_m3) — useful for level assignment by Z and zone/grid grouping (default false)."
                },
                includeRelations = new
                {
                    type = "boolean",
                    description = "If true, export Stage 5C element_relations (host_row_id, super_component_row_id, group_row_id, assembly_row_id, room_row_id, from_room_row_id, to_room_row_id; default false)."
                },
                includeWarnings = new
                {
                    type = "boolean",
                    description = "If true, export model warnings from Document.GetWarnings() into warnings(warning_id, definition_id, severity, description, element_count), warning_elements(warning_id, element_id, element_row_id, role), and v_warnings (default false)."
                },
                forceFull = new
                {
                    type = "boolean",
                    description = "If true, recreate the SQLite database file from scratch (default false)."
                }
            },
            required = new[] { "actionSummary" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<SyncDbRequest>(json, ModelDbToolJson.CompactOptions) ?? new SyncDbRequest();

            if (!req.ForceFull)
            {
                req.KnownState = context.ModelDbStore.TryReadKnownState();
            }

            SyncDbPluginResult pluginResult = await client.SyncDbAsync(req, cancellationToken).ConfigureAwait(false);
            SyncDbResult result = context.ModelDbStore.ImportDump(pluginResult, forceFull: req.ForceFull);

            return context.FormatMcpTextResult(
                idValue,
                JsonSerializer.Serialize(result, ModelDbToolJson.CompactOptions),
                isError: !result.Success);
        }
    }

    public class QuerySqlTool : IMcpTool
    {
        public string Name => "query_sql";
        public bool RequiresRevitInstance => false;
        public string Description =>
            "Run a ReadOnly SQL query (SELECT / WITH / PRAGMA table_info(<table>)) against the local SQLite model snapshot (and attached staging.db if present). Key schemas: elements(row_id, link_row_id, unique_id, element_id, is_type, category, category_id, family_name, type_name, type_row_id, level_row_id, workset_name), param_defs(param_id, name, guid, built_in_param, storage_type, unit_symbol), parameters(element_row_id, param_id, value_text, value_num, value_element_id, is_readonly), levels(row_id, link_row_id, unique_id, element_id, name, elev_mm), links, lookup_elements(unique_id, element_id, kind, name), meta; annotation/documentation catalogs (always synced): tag_types(type_id, family_name, type_name, category, built_in_category, is_active), dimension_types(type_id, family_name, type_name, style_type), text_note_types(type_id, type_name, text_size_mm, font_name, is_bold, is_italic, background), filled_region_types(type_id, type_name, is_masking, fg_pattern_name, fg_color_rgb, bg_pattern_name, bg_color_rgb), annotation_symbol_types(type_id, family_name, type_name, category, built_in_category, is_active), title_block_types(type_id, family_name, type_name, is_active), revisions(revision_id, sequence_number, revision_number, description, revision_date, issued, issued_to, issued_by, visibility), view_family_types(type_id, family_name, type_name, view_family); optional extensions: views(element_row_id, name, view_type, scale, level_row_id, is_template, template_row_id), sheets(element_row_id, sheet_number, sheet_name, is_placeholder, title_block_type_id, width_mm, height_mm), viewports(element_row_id, sheet_row_id, view_row_id, detail_number), schedule_instances, geometry, spatial_elements, element_relations, warnings, warning_elements; views: v_types, v_element_params, v_sheet_views, v_warnings, v_staged_diff; staging: staging.staged_param_updates, staging.staged_type_changes, staging.staged_deletes.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                sql = new
                {
                    type = "string",
                    description = "Read-only SQL query (SELECT / WITH / PRAGMA table_info(<table>)). Tables: meta, links, levels, elements, param_defs, lookup_elements, parameters, views, sheets, viewports, schedule_instances, geometry, spatial_elements, element_relations, warnings, warning_elements, staging.staged_*; views: v_types, v_element_params, v_sheet_views, v_warnings, v_staged_diff."
                },
                limit = new
                {
                    type = "integer",
                    description = "Maximum number of rows to return (default 200, max 1000)."
                },
                docKey = new
                {
                    type = "string",
                    description = "Optional document key returned by sync_db. Omit to query the most recently synced document."
                }
            },
            required = new[] { "sql" }
        };

        public Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<QuerySqlRequest>(json, ModelDbToolJson.CompactOptions) ?? new QuerySqlRequest();

            QuerySqlResult result = context.ModelDbStore.QuerySql(req);

            return Task.FromResult(context.FormatMcpTextResult(
                idValue,
                JsonSerializer.Serialize(result, ModelDbToolJson.CompactOptions),
                isError: !result.Success));
        }
    }

    public class StageSqlTool : IMcpTool
    {
        public string Name => "stage_sql";
        public bool RequiresRevitInstance => false;
        public string Description =>
            "Stage parameter updates, type changes, or element deletions into local staging.db (tables: staged_param_updates, staged_type_changes, staged_deletes) while reading from model.db attached as read-only 'model'. Inspect diff via query_sql on v_staged_diff before calling apply_changes.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                sql = new
                {
                    type = "string",
                    description = "One or more SQL DML statements (INSERT/UPDATE/DELETE) targeting staged_param_updates, staged_type_changes, or staged_deletes. Read model snapshot via 'model.*' (e.g. INSERT OR REPLACE INTO staged_param_updates (target_unique_id, param_id, new_value_text) SELECT owner_unique_id, param_id, 'Val' FROM model.v_element_params WHERE link_row_id = 0 AND ...)."
                },
                docKey = new
                {
                    type = "string",
                    description = "Optional document key returned by sync_db. Omit to target the most recently synced document."
                }
            },
            required = new[] { "sql" }
        };

        public Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<StageSqlRequest>(json, ModelDbToolJson.CompactOptions) ?? new StageSqlRequest();

            StageSqlResult result = context.ModelDbStore.StageSql(req);

            return Task.FromResult(context.FormatMcpTextResult(
                idValue,
                JsonSerializer.Serialize(result, ModelDbToolJson.CompactOptions),
                isError: !result.Success));
        }
    }

    public class ApplyChangesTool : IMcpTool
    {
        public const int MaxTypeChangesPerBatch = 25;
        public const int MaxDeletesPerBatch = 100;
        public const int MaxParamUpdatesPerBatch = 500;
        public const int MaxWarningElementIds = 15;

        public string Name => "apply_changes";
        public string Description =>
            "Apply pending changes from staging.db to the active Revit document (order: staged_type_changes -> staged_param_updates -> staged_deletes). Automatically splits large best_effort queues into safe batches (25 type changes / 500 param updates / 100 deletes per batch) with incremental staging.db & model.db commits and live Revit activity reporting.";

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
                transactionName = new
                {
                    type = "string",
                    description = "Name of the Revit TransactionGroup (visible as one Undo step per batch in Revit)."
                },
                errorPolicy = new
                {
                    type = "string",
                    @enum = new[] { "best_effort", "atomic" },
                    description = "'best_effort' (default: split large queues into safe batches, apply valid rows, record failures/skips) or 'atomic' (single TransactionGroup; roll back all on any real error)."
                },
                dryRun = new
                {
                    type = "boolean",
                    description = "If true, execute all checks and writes inside a single TransactionGroup then RollBack without modifying Revit or staging.db statuses (default false)."
                },
                chunkSize = new
                {
                    type = "integer",
                    description = "Number of parameter changes per transaction chunk / batch (default 500)."
                },
                onlyEmpty = new
                {
                    type = "boolean",
                    description = "If true, only fill empty parameters and skip already-filled ones (default false)."
                },
                clearApplied = new
                {
                    type = "boolean",
                    description = "If true, remove applied rows from staging.db after commit; failed and skipped rows are always kept for inspection (default true)."
                },
                docKey = new
                {
                    type = "string",
                    description = "Optional document key returned by sync_db. Omit to target the most recently synced document."
                }
            },
            required = new[] { "actionSummary", "transactionName" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<ApplyChangesRequest>(json, ModelDbToolJson.CompactOptions) ?? new ApplyChangesRequest();
            ApplyChangesResult result = await RevitMCP.Cli.Database.StagedChangesApplier.ApplyAsync(
                context.ModelDbStore,
                context.Router.GetClientAsync,
                req,
                cancellationToken).ConfigureAwait(false);

            return context.FormatMcpTextResult(
                idValue,
                JsonSerializer.Serialize(result, ModelDbToolJson.CompactOptions),
                isError: !result.Success);
        }

        public static List<ApplyChangesPluginRequest> BuildBatches(ApplyChangesPluginRequest full)
            => RevitMCP.Cli.Database.StagedChangesApplier.BuildBatches(full);

        public static List<ApplyChangeWarning> CompactWarnings(List<ApplyChangeWarning> rawWarnings, int maxIdsPerWarning)
            => RevitMCP.Cli.Database.StagedChangesApplier.CompactWarnings(rawWarnings, maxIdsPerWarning);
    }
}
