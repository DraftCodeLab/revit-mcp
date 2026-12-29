using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Plugin.Commands;
using RevitMCP.Plugin.Scripting;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Ipc;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Session;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Ipc.Handlers
{
    public class PluginCommandIpcAdapter : IIpcHandler
    {
        private static readonly JsonSerializerOptions ParamsJsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly IpcContext _context;
        private readonly PluginCommandRegistry _commandRegistry;
        private readonly IPluginCommand _command;
        private readonly bool _reportActivity;
        private readonly Func<object, string>? _summaryFactory;
        private readonly Func<object, bool>? _readOnlyOverride;
        private readonly Func<IpcContext, JsonRpcRequest, object, JsonRpcResponse?>? _preCheck;

        public PluginCommandIpcAdapter(
            IpcContext context,
            PluginCommandRegistry commandRegistry,
            IPluginCommand command,
            bool reportActivity = false,
            Func<object, string>? summaryFactory = null,
            Func<object, bool>? readOnlyOverride = null,
            Func<IpcContext, JsonRpcRequest, object, JsonRpcResponse?>? preCheck = null)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _commandRegistry = commandRegistry ?? throw new ArgumentNullException(nameof(commandRegistry));
            _command = command ?? throw new ArgumentNullException(nameof(command));
            _reportActivity = reportActivity;
            _summaryFactory = summaryFactory;
            _readOnlyOverride = readOnlyOverride;
            _preCheck = preCheck;
        }

        public string Method => _command.Method;
        public bool RequiresIdleUi => true;

        public async Task<JsonRpcResponse> HandleAsync(JsonRpcRequest request, CancellationToken cancellationToken)
        {
            if (!TryParseRequest(request, out object parsedRequest, out JsonRpcResponse? parseError))
            {
                return parseError!;
            }

            if (_preCheck != null)
            {
                JsonRpcResponse? preCheckError = _preCheck(_context, request, parsedRequest);
                if (preCheckError != null)
                {
                    return preCheckError;
                }
            }

            string summary = _summaryFactory != null
                ? _summaryFactory(parsedRequest)
                : ResolveDefaultSummary(parsedRequest);

            bool readOnly = _readOnlyOverride != null
                ? _readOnlyOverride(parsedRequest)
                : _command.IsReadOnly;

            if (_reportActivity)
            {
                string agent = parsedRequest is IAgentAction agentAction
                    ? HumanFriendlyNaming.ResolveAgentName(agentAction.AgentName)
                    : HumanFriendlyNaming.ResolveAgentName(null);

                return await IpcRequestHelper.DispatchWithActivityAsync(
                    _context,
                    request.Id,
                    agent,
                    summary,
                    app =>
                    {
                        var scriptCtx = new RevitScriptContext(app, dryRun: false, commandRegistry: _commandRegistry);
                        return _command.Execute(scriptCtx, parsedRequest);
                    },
                    res =>
                    {
                        PluginCommandOutcome outcome = _command.InspectOutcome(res);
                        List<long>? affected = outcome.AffectedElementIds != null
                            ? outcome.AffectedElementIds.ToList()
                            : null;
                        return (outcome.Success, affected, outcome.ErrorMessage);
                    },
                    cancellationToken,
                    readOnly: readOnly).ConfigureAwait(false);
            }

            return await IpcRequestHelper.DispatchSimpleAsync(
                _context,
                request.Id,
                summary,
                app =>
                {
                    var scriptCtx = new RevitScriptContext(app, dryRun: false, commandRegistry: _commandRegistry);
                    return _command.Execute(scriptCtx, parsedRequest);
                },
                cancellationToken,
                readOnly: readOnly).ConfigureAwait(false);
        }

        private string ResolveDefaultSummary(object parsedRequest)
        {
            string? actionSummary = parsedRequest is IAgentAction a ? a.ActionSummary : null;
            return HumanFriendlyNaming.ResolveActivitySummary(actionSummary, null, _command.Method);
        }

        private bool TryParseRequest(JsonRpcRequest request, out object result, out JsonRpcResponse? errorResponse)
        {
            if (request.Params == null)
            {
                result = Activator.CreateInstance(_command.RequestType)!;
                errorResponse = null;
                return true;
            }

            try
            {
                string json = request.Params is JsonElement je
                    ? je.GetRawText()
                    : JsonSerializer.Serialize(request.Params);
                result = JsonSerializer.Deserialize(json, _command.RequestType, ParamsJsonOptions)
                    ?? Activator.CreateInstance(_command.RequestType)!;
                errorResponse = null;
                return true;
            }
            catch (Exception ex)
            {
                result = null!;
                errorResponse = JsonRpcResponse.CreateError(
                    request.Id,
                    JsonRpcErrorCodes.InvalidParams,
                    $"Invalid {Method} parameters: {ex.Message}");
                return false;
            }
        }

        internal static JsonRpcResponse? CheckCropExportUiState(IpcContext context, JsonRpcRequest request, bool wantsCrop)
        {
            if (!wantsCrop) return null;

            var session = context.SessionInfoProvider();
            if (session.UiState == RevitUiStates.InSketchMode || session.UiState == RevitUiStates.ModalActive)
            {
                return JsonRpcResponse.CreateError(
                    request.Id,
                    JsonRpcErrorCodes.RevitUiBusy,
                    "Crop export requires an idle Revit UI (it creates and rolls back a temporary view).",
                    new { hint = "Finish the current edit mode / close the dialog and retry, or export the whole view without cropUvMm/cropElementIds." });
            }

            return null;
        }
    }

    public sealed class EditModeReadOnlyPluginCommandIpcAdapter : PluginCommandIpcAdapter, IEditModeReadOnlyHandler
    {
        public EditModeReadOnlyPluginCommandIpcAdapter(
            IpcContext context,
            PluginCommandRegistry commandRegistry,
            IPluginCommand command,
            bool reportActivity = false,
            Func<object, string>? summaryFactory = null,
            Func<object, bool>? readOnlyOverride = null,
            Func<IpcContext, JsonRpcRequest, object, JsonRpcResponse?>? preCheck = null)
            : base(context, commandRegistry, command, reportActivity, summaryFactory, readOnlyOverride, preCheck)
        {
        }
    }
}
