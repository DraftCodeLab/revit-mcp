using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Mcp.Tools;
using RevitMCP.Cli.Routing;
using RevitMCP.Shared;
using RevitMCP.Shared.Knowledge;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Cli.Mcp
{
    public class McpServer : IDisposable
    {
        public static string BuildInstructions(McpToolProfile profile) => McpServerInstructions.Build(profile);

        private readonly IRevitSessionRouter _router;
        private readonly IKnowledgeManager _knowledgeManager;
        private readonly McpJobManager _jobManager;
        private readonly McpToolRegistry _toolRegistry;
        private readonly McpToolContext _toolContext;
        private readonly McpToolProfile _toolProfile;
        private readonly TimeSpan _syncToolThreshold;
        private readonly TimeSpan _progressInterval;
        private readonly SemaphoreSlim _stdoutLock = new(1, 1);
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeRequests = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<long, Task> _inflightTasks = new();
        private long _taskSeq;

        private readonly JsonSerializerOptions _jsonOptions = McpJsonOptions.Compact;

        public McpServer(McpToolProfile toolProfile = McpToolProfile.Code)
            : this(toolProfile, null, null, null, null, null)
        {
        }

        public McpServer(
            McpToolProfile toolProfile,
            McpToolRegistry? toolRegistry,
            IRevitSessionRouter? router = null,
            McpJobManager? jobManager = null,
            TimeSpan? syncToolThreshold = null,
            TimeSpan? progressInterval = null)
        {
            _toolProfile = toolProfile;
            _router = router ?? new RevitSessionRouter();
            _knowledgeManager = new AgentKnowledgeManager();
            _syncToolThreshold = syncToolThreshold ?? McpJobManager.DefaultSyncThreshold;
            _progressInterval = progressInterval ?? TimeSpan.FromSeconds(3);
            _jobManager = jobManager ?? new McpJobManager(_syncToolThreshold);
            _toolRegistry = toolRegistry ?? McpToolRegistry.CreateDefault(_jobManager);
            _toolContext = new McpToolContext(_router, _knowledgeManager, _jsonOptions);
            _toolContext.ScriptStore.TryCleanupIfDue();
            _toolContext.ModelDbStore.TryCleanupIfDue();
            _toolContext.OutputGuard.TryCleanupIfDue();
            _knowledgeManager.TryAutoMaintainIfDue();
        }

        public McpJobManager JobManager => _jobManager;

        public async Task RunAsync(CancellationToken cancellationToken = default)
        {
            var encoding = new System.Text.UTF8Encoding(false);
            using var reader = new StreamReader(Console.OpenStandardInput(), encoding);
            using var writer = new StreamWriter(Console.OpenStandardOutput(), encoding) { AutoFlush = true };
            await RunAsync(reader, writer, cancellationToken).ConfigureAwait(false);
        }

        public async Task RunAsync(TextReader reader, TextWriter writer, CancellationToken cancellationToken = default)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    if (line == null)
                    {
                        break;
                    }

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    JsonNode? jsonNode;
                    try
                    {
                        jsonNode = JsonNode.Parse(line);
                    }
                    catch (Exception ex)
                    {
                        var parseErr = JsonRpcResponse.CreateError(null, JsonRpcErrorCodes.ParseError, ex.Message);
                        await WriteJsonLineAsync(writer, parseErr, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (jsonNode == null) continue;

                    string? method = jsonNode["method"]?.GetValue<string>();
                    JsonNode? idNode = jsonNode["id"];
                    JsonNode? paramsNode = jsonNode["params"];

                    // Notifications have no id
                    if (idNode == null)
                    {
                        if (string.Equals(method, "notifications/cancelled", StringComparison.OrdinalIgnoreCase))
                        {
                            string? cancelId = NormalizeIdKey(paramsNode?["requestId"]);
                            if (cancelId != null && _activeRequests.TryGetValue(cancelId, out var activeCts))
                            {
                                try { activeCts.Cancel(); } catch (ObjectDisposedException) { /* already completed */ }
                            }
                        }
                        continue;
                    }

                    object? idValue = ParseIdValue(idNode);

                    // Keep initialize synchronous so server metadata/instructions precede subsequent calls.
                    if (string.Equals(method, "initialize", StringComparison.Ordinal))
                    {
                        var initResp = await HandleMessageAsync(method, paramsNode, idValue, writer, cancellationToken).ConfigureAwait(false);
                        if (initResp != null)
                        {
                            await WriteJsonLineAsync(writer, initResp, cancellationToken).ConfigureAwait(false);
                        }
                        continue;
                    }

                    string? reqKey = NormalizeIdKey(idNode);
                    var reqCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    if (reqKey != null)
                    {
                        _activeRequests[reqKey] = reqCts;
                    }

                    long seq = Interlocked.Increment(ref _taskSeq);
                    Task inflight = Task.Run(async () =>
                    {
                        try
                        {
                            var response = await HandleMessageAsync(method, paramsNode, idValue, writer, reqCts.Token).ConfigureAwait(false);
                            if (response != null && !reqCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                            {
                                await WriteJsonLineAsync(writer, response, cancellationToken).ConfigureAwait(false);
                            }
                        }
                        catch (OperationCanceledException) when (reqCts.IsCancellationRequested)
                        {
                            // Canceled via notifications/cancelled or server shutdown: do not emit a stale result.
                        }
                        catch (Exception ex)
                        {
                            if (!cancellationToken.IsCancellationRequested)
                            {
                                var errResponse = JsonRpcResponse.CreateError(idValue, JsonRpcErrorCodes.InternalError, ex.Message);
                                try
                                {
                                    await WriteJsonLineAsync(writer, errResponse, cancellationToken).ConfigureAwait(false);
                                }
                                catch (IOException) { /* stdout closed */ }
                                catch (ObjectDisposedException) { /* stdout disposed */ }
                            }
                        }
                        finally
                        {
                            if (reqKey != null)
                            {
                                _activeRequests.TryRemove(reqKey, out _);
                            }
                            reqCts.Dispose();
                            _inflightTasks.TryRemove(seq, out _);
                        }
                    }, CancellationToken.None);

                    _inflightTasks[seq] = inflight;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Normal shutdown
            }
            finally
            {
                foreach (var kvp in _activeRequests)
                {
                    try { kvp.Value.Cancel(); } catch (ObjectDisposedException) { /* already completed */ }
                }

                _jobManager.CancelAll();

                Task[] pending = _inflightTasks.Values.ToArray();
                if (pending.Length > 0)
                {
                    try
                    {
                        await Task.WhenAny(Task.WhenAll(pending), Task.Delay(1000, CancellationToken.None)).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { /* expected on shutdown */ }
                }
            }
        }

        private async Task WriteJsonLineAsync(TextWriter writer, object payload, CancellationToken cancellationToken)
        {
            string respJson = JsonSerializer.Serialize(payload, _jsonOptions);
            await _stdoutLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await writer.WriteLineAsync(respJson).ConfigureAwait(false);
                await writer.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _stdoutLock.Release();
            }
        }

        private async Task<JsonRpcResponse?> HandleMessageAsync(
            string? method,
            JsonNode? parameters,
            object? idValue,
            TextWriter writer,
            CancellationToken cancellationToken)
        {
            switch (method)
            {
                case "initialize":
                    return JsonRpcResponse.Success(idValue, new
                    {
                        protocolVersion = "2024-11-05",
                        capabilities = new
                        {
                            tools = new { },
                            resources = new { }
                        },
                        serverInfo = new
                        {
                            name = "revit-mcp",
                            version = VersionInfo.Current
                        },
                        instructions = BuildInstructions(_toolProfile)
                    });

                case "ping":
                    return JsonRpcResponse.Success(idValue, new { });

                case "tools/list":
                    return JsonRpcResponse.Success(idValue, new
                    {
                        tools = _toolRegistry.GetToolsListSchema(_toolProfile)
                    });

                case "tools/call":
                    return await HandleToolCallAsync(idValue, parameters, writer, cancellationToken).ConfigureAwait(false);

                case "resources/list":
                    return JsonRpcResponse.Success(idValue, new
                    {
                        resources = new[]
                        {
                            new
                            {
                                uri = "revit://sessions",
                                name = "Active Revit Sessions",
                                mimeType = "application/json",
                                description = "Information about running Revit instances with Revit MCP plugin loaded"
                            },
                            new
                            {
                                uri = "revit://knowledge/rules",
                                name = "Revit MCP Knowledge Base & Rules",
                                mimeType = "text/markdown",
                                description = "Aggregated lessons learned, API quirks, and best practices for developing Revit API scripts"
                            }
                        }
                    });

                case "resources/read":
                    return HandleResourceRead(idValue, parameters);

                default:
                    return JsonRpcResponse.CreateError(idValue, JsonRpcErrorCodes.MethodNotFound, $"Method '{method}' not found.");
            }
        }

        private async Task<JsonRpcResponse> HandleToolCallAsync(
            object? idValue,
            JsonNode? parameters,
            TextWriter writer,
            CancellationToken cancellationToken)
        {
            string? toolName = parameters?["name"]?.GetValue<string>();
            var args = parameters?["arguments"];

            if (string.IsNullOrEmpty(toolName))
            {
                return _toolContext.FormatMcpErrorResult(idValue, "Missing tool name.");
            }

            if (!_toolRegistry.TryGetTool(toolName, out var tool) || tool == null)
            {
                return _toolContext.FormatMcpErrorResult(idValue, $"Unknown tool '{toolName}'.");
            }

            if (!McpProcessIdParser.TryParseProcessId(args, out int? requestedPid, out string? pidError))
            {
                return _toolContext.FormatMcpErrorResult(idValue, pidError!);
            }

            object? progressToken = ParseProgressToken(parameters?["_meta"]?["progressToken"]);
            CancellationTokenSource? progressCts = null;
            Task? progressTask = null;
            IDisposable? progressScope = null;

            if (progressToken != null)
            {
                var sw = Stopwatch.StartNew();
                double lastProgress = 0;
                var progressLock = new object();

                Func<double, string?, CancellationToken, Task> reporter = async (progressValue, message, ct) =>
                {
                    double monotonic;
                    lock (progressLock)
                    {
                        monotonic = progressValue > lastProgress ? progressValue : lastProgress + 0.001;
                        lastProgress = monotonic;
                    }

                    var notification = new
                    {
                        jsonrpc = "2.0",
                        method = "notifications/progress",
                        @params = new
                        {
                            progressToken,
                            progress = Math.Round(monotonic, 3),
                            message
                        }
                    };

                    await WriteJsonLineAsync(writer, notification, ct).ConfigureAwait(false);
                };

                progressScope = _toolContext.PushProgressReporter(reporter);
                progressCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                CancellationToken pToken = progressCts.Token;

                if (_progressInterval > TimeSpan.Zero)
                {
                    progressTask = Task.Run(async () =>
                    {
                        try
                        {
                            while (!pToken.IsCancellationRequested)
                            {
                                await Task.Delay(_progressInterval, pToken).ConfigureAwait(false);
                                double elapsed = Math.Round(sw.Elapsed.TotalSeconds, 1);
                                await reporter(elapsed, $"Executing {toolName} ({elapsed:0.#}s elapsed)...", pToken).ConfigureAwait(false);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            // Normal stop when tool finishes or cancels
                        }
                        catch (Exception caughtEx)
                        {
                            RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("McpServer", caughtEx);
                            // Never fail tool execution due to progress notification write failure
                        }
                    }, CancellationToken.None);
                }
            }

            try
            {
                async Task<JsonRpcResponse> ExecuteToolWorkAsync(CancellationToken workCt)
                {
                    // A per-call target overrides the sticky select_revit_instance choice for this call only.
                    using IDisposable toolNameScope = _toolContext.PushToolName(toolName);
                    IDisposable? scope = requestedPid.HasValue ? _router.UseInstance(requestedPid.Value) : null;
                    using (scope)
                    {
                        return await tool.ExecuteAsync(_toolContext, idValue, args, workCt).ConfigureAwait(false);
                    }
                }

                // Job management and out-of-process dialog tools run directly without wrapping in a background job.
                if (tool.BypassJobWrapper)
                {
                    return await ExecuteToolWorkAsync(cancellationToken).ConfigureAwait(false);
                }

                // Resolve target Revit PID for modal-dialog watch during long-running operations
                // (launch_revit watches its own newly-spawned PID internally).
                int? watchPid = null;
                long watchMainHwnd = 0;
                if (!string.Equals(toolName, "launch_revit", StringComparison.OrdinalIgnoreCase))
                {
                    var targetSession = requestedPid.HasValue
                        ? _router.GetActiveSessions().FirstOrDefault(s => s.ProcessId == requestedPid.Value)
                        : _router.TryGetTargetSession();
                    watchPid = requestedPid ?? targetSession?.ProcessId;
                    watchMainHwnd = targetSession?.MainWindowHandle ?? 0;
                }

                return await _jobManager.RunWithThresholdAsync(
                    toolName,
                    idValue,
                    _toolContext,
                    ExecuteToolWorkAsync,
                    cancellationToken,
                    _syncToolThreshold,
                    watchPid,
                    watchMainHwnd).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                string errorMessage = $"Tool '{toolName}' execution failed: {ex.Message}";
                if (ex.Message.IndexOf("modal dialog", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    ex.Message.IndexOf("ModalActive", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    ex.Message.IndexOf("Revit UI is busy", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var session = _router.TryGetTargetSession();
                    int pid = requestedPid ?? session?.ProcessId ?? 0;
                    long mainHwnd = session?.MainWindowHandle ?? 0;
                    if (pid > 0)
                    {
                        errorMessage = ManageDialogsTool.TryAppendOpenDialogsSummary(errorMessage, pid, mainHwnd);
                    }
                }
                return _toolContext.FormatMcpErrorResult(idValue, errorMessage);
            }
            finally
            {
                if (progressCts != null)
                {
                    try { progressCts.Cancel(); } catch (ObjectDisposedException) { /* already completed */ }
                    if (progressTask != null)
                    {
                        try { await progressTask.ConfigureAwait(false); } catch (OperationCanceledException) { /* expected on shutdown */ }
                    }
                    progressCts.Dispose();
                }

                progressScope?.Dispose();
            }
        }

        private static object? ParseIdValue(JsonNode? idNode)
        {
            if (idNode == null) return null;
            if (idNode is JsonValue jv)
            {
                if (jv.TryGetValue<long>(out long l)) return l;
                if (jv.TryGetValue<string>(out string? s)) return s;
                return jv.GetValue<object>();
            }
            return idNode.ToJsonString();
        }

        private static string? NormalizeIdKey(JsonNode? idNode)
        {
            if (idNode == null) return null;
            if (idNode is JsonValue jv)
            {
                if (jv.TryGetValue<string>(out string? s)) return s;
                if (jv.TryGetValue<long>(out long l)) return l.ToString(CultureInfo.InvariantCulture);
                return jv.ToJsonString();
            }
            return idNode.ToJsonString();
        }

        private static object? ParseProgressToken(JsonNode? tokenNode)
        {
            if (tokenNode == null) return null;
            if (tokenNode is JsonValue jv)
            {
                if (jv.TryGetValue<string>(out string? s) && !string.IsNullOrEmpty(s)) return s;
                if (jv.TryGetValue<long>(out long l)) return l;
            }
            return null;
        }

        private JsonRpcResponse HandleResourceRead(object? idValue, JsonNode? parameters)
        {
            string? uri = parameters?["uri"]?.GetValue<string>();
            if (uri == "revit://sessions")
            {
                var sessions = _router.GetActiveSessions();
                string json = JsonSerializer.Serialize(sessions, McpJsonOptions.Indented);
                return JsonRpcResponse.Success(idValue, new
                {
                    contents = new[]
                    {
                        new
                        {
                            uri = "revit://sessions",
                            mimeType = "application/json",
                            text = json
                        }
                    }
                });
            }

            if (uri == "revit://knowledge/rules")
            {
                string markdown = _knowledgeManager.GetAggregatedRules();
                return JsonRpcResponse.Success(idValue, new
                {
                    contents = new[]
                    {
                        new
                        {
                            uri = "revit://knowledge/rules",
                            mimeType = "text/markdown",
                            text = markdown
                        }
                    }
                });
            }

            return JsonRpcResponse.CreateError(idValue, JsonRpcErrorCodes.InvalidParams, $"Resource '{uri}' not found.");
        }

        public void Dispose()
        {
            _stdoutLock.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}
