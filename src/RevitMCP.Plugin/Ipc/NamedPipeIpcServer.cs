using System;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Plugin.Commands;
using RevitMCP.Plugin.Core;
using RevitMCP.Plugin.Ipc.Handlers;
using RevitMCP.Plugin.Logging;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Ipc;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Session;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Ipc
{
    /// <summary>
    /// Asynchronous Named Pipe IPC server managing concurrent connections and request lifecycles,
    /// delegating protocol requests to <see cref="JsonRpcDispatcher"/>.
    /// </summary>
    public class NamedPipeIpcServer : IDisposable
    {
        private sealed class ActiveClientSession
        {
            public long Id { get; }
            public NamedPipeServerStream Stream { get; }
            public CancellationTokenSource Cts { get; }
            public Task? Task { get; set; }

            public ActiveClientSession(long id, NamedPipeServerStream stream, CancellationTokenSource cts)
            {
                Id = id;
                Stream = stream;
                Cts = cts;
            }
        }

        private static readonly JsonSerializerOptions RequestJsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly string _pipeName;
        private readonly JsonRpcDispatcher _rpcDispatcher;
        private readonly ConcurrentDictionary<long, ActiveClientSession> _activeClients = new ConcurrentDictionary<long, ActiveClientSession>();

        private CancellationTokenSource? _cts;
        private Task? _serverTask;
        private NamedPipeServerStream? _listeningStream;
        private long _sessionSeq;
        private int _stopped;

        public NamedPipeIpcServer(
            string pipeName,
            RevitTaskDispatcher dispatcher,
            ActivityEventPublisher? activityPublisher,
            Func<RevitSessionInfo> sessionInfoProvider)
        {
            _pipeName = pipeName ?? throw new ArgumentNullException(nameof(pipeName));

            var context = new IpcContext(dispatcher, activityPublisher, sessionInfoProvider);
            _rpcDispatcher = CreateDefaultDispatcher(context);
        }

        private static JsonRpcDispatcher CreateDefaultDispatcher(IpcContext context)
        {
            var dispatcher = new JsonRpcDispatcher(context.SessionInfoProvider);
            var commandRegistry = PluginCommandRegistry.CreateDefault();

            // Specialized handlers
            dispatcher.Register(new PingIpcHandler(context));
            dispatcher.Register(new GetSessionInfoIpcHandler(context));
            dispatcher.Register(new ScriptingIpcHandler(context, commandRegistry));
            dispatcher.Register(new RevitApiLookupIpcHandler(context));
            dispatcher.Register(new SyncDbIpcHandler(context));
            dispatcher.Register(new ApplyChangesIpcHandler(context));
            dispatcher.Register(new LogActivityIpcHandler(context));

            // Standard command adapters backed by PluginCommandRegistry (single source of truth)
            RegisterCommand(dispatcher, context, commandRegistry, "create_elements", reportActivity: true,
                summaryFactory: r => { var req = (CreateElementsRequest)r; return HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.Action, "create", 0); });
            RegisterCommand(dispatcher, context, commandRegistry, "transform_elements", reportActivity: true,
                summaryFactory: r => { var req = (TransformElementsRequest)r; return HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.Action, "transform", req.ElementIds?.Count ?? 0); },
                preCheck: (_, rpcReq, r) =>
                {
                    var req = (TransformElementsRequest)r;
                    return (req.ElementIds == null || req.ElementIds.Count == 0)
                        ? JsonRpcResponse.CreateError(rpcReq.Id, JsonRpcErrorCodes.InvalidParams, "Missing or empty elementIds for transform_elements.")
                        : null;
                });
            RegisterCommand(dispatcher, context, commandRegistry, "visual_override", reportActivity: true,
                summaryFactory: r => { var req = (VisualOverrideRequest)r; return HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.Action, "visual_override", req.ElementIds?.Count ?? 0); });
            RegisterCommand(dispatcher, context, commandRegistry, "manage_parameters", reportActivity: true,
                summaryFactory: r => { var req = (ManageParametersRequest)r; return HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.Action, "parameters", req.Parameters?.Count ?? 0); });
            RegisterCommand(dispatcher, context, commandRegistry, "manage_project_parameters", reportActivity: true,
                summaryFactory: r => { var req = (ManageProjectParametersRequest)r; return HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.Action, "project_parameters", req.Items?.Count ?? 1); },
                readOnlyOverride: r => { string a = (((ManageProjectParametersRequest)r).Action ?? "inspect_bindings").Trim().ToLowerInvariant(); return a == "inspect_bindings" || a == "inspect_shared_file"; });
            RegisterCommand(dispatcher, context, commandRegistry, "manage_dimensions", reportActivity: true,
                summaryFactory: r => { var req = (ManageDimensionsRequest)r; int n = req.Items?.Count ?? req.AdjustItems?.Count ?? req.Witnesses?.Count ?? req.Adjustments?.Count ?? 0; return HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.Action, "dimensions", n); });
            RegisterCommand(dispatcher, context, commandRegistry, "manage_tags", reportActivity: true,
                summaryFactory: r => { var req = (ManageTagsRequest)r; int n = req.ElementIds?.Count ?? req.TagIds?.Count ?? req.MultiReference?.ElementIds?.Count ?? 0; return HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.Action, "tags", n); });
            RegisterCommand(dispatcher, context, commandRegistry, "manage_annotations", reportActivity: true,
                summaryFactory: r => { var req = (ManageAnnotationsRequest)r; int n = req.ElementIds?.Count ?? req.OuterLoop?.Count ?? 1; return HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.Action, "annotations", n); });
            RegisterCommand(dispatcher, context, commandRegistry, "manage_sheets", reportActivity: true,
                summaryFactory: r => { var req = (ManageSheetsRequest)r; int n = req.ViewportIds?.Count ?? req.ElementIds?.Count ?? 1; return HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.Action, "sheets", n); });
            RegisterCommand(dispatcher, context, commandRegistry, "family_parameters", reportActivity: true,
                summaryFactory: r => { var req = (FamilyParametersRequest)r; return HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.Action, "family parameters", req.Items?.Count ?? 0); });
            RegisterCommand(dispatcher, context, commandRegistry, "manage_family_geometry", reportActivity: true,
                summaryFactory: r => { var req = (ManageFamilyGeometryRequest)r; int n = req.Planes?.Count ?? req.Loops?.Count ?? req.Alignments?.Count ?? req.Associations?.Count ?? req.ElementIds?.Count ?? 1; return HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.Action, "family_geometry", n); });
            RegisterCommand(dispatcher, context, commandRegistry, "manage_selection", reportActivity: false,
                summaryFactory: r => { var req = (ManageSelectionRequest)r; return HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.Action, "manage_selection", req.ElementIds?.Count ?? 0); });
            RegisterCommand(dispatcher, context, commandRegistry, "manage_documents", reportActivity: false,
                summaryFactory: r => { var req = (ManageDocumentsRequest)r; return HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.Action, "manage_documents"); });
            RegisterCommand(dispatcher, context, commandRegistry, "export_model", reportActivity: true,
                summaryFactory: r => { var req = (ExportModelRequest)r; string action = (req.Action ?? "export").Trim().ToLowerInvariant(); string target = string.IsNullOrWhiteSpace(req.Format) ? "model" : req.Format!.ToUpperInvariant(); int n = req.ViewIds?.Count ?? req.SheetNumbers?.Count ?? 1; return HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, $"{action}_{target}", "export", n); },
                readOnlyOverride: r => string.Equals((((ExportModelRequest)r).Action ?? "export").Trim(), "list_setups", StringComparison.OrdinalIgnoreCase));

            // Edit-mode read-only adapters
            RegisterCommand(dispatcher, context, commandRegistry, "inspect_schema", editModeReadOnly: true,
                summaryFactory: r => { var req = (InspectSchemaRequest)r; return HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.Category, "inspect_schema"); });
            RegisterCommand(dispatcher, context, commandRegistry, "query_elements", editModeReadOnly: true,
                summaryFactory: r => { var req = (QueryElementsRequest)r; return HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.Category, "query_elements"); });
            RegisterCommand(dispatcher, context, commandRegistry, "inspect_element_geometry", editModeReadOnly: true,
                summaryFactory: r => { var req = (InspectElementGeometryRequest)r; return HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, null, "inspect_element_geometry", req.ElementId); },
                preCheck: (_, rpcReq, r) => ((InspectElementGeometryRequest)r).ElementId <= 0
                    ? JsonRpcResponse.CreateError(rpcReq.Id, JsonRpcErrorCodes.InvalidParams, "elementId is required and must be greater than 0.")
                    : null);
            RegisterCommand(dispatcher, context, commandRegistry, "check_intersections", editModeReadOnly: true,
                summaryFactory: r => { var req = (CheckIntersectionsRequest)r; return HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, null, "check_intersections", req.TargetElementId ?? 0L); },
                preCheck: (_, rpcReq, r) =>
                {
                    var req = (CheckIntersectionsRequest)r;
                    bool isElementMode = string.IsNullOrEmpty(req.Mode) || string.Equals(req.Mode, "element", StringComparison.OrdinalIgnoreCase);
                    return (isElementMode && !(req.TargetElementId > 0))
                        ? JsonRpcResponse.CreateError(rpcReq.Id, JsonRpcErrorCodes.InvalidParams, "targetElementId is required and must be > 0 for mode 'element'.")
                        : null;
                });
            RegisterCommand(dispatcher, context, commandRegistry, "inspect_family", editModeReadOnly: true,
                summaryFactory: r => { var req = (InspectFamilyRequest)r; return HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, null, "inspect_family"); });
            RegisterCommand(dispatcher, context, commandRegistry, "export_schedule", editModeReadOnly: true,
                summaryFactory: r => { var req = (ExportScheduleRequest)r; return HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.ScheduleName, "export_schedule"); });
            RegisterCommand(dispatcher, context, commandRegistry, "export_view_image", editModeReadOnly: true,
                readOnlyOverride: r => { var req = (ExportViewImageRequest)r; return req.CropUvMm == null && (req.CropElementIds == null || req.CropElementIds.Count == 0); },
                preCheck: (ctx, rpcReq, r) => { var req = (ExportViewImageRequest)r; return PluginCommandIpcAdapter.CheckCropExportUiState(ctx, rpcReq, req.CropUvMm != null || (req.CropElementIds != null && req.CropElementIds.Count > 0)); });
            RegisterCommand(dispatcher, context, commandRegistry, "export_view_dxf", editModeReadOnly: true,
                readOnlyOverride: r => { var req = (ExportViewDxfRequest)r; return req.CropUvMm == null && (req.CropElementIds == null || req.CropElementIds.Count == 0); },
                preCheck: (ctx, rpcReq, r) => { var req = (ExportViewDxfRequest)r; return PluginCommandIpcAdapter.CheckCropExportUiState(ctx, rpcReq, req.CropUvMm != null || (req.CropElementIds != null && req.CropElementIds.Count > 0)); });

            return dispatcher;
        }

        private static void RegisterCommand(
            JsonRpcDispatcher dispatcher,
            IpcContext context,
            PluginCommandRegistry commandRegistry,
            string method,
            bool reportActivity = false,
            bool editModeReadOnly = false,
            Func<object, string>? summaryFactory = null,
            Func<object, bool>? readOnlyOverride = null,
            Func<IpcContext, JsonRpcRequest, object, JsonRpcResponse?>? preCheck = null)
        {
            if (!commandRegistry.TryGetCommand(method, out IPluginCommand? command) || command == null)
            {
                throw new InvalidOperationException($"Command '{method}' is missing from PluginCommandRegistry.");
            }

            IIpcHandler handler = editModeReadOnly
                ? new EditModeReadOnlyPluginCommandIpcAdapter(context, commandRegistry, command, reportActivity, summaryFactory, readOnlyOverride, preCheck)
                : new PluginCommandIpcAdapter(context, commandRegistry, command, reportActivity, summaryFactory, readOnlyOverride, preCheck);
            dispatcher.Register(handler);
        }

        public void Start()
        {
            Interlocked.Exchange(ref _stopped, 0);
            _cts = new CancellationTokenSource();
            _serverTask = Task.Run(() => ServerLoopAsync(_cts.Token));
        }

        public void Stop()
        {
            if (Interlocked.Exchange(ref _stopped, 1) == 1)
            {
                return;
            }

            _cts?.Cancel();

            try
            {
                _listeningStream?.Dispose();
            }
            catch (ObjectDisposedException) { /* already disposed */ }

            try
            {
                // Connect a dummy client to unblock WaitForConnectionAsync if waiting
                using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut);
                client.Connect(200);
            }
            catch (TimeoutException) { /* server loop already exited */ }
            catch (System.IO.IOException) { /* pipe already closed */ }

            foreach (var session in _activeClients.Values.ToArray())
            {
                try { session.Cts.Cancel(); } catch (ObjectDisposedException) { /* already completed */ }
                try { session.Stream.Dispose(); } catch (ObjectDisposedException) { /* already disposed */ }
            }

            try
            {
                _serverTask?.Wait(1000);
            }
            catch (AggregateException) { /* expected cancellation on shutdown */ }

            try
            {
                Task[] clientTasks = _activeClients.Values
                    .Select(s => s.Task)
                    .Where(t => t != null)
                    .Cast<Task>()
                    .ToArray();
                if (clientTasks.Length > 0)
                {
                    Task.WhenAll(clientTasks).Wait(1000);
                }
            }
            catch (AggregateException) { /* expected cancellation on shutdown */ }

            _activeClients.Clear();
            _rpcDispatcher.Dispose();
            _cts?.Dispose();
        }

        private async Task ServerLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                NamedPipeServerStream? serverStream = null;
                bool handedOff = false;
                try
                {
                    serverStream = new NamedPipeServerStream(
                        _pipeName,
                        PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    _listeningStream = serverStream;
                    await serverStream.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                    _listeningStream = null;

                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    long sessionId = Interlocked.Increment(ref _sessionSeq);
                    var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var session = new ActiveClientSession(sessionId, serverStream, sessionCts);
                    _activeClients[sessionId] = session;
                    handedOff = true;

                    session.Task = Task.Run(() => RunClientSessionAsync(session), CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    AuditLogger.LogAction("Server", "IPC Server Loop Error", false, 0, ex.Message);
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        try
                        {
                            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }
                }
                finally
                {
                    _listeningStream = null;
                    if (!handedOff && serverStream != null)
                    {
                        DisposePipeStream(serverStream);
                    }
                }
            }
        }

        private async Task RunClientSessionAsync(ActiveClientSession session)
        {
            try
            {
                await HandleClientSessionAsync(session.Stream, session.Cts.Token).ConfigureAwait(false);
            }
            finally
            {
                _activeClients.TryRemove(session.Id, out _);
                session.Cts.Dispose();
                DisposePipeStream(session.Stream);
            }
        }

        private async Task HandleClientSessionAsync(NamedPipeServerStream pipeStream, CancellationToken cancellationToken)
        {
            var reader = new NdJsonStreamReader(pipeStream, RequestJsonOptions);
            var writer = new NdJsonStreamWriter(pipeStream);
            var activeRequests = new ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);
            var inflightTasks = new ConcurrentDictionary<long, Task>();
            long requestSeq = 0;

            try
            {
                while (!cancellationToken.IsCancellationRequested && pipeStream.IsConnected)
                {
                    string? line = await reader.ReadRawLineAsync(cancellationToken).ConfigureAwait(false);
                    if (line == null)
                    {
                        break; // End of stream or disconnect
                    }

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    JsonRpcRequest? request;
                    try
                    {
                        request = JsonSerializer.Deserialize<JsonRpcRequest>(line, RequestJsonOptions);
                    }
                    catch (Exception ex)
                    {
                        var parseErr = JsonRpcResponse.CreateError(null, JsonRpcErrorCodes.ParseError, $"Invalid JSON-RPC request: {ex.Message}");
                        await writer.WriteMessageAsync(parseErr, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (request == null)
                    {
                        continue;
                    }

                    if (string.Equals(request.Method, "cancel_request", StringComparison.OrdinalIgnoreCase))
                    {
                        string? cancelTargetId = ExtractCancelRequestId(request.Params);
                        bool canceled = false;
                        if (cancelTargetId != null && activeRequests.TryGetValue(cancelTargetId, out var targetCts))
                        {
                            try
                            {
                                targetCts.Cancel();
                                canceled = true;
                            }
                            catch (ObjectDisposedException) { /* request already finished */ }
                        }

                        if (request.Id != null)
                        {
                            var resp = JsonRpcResponse.Success(request.Id, new { canceled, requestId = cancelTargetId });
                            await writer.WriteMessageAsync(resp, cancellationToken).ConfigureAwait(false);
                        }
                        continue;
                    }

                    string? reqKey = NormalizeRequestId(request.Id);
                    var reqCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    if (reqKey != null)
                    {
                        activeRequests[reqKey] = reqCts;
                    }

                    long seq = Interlocked.Increment(ref requestSeq);
                    Task task = Task.Run(async () =>
                    {
                        try
                        {
                            var response = await _rpcDispatcher.DispatchAsync(request, reqCts.Token).ConfigureAwait(false);
                            if (!cancellationToken.IsCancellationRequested && pipeStream.IsConnected && request.Id != null)
                            {
                                await writer.WriteMessageAsync(response, cancellationToken).ConfigureAwait(false);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            if (!cancellationToken.IsCancellationRequested && pipeStream.IsConnected && request.Id != null)
                            {
                                try
                                {
                                    var cancelResp = JsonRpcResponse.CreateError(
                                        request.Id,
                                        JsonRpcErrorCodes.InternalError,
                                        "Request was canceled.");
                                    await writer.WriteMessageAsync(cancelResp, cancellationToken).ConfigureAwait(false);
                                }
                                catch (System.IO.IOException) { /* client disconnected */ }
                                catch (ObjectDisposedException) { /* pipe closed */ }
                            }
                        }
                        catch (Exception ex)
                        {
                            if (!cancellationToken.IsCancellationRequested && pipeStream.IsConnected)
                            {
                                try
                                {
                                    var errResp = JsonRpcResponse.CreateError(request.Id, JsonRpcErrorCodes.InternalError, ex.Message);
                                    await writer.WriteMessageAsync(errResp, cancellationToken).ConfigureAwait(false);
                                }
                                catch (System.IO.IOException) { /* client disconnected */ }
                                catch (ObjectDisposedException) { /* pipe closed */ }
                            }
                        }
                        finally
                        {
                            if (reqKey != null)
                            {
                                activeRequests.TryRemove(reqKey, out _);
                            }
                            reqCts.Dispose();
                            inflightTasks.TryRemove(seq, out _);
                        }
                    }, CancellationToken.None);

                    inflightTasks[seq] = task;
                }
            }
            catch (OperationCanceledException)
            {
                // Server or session shutting down
            }
            catch (ObjectDisposedException)
            {
                // Pipe disposed during shutdown
            }
            catch (Exception ex)
            {
                AuditLogger.LogAction("Server", "IPC Client Session Error", false, 0, ex.Message);
            }
            finally
            {
                foreach (var kvp in activeRequests)
                {
                    try { kvp.Value.Cancel(); } catch (ObjectDisposedException) { /* already completed */ }
                }

                Task[] remaining = inflightTasks.Values.ToArray();
                if (remaining.Length > 0)
                {
                    try
                    {
                        await Task.WhenAny(Task.WhenAll(remaining), Task.Delay(500, CancellationToken.None)).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { /* expected on shutdown */ }
                }
            }
        }

        private static string? NormalizeRequestId(object? id)
        {
            if (id == null) return null;
            return id.ToString();
        }

        private static string? ExtractCancelRequestId(object? parameters)
        {
            if (parameters == null) return null;
            if (parameters is JsonElement je && je.ValueKind == JsonValueKind.Object)
            {
                if (je.TryGetProperty("requestId", out var reqIdProp))
                {
                    return reqIdProp.ValueKind == JsonValueKind.Null ? null : reqIdProp.ToString();
                }
                if (je.TryGetProperty("id", out var idProp))
                {
                    return idProp.ValueKind == JsonValueKind.Null ? null : idProp.ToString();
                }
            }
            return null;
        }

        private static void DisposePipeStream(NamedPipeServerStream stream)
        {
            try
            {
                if (stream.IsConnected)
                {
                    stream.Disconnect();
                }
            }
            catch (System.IO.IOException) { /* client already disconnected */ }
            catch (ObjectDisposedException) { /* already disposed */ }

            try
            {
                stream.Dispose();
            }
            catch (ObjectDisposedException) { /* already disposed */ }
        }

        public void Dispose()
        {
            Stop();
            GC.SuppressFinalize(this);
        }
    }
}
