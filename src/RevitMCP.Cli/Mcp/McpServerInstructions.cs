using System.Linq;
using RevitMCP.Shared;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Cli.Mcp
{
    public static class McpServerInstructions
    {
        private static readonly int ModelToolCount = ScriptToolCatalog.All.Count;
        private static readonly string ModelToolNamesCsv = string.Join(", ", ScriptToolCatalog.All.Select(d => d.ToolName));

        private static readonly string CodeModeLead =
            "CODE MODE ACTIVE: Individual model tools are hidden to save context and eliminate round-trips. " +
            "For reading/searching/auditing the model or bulk parameter/type/delete edits, use the SQLite Model DB tools FIRST (sync_db -> query_sql / stage_sql -> apply_changes) — see the rule below. " +
            "For other model operations (creation, geometry, visual overrides, exports, documents, or narrow API lookups not in model.db), " +
            "ALWAYS prefer the built-in 'Tools' facade inside ONE execute_csharp call over writing raw Revit API " +
            $"(FilteredElementCollector, OverrideGraphicSettings, Parameter.Set, doc.ExportImage, etc.) whenever one of the {ModelToolCount} Tools covers the step — " +
            "Tools.* already handles mm/feet unit conversion, Revit 2019-2027 API differences, and nested transactions without compilation errors. " +
            $"Write raw Revit API ONLY for operations not covered by the {ModelToolCount} Tools. " +
            $"The {ModelToolCount} model tools ONLY: {ModelToolNamesCsv}. " +
            "If parameter names are unclear, call describe_tool(names: [...]) ONCE first instead of guessing raw Revit API or writing reflection scripts. " +
            "Example:\n" +
            "var q = Tools.Call<QueryElementsResult>(\"query_elements\", new { category = \"Walls\", level = \"Level 1\" });\n" +
            "var ids = q.Elements.Select(e => e.Id).ToList();\n" +
            "Tools.CallOrThrow(\"manage_parameters\", new { action = \"set\", elementIds = ids, parameters = new[] { new { builtInName = \"ALL_MODEL_INSTANCE_COMMENTS\", value = \"Done\" } } });\n" +
            "Local/session tools (list_revit_instances, select_revit_instance, inspect_model_file, launch_revit, manage_dialogs, " +
            "sync_db, query_sql, stage_sql, apply_changes, recall_knowledge, record_lesson, knowledge_health, consolidate_knowledge, revit_api_lookup, describe_tool, get_job_status, cancel_job) " +
            "are NOT inside Tools — call them directly as MCP tools.\n";

        private static readonly string FullModeLead =
            "MULTI-STEP BATCHING RULE: For reading/searching/auditing the model or bulk parameter/type/delete edits, use the SQLite Model DB tools FIRST (sync_db -> query_sql / stage_sql -> apply_changes) — see the rule below. " +
            "Whenever a task needs 2+ other model actions (e.g. create -> transform -> visual override -> select/export) or loops over elements, DO NOT call individual model tools one by one. " +
            "Batch the entire chain into ONE execute_csharp call and ALWAYS prefer the built-in 'Tools' facade over writing raw Revit API " +
            $"(FilteredElementCollector, OverrideGraphicSettings, Parameter.Set, doc.ExportImage, etc.) whenever one of the {ModelToolCount} Tools covers a step — " +
            "Tools.* handles mm/feet unit conversion, Revit 2019-2027 API differences, and nested transactions automatically. " +
            $"Write raw Revit API ONLY for operations not covered by the {ModelToolCount} Tools. " +
            $"The {ModelToolCount} model tools ONLY: {ModelToolNamesCsv}. " +
            "Use individual model tools only for isolated single-step requests. " +
            "Local/session tools (list_revit_instances, select_revit_instance, inspect_model_file, launch_revit, manage_dialogs, " +
            "sync_db, query_sql, stage_sql, apply_changes, recall_knowledge, record_lesson, knowledge_health, consolidate_knowledge, revit_api_lookup, describe_tool, get_job_status, cancel_job) " +
            "are NOT inside Tools — call them directly as MCP tools.\n";

        private const string ModelDbInstructions =
            "MODEL READING, AUDIT & BULK EDITS — USE SQLite Model DB FIRST (sync_db + query_sql / stage_sql -> apply_changes): " +
            "0) If your MCP client uses on-demand tool loading, ALWAYS load all four SQLite Model DB tools together (sync_db, query_sql, stage_sql, apply_changes) whenever working with model.db — never fall back to execute_csharp just because stage_sql/apply_changes are not loaded yet. " +
            "1) For searching elements, counting/grouping, checking empty or duplicate parameter values, finding parameter references across the model, or auditing host + linked models, " +
            "ALWAYS use sync_db (narrowed with categories/activeViewOnly/paramNames/includeLinks on large models) + query_sql instead of scanning the model in execute_csharp. " +
            "2) For bulk parameter updates, type changes, or element deletions, use stage_sql -> inspect v_staged_diff via query_sql -> apply_changes (supports onlyEmpty=true, automatic 500-item batching, worksharing OwnedByOtherUser guard, and dryRun=true) " +
            "instead of writing C# parameter loops in execute_csharp. Use owner_unique_id from v_element_params as target_unique_id and filter link_row_id = 0 (linked elements are ReadOnly). " +
            "3) NEVER run unfiltered full-model scans in execute_csharp (e.g. FilteredElementCollector(doc).WhereElementIsNotElementType() iterating el.Parameters across all elements) — " +
            "on large models this hangs or crashes Revit. When you need Revit API metadata not stored in model.db (such as WorksharingUtils.GetWorksharingTooltipInfo, geometry, or view properties), " +
            "restrict execute_csharp strictly to the specific narrow category or exact ElementIds obtained from query_sql.\n";

        private const string ToolsBehaviorNote =
            "Inside execute_csharp, pass inline 'code' for short one-off snippets or 'scriptPath' to run a .cs file from disk. " +
            "Every inline 'code' call is auto-saved to %TEMP%\\RevitMCP\\scripts and its path is returned in 'scriptPath': on error or follow-up edits, edit that file in place and re-run execute_csharp(scriptPath: ...) instead of rewriting the whole script. " +
            "Inside execute_csharp, omit transactionName when calling Tools.* (they manage their own transactions; wrap multiple Tools.* calls in WithTransactionGroup(\"name\", () => { ... }) for a single Undo entry). " +
            "Return an anonymous object directly (return new { ... };) or use System.Text.Json.JsonSerializer.Serialize(...) instead of Newtonsoft.Json/JsonConvert. " +
            "Every Tools call is traced in toolCalls[], Tools.ThrowOnError=true or Tools.CallOrThrow(...) enforces fail-fast behavior, and Tools.ExportViewImage automatically emits MCP image blocks.\n";

        /// <summary>Protocol sent in initialize: the agent learns batching and memory rules.</summary>
        private const string SharedMemoryInstructions =
            "You have long-term memory in Revit MCP. Every execute_csharp response carries a 'knowledge' object: " +
            "'canon' (rules that always apply) and 'lessons' (entries that matched your code or the error text). " +
            "Read them before improvising - they encode failures of this exact API.\n" +
            "When a call fails and 'knowledgeGap' is true, the failure is new to memory: call record_lesson with " +
            "symptoms = the exact exception text, appliesWhen = the scope (category, view, scale, Revit version), " +
            "cause = why it happened, rule = what to do instead.\n" +
            "Record rules for a class of tasks, never one-off project data (element ids, coordinates, GUIDs). " +
            "Similar entries are rejected with 'needs_resolution': then pass mergeInto to update the existing entry, " +
            "or distinctReason explaining why both are needed.\n" +
            "Before a non-trivial task, recall_knowledge with the task text returns the same ranked view on demand; " +
            "set rawSearch=true for an unranked audit search over all lessons (including archived) by substring.\n" +
            "Knowledge maintenance runs automatically in the background (promoting proven rules, archiving stale drafts, merging duplicates). " +
            "If 'knowledge.conflicts' is non-empty, resolve the conflict yourself autonomously during your work " +
            "(inspect both entries with recall_knowledge(rawSearch=true) and merge or update via record_lesson(mergeInto: ...)) without asking the user.\n" +
            "Do not guess the Revit API. Before writing code that uses a type, member or overload you are not certain " +
            "about, call revit_api_lookup with the API name (for example 'Wall.Create'). It reflects the assemblies " +
            "loaded in the running Revit version and returns real signatures, [Obsolete] flags and documented exceptions.\n" +
            "On failure, read the 'diagnosis' object in the execute_csharp result: it names the API member, its documented " +
            "exceptions and targeted hints, and offers a lesson draft. Record the lesson only after the fix succeeds.\n" +
            "To try a change without keeping it, call execute_csharp with dryRun=true: every transaction is rolled back " +
            "and the result reports changes[] plus before/after measurements[] (element count, form volume, path length, " +
            "changed parameter values and formulas).\n" +
            "Pass processId on any tool call to target one Revit process for that call; select_revit_instance remains the " +
            "sticky default when several instances run.\n" +
            "manage_documents can activate an already-open document (action 'activate'), close, save or synchronize a " +
            "specific document by documentTitle, and open with activate=true. Opening a file that is already open in " +
            "ANY running Revit instance (matched by file path, or by central model path for workshared local copies/central models) " +
            "is REFUSED with DOCUMENT_ALREADY_OPEN — never reopen an already-open document in another Revit instance, as a detached copy, " +
            "or as a second local copy; switch to the instance where it is open (processId / select_revit_instance), activate it if needed, " +
            "and work directly in that open document.\n" +
            "Before opening a model, call inspect_model_file with its path: it checks whether the file (or a local copy of its central model) " +
            "is already open in any running Revit (recommendation 'already_open' with exact processId and documentTitle), reports the Revit release the file was " +
            "saved in, worksharing metadata (workshared, worksharingRole: 'non_workshared'/'central'/'local', centralModelPath), " +
            "the installed and running releases, and the recommended step. Open the model in the release it " +
            "was saved in: pass the matching processId to manage_documents action 'open' when that release runs, or " +
            "call launch_revit with that release first when it is installed but not running. If the release is not " +
            "installed, tell the user which release the model needs and which are installed instead of opening it " +
            "elsewhere.\n" +
            "Workshared models: if a workshared LOCAL copy (worksharingRole='local') is ALREADY open in Revit, work, edit, and 'save' directly in that open document — " +
            "NEVER reopen the central model or create another local copy. The ONLY restriction in a local copy is: never call 'sync_with_central' unless the user explicitly asks to synchronize. " +
            "When opening a workshared CENTRAL model that is not yet open as a local copy in any Revit instance, never open it directly unless the user explicitly asked for it " +
            "(manage_documents 'open' refuses direct central open by default with CENTRAL_MODEL_REQUIRES_MODE). " +
            "Instead, pass createLocal=true (saves automatically to Revit's configured local files directory from Revit.ini), or detachMode " +
            "('preserve_worksets'/'discard_worksets') for isolated work. In a local copy, 'save' saves only the local file, whereas 'sync_with_central' pushes changes to central and relinquishes borrowed elements.\n" +
            "Upgrading a model to a newer Revit is a last resort, not a convenience: it rewrites the file format and " +
            "cannot be undone once the model is saved, and it locks out colleagues on the older release. Only upgrade " +
            "when the user explicitly asked for it in this conversation and no matching release can be used. Never " +
            "decide to upgrade on your own initiative, never present the old file as unchanged if it was upgraded, and " +
            "never set allowUpgrade=true without the user's explicit consent - manage_documents 'open' refuses the " +
            "upgrade by default for exactly this reason. A model saved in a newer release than the running Revit cannot " +
            "be opened at all; report the required release instead of improvising.\n" +
            "Revit can run with zero documents open. manage_documents action 'list' then says so: create a document with " +
            "'new_project' or 'new_family' (saved to %LocalAppData%\\RevitMCP\\scratch unless savePath is given), or open a " +
            "file with 'open'. Most model tools need a document. Inside execute_csharp you can also create one with " +
            "App.Application.NewProjectDocument(...) or NewFamilyDocument(...) and then call context.UseDocument(doc) " +
            "before WithTransaction.\n" +
            "If a tool's parameters are unclear, call describe_tool with name or names to get its exact schema.\n" +
            "STRICT DOCUMENTATION SAFETY RULE: When tagging, dimensioning, or composing views/sheets, NEVER edit loaded .rfa tag/annotation families (Revit API cannot edit Tag Labels anyway) and NEVER invent or overwrite model element parameter values just to make tags or schedules non-empty, unless the user explicitly asked to edit those parameters or families. If a tag displays '?' or blank text, switch to another suitable loaded tagTypeId from SQL table tag_types or report the blank parameter to the user.\n" +
            "Document lifecycle calls (open, close, save, sync) belong in manage_documents, never inside an open " +
            "transaction or transaction group: Revit forbids them there. Creating a document is allowed in manage_documents " +
            "and, without an open transaction, in execute_csharp.\n" +
            "Long pauses are normal in Revit: opening, creating, saving, upgrading, or synchronizing large projects " +
            "(or heavy scripts/regeneration) can keep the UI thread busy without firing Idling for up to ~10 minutes. " +
            "Do not assume Revit is frozen or dead just because uiState is 'Busy'/'Processing' or lastIdlingUtc is " +
            "several minutes old — poll ping or list_revit_instances patiently instead of retrying aggressively or " +
            "restarting Revit. If a tool call returns status 'running' with a jobId, wait with get_job_status " +
            "(do not cancel it unless the user asked).\n" +
            "When Revit reports uiState='ModalActive', Revit UI is blocked by a modal dialog, or a tool/launch_revit/get_job_status " +
            "returns status='modal_blocked' with dialogs/activeDialogs, call manage_dialogs with action='inspect' or action='click' " +
            "(runs out-of-process, works while ExternalEvent is blocked). Safe informational dialogs (e.g. Coordination Review or " +
            "single OK/Close notices) can be dismissed with manage_dialogs action='click', then resume with get_job_status(jobId) " +
            "or list_revit_instances. For any button flagged isDangerous=true (Delete, Save, Overwrite, Upgrade, etc.), show the " +
            "dialog text to the user and ask for explicit consent before passing confirmDangerous=true.";

        public static string Build(McpToolProfile profile)
        {
            string lead = profile == McpToolProfile.Code ? CodeModeLead : FullModeLead;
            return lead + ModelDbInstructions + ToolsBehaviorNote + SharedMemoryInstructions;
        }
    }
}
