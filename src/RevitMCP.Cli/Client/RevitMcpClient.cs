using System;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Introspection;
using RevitMCP.Shared.Ipc;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Cli.Client
{
    public class RevitMcpClient : IDisposable
    {
        private static readonly JsonSerializerOptions ResponseJsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly string _pipeName;
        private readonly SemaphoreSlim _connectLock = new(1, 1);
        private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonRpcResponse>> _pendingRequests = new(StringComparer.Ordinal);

        private NamedPipeClientStream? _pipeClient;
        private NdJsonStreamReader? _reader;
        private NdJsonStreamWriter? _writer;
        private CancellationTokenSource? _receiveCts;
        private Task? _receiveTask;
        private long _requestId;
        private bool _disposed;

        public RevitMcpClient(string pipeName)
        {
            _pipeName = pipeName ?? throw new ArgumentNullException(nameof(pipeName));
        }

        public bool IsConnected =>
            !_disposed &&
            _pipeClient is { IsConnected: true } &&
            _writer != null &&
            _reader != null &&
            _receiveTask is { IsCompleted: false };

        public async Task ConnectAsync(int timeoutMs = 3000, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (IsConnected)
            {
                return;
            }

            await _connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (IsConnected)
                {
                    return;
                }

                ResetConnectionLocked();

                var pipeClient = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    await pipeClient.ConnectAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception caughtEx)
                {
                    RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpClient", caughtEx);
                    pipeClient.Dispose();
                    throw;
                }

                var reader = new NdJsonStreamReader(pipeClient, ResponseJsonOptions);
                var writer = new NdJsonStreamWriter(pipeClient);
                var receiveCts = new CancellationTokenSource();

                _pipeClient = pipeClient;
                _reader = reader;
                _writer = writer;
                _receiveCts = receiveCts;
                _receiveTask = Task.Run(() => ReceiveLoopAsync(receiveCts.Token, reader, pipeClient), CancellationToken.None);
            }
            finally
            {
                _connectLock.Release();
            }
        }

        public async Task<JsonRpcResponse> SendRequestAsync(string method, object? parameters, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();

            if (!IsConnected)
            {
                await ConnectAsync(3000, cancellationToken).ConfigureAwait(false);
            }

            long id = Interlocked.Increment(ref _requestId);
            string idKey = id.ToString();
            var request = new JsonRpcRequest
            {
                Id = id,
                Method = method,
                Params = parameters
            };

            var tcs = new TaskCompletionSource<JsonRpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingRequests[idKey] = tcs;

            var writer = _writer;
            var pipe = _pipeClient;
            if (writer == null || pipe == null || !pipe.IsConnected)
            {
                _pendingRequests.TryRemove(idKey, out _);
                await ConnectAsync(3000, cancellationToken).ConfigureAwait(false);
                writer = _writer ?? throw new InvalidOperationException("Failed to initialize IPC writer.");
                pipe = _pipeClient ?? throw new InvalidOperationException("Failed to initialize IPC pipe.");
                _pendingRequests[idKey] = tcs;
            }

            using CancellationTokenRegistration cancelReg = cancellationToken.Register(() =>
            {
                if (_pendingRequests.TryRemove(idKey, out var removed))
                {
                    removed.TrySetCanceled(cancellationToken);
                }

                _ = TrySendCancelRequestAsync(writer, pipe, idKey);
            });

            try
            {
                await writer.WriteMessageAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _pendingRequests.TryRemove(idKey, out _);
                throw;
            }
            catch (Exception ex)
            {
                _pendingRequests.TryRemove(idKey, out _);
                ResetIfSamePipe(pipe);
                throw new InvalidOperationException($"Failed to send IPC request '{method}': {ex.Message}", ex);
            }

            return await tcs.Task.ConfigureAwait(false);
        }

        private async Task ReceiveLoopAsync(CancellationToken ct, NdJsonStreamReader reader, NamedPipeClientStream pipe)
        {
            Exception? disconnectError = null;
            try
            {
                while (!ct.IsCancellationRequested && pipe.IsConnected)
                {
                    string? line = await reader.ReadRawLineAsync(ct).ConfigureAwait(false);
                    if (line == null)
                    {
                        disconnectError = new InvalidOperationException("Disconnected from Revit plugin.");
                        break;
                    }

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    JsonRpcResponse? response;
                    try
                    {
                        response = JsonSerializer.Deserialize<JsonRpcResponse>(line, ResponseJsonOptions);
                    }
                    catch (Exception caughtEx)
                    {
                        RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpClient", caughtEx);
                        continue;
                    }

                    if (response == null)
                    {
                        continue;
                    }

                    string? key = response.Id?.ToString();
                    if (key != null && _pendingRequests.TryRemove(key, out var tcs))
                    {
                        tcs.TrySetResult(response);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                disconnectError = new OperationCanceledException("Revit MCP client connection closed.");
            }
            catch (Exception ex)
            {
                disconnectError = new InvalidOperationException($"Disconnected from Revit plugin: {ex.Message}", ex);
            }
            finally
            {
                FailAllPending(disconnectError ?? new InvalidOperationException("Disconnected from Revit plugin."));
                ResetIfSamePipe(pipe);
            }
        }

        private void FailAllPending(Exception error)
        {
            foreach (var kvp in _pendingRequests)
            {
                if (_pendingRequests.TryRemove(kvp.Key, out var tcs))
                {
                    tcs.TrySetException(error);
                }
            }
        }

        private static async Task TrySendCancelRequestAsync(NdJsonStreamWriter writer, NamedPipeClientStream pipe, string requestId)
        {
            try
            {
                if (!pipe.IsConnected)
                {
                    return;
                }

                var cancelRequest = new JsonRpcRequest
                {
                    Id = null,
                    Method = "cancel_request",
                    Params = new { requestId }
                };

                await writer.WriteMessageAsync(cancelRequest, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpClient", caughtEx);
                // Best-effort cancellation notification; never fail caller on transport error.
            }
        }

        private void ResetIfSamePipe(NamedPipeClientStream pipe)
        {
            if (!_connectLock.Wait(0))
            {
                try { pipe.Dispose(); } catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpClient", caughtEx); }
                return;
            }

            try
            {
                if (ReferenceEquals(_pipeClient, pipe))
                {
                    ResetConnectionLocked();
                }
                else
                {
                    try { pipe.Dispose(); } catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpClient", caughtEx); }
                }
            }
            finally
            {
                _connectLock.Release();
            }
        }

        private void ResetConnectionLocked()
        {
            try { _receiveCts?.Cancel(); } catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpClient", caughtEx); }
            try { _pipeClient?.Dispose(); } catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpClient", caughtEx); }
            try { _receiveCts?.Dispose(); } catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpClient", caughtEx); }

            _receiveCts = null;
            _receiveTask = null;
            _reader = null;
            _writer = null;
            _pipeClient = null;
        }

        private static TResult? DeserializeResult<TResult>(object? result)
        {
            if (result == null) return default;
            if (result is TResult typed) return typed;
            if (result is JsonElement elem) return elem.Deserialize<TResult>(ResponseJsonOptions);
            if (result is JsonNode node) return node.Deserialize<TResult>(ResponseJsonOptions);
            string json = JsonSerializer.Serialize(result, ResponseJsonOptions);
            return JsonSerializer.Deserialize<TResult>(json, ResponseJsonOptions);
        }

        public async Task<TResult> CallAsync<TResult>(
            string method,
            object request,
            CancellationToken cancellationToken = default)
            where TResult : new()
        {
            var response = await SendRequestAsync(method, request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                throw new InvalidOperationException($"{method} failed: {response.Error.Message}");
            }

            if (response.Result == null) return new TResult();
            return DeserializeResult<TResult>(response.Result) ?? new TResult();
        }

        public async Task<ExecuteScriptResult> ExecuteCSharpAsync(ExecuteScriptRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("execute_csharp", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                return new ExecuteScriptResult
                {
                    Success = false,
                    ErrorCode = response.Error.Code.ToString(),
                    ErrorMessage = response.Error.Message
                };
            }

            if (response.Result == null)
            {
                return new ExecuteScriptResult { Success = true };
            }

            return DeserializeResult<ExecuteScriptResult>(response.Result) ?? new ExecuteScriptResult { Success = true };
        }

        public Task<InspectSchemaResult> InspectSchemaAsync(InspectSchemaRequest request, CancellationToken cancellationToken = default)
            => CallAsync<InspectSchemaResult>("inspect_schema", request, cancellationToken);

        public Task<InspectFamilyResult> InspectFamilyAsync(InspectFamilyRequest request, CancellationToken cancellationToken = default)
            => CallAsync<InspectFamilyResult>("inspect_family", request, cancellationToken);

        public Task<FamilyParametersResult> FamilyParametersAsync(FamilyParametersRequest request, CancellationToken cancellationToken = default)
            => CallAsync<FamilyParametersResult>("family_parameters", request, cancellationToken);

        public Task<QueryElementsResult> QueryElementsAsync(QueryElementsRequest request, CancellationToken cancellationToken = default)
            => CallAsync<QueryElementsResult>("query_elements", request, cancellationToken);

        public Task<ManageParametersResult> ManageParametersAsync(ManageParametersRequest request, CancellationToken cancellationToken = default)
            => CallAsync<ManageParametersResult>("manage_parameters", request, cancellationToken);

        public Task<ManageDocumentsResult> ManageDocumentsAsync(ManageDocumentsRequest request, CancellationToken cancellationToken = default)
            => CallAsync<ManageDocumentsResult>("manage_documents", request, cancellationToken);

        public Task<ExportViewImageResult> ExportViewImageAsync(ExportViewImageRequest request, CancellationToken cancellationToken = default)
            => CallAsync<ExportViewImageResult>("export_view_image", request, cancellationToken);

        public Task<ExportViewDxfResult> ExportViewDxfAsync(ExportViewDxfRequest request, CancellationToken cancellationToken = default)
            => CallAsync<ExportViewDxfResult>("export_view_dxf", request, cancellationToken);

        public Task<TransformElementsResult> TransformElementsAsync(TransformElementsRequest request, CancellationToken cancellationToken = default)
            => CallAsync<TransformElementsResult>("transform_elements", request, cancellationToken);

        public Task<CreateElementsResult> CreateElementsAsync(CreateElementsRequest request, CancellationToken cancellationToken = default)
            => CallAsync<CreateElementsResult>("create_elements", request, cancellationToken);

        public Task<CheckIntersectionsResult> CheckIntersectionsAsync(CheckIntersectionsRequest request, CancellationToken cancellationToken = default)
            => CallAsync<CheckIntersectionsResult>("check_intersections", request, cancellationToken);

        public Task<ManageSelectionResult> ManageSelectionAsync(ManageSelectionRequest request, CancellationToken cancellationToken = default)
            => CallAsync<ManageSelectionResult>("manage_selection", request, cancellationToken);

        public Task<InspectElementGeometryResult> InspectElementGeometryAsync(InspectElementGeometryRequest request, CancellationToken cancellationToken = default)
            => CallAsync<InspectElementGeometryResult>("inspect_element_geometry", request, cancellationToken);

        public Task<VisualOverrideResult> VisualOverrideAsync(VisualOverrideRequest request, CancellationToken cancellationToken = default)
            => CallAsync<VisualOverrideResult>("visual_override", request, cancellationToken);

        public Task<ExportScheduleResult> ExportScheduleAsync(ExportScheduleRequest request, CancellationToken cancellationToken = default)
            => CallAsync<ExportScheduleResult>("export_schedule", request, cancellationToken);

        public Task<ApiLookupResult> RevitApiLookupAsync(ApiLookupRequest request, CancellationToken cancellationToken = default)
            => CallAsync<ApiLookupResult>("revit_api_lookup", request, cancellationToken);

        public Task<ManageDimensionsResult> ManageDimensionsAsync(ManageDimensionsRequest request, CancellationToken cancellationToken = default)
            => CallAsync<ManageDimensionsResult>("manage_dimensions", request, cancellationToken);

        public async Task<SyncDbPluginResult> SyncDbAsync(SyncDbRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("sync_db", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                return new SyncDbPluginResult
                {
                    Success = false,
                    ErrorCode = response.Error.Code.ToString(),
                    ErrorMessage = response.Error.Message
                };
            }

            if (response.Result == null)
            {
                return new SyncDbPluginResult
                {
                    Success = false,
                    ErrorCode = "EMPTY_RESPONSE",
                    ErrorMessage = "sync_db returned an empty response from Revit."
                };
            }

            return DeserializeResult<SyncDbPluginResult>(response.Result)
                ?? new SyncDbPluginResult
                {
                    Success = false,
                    ErrorCode = "DESERIALIZE_FAILED",
                    ErrorMessage = "Failed to deserialize sync_db response."
                };
        }

        public async Task<ApplyChangesPluginResult> ApplyChangesAsync(ApplyChangesPluginRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("apply_changes", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                return new ApplyChangesPluginResult
                {
                    Success = false,
                    Status = "error",
                    ErrorCode = response.Error.Code.ToString(),
                    ErrorMessage = response.Error.Message,
                    DryRun = request.DryRun
                };
            }

            if (response.Result == null)
            {
                return new ApplyChangesPluginResult
                {
                    Success = false,
                    Status = "error",
                    ErrorCode = "EMPTY_RESPONSE",
                    ErrorMessage = "apply_changes returned an empty response from Revit.",
                    DryRun = request.DryRun
                };
            }

            return DeserializeResult<ApplyChangesPluginResult>(response.Result)
                ?? new ApplyChangesPluginResult
                {
                    Success = false,
                    Status = "error",
                    ErrorCode = "DESERIALIZE_FAILED",
                    ErrorMessage = "Failed to deserialize apply_changes response.",
                    DryRun = request.DryRun
                };
        }

        public Task<ManageTagsResult> ManageTagsAsync(ManageTagsRequest request, CancellationToken cancellationToken = default)
            => CallAsync<ManageTagsResult>("manage_tags", request, cancellationToken);

        public Task<ManageAnnotationsResult> ManageAnnotationsAsync(ManageAnnotationsRequest request, CancellationToken cancellationToken = default)
            => CallAsync<ManageAnnotationsResult>("manage_annotations", request, cancellationToken);

        public Task<ManageSheetsResult> ManageSheetsAsync(ManageSheetsRequest request, CancellationToken cancellationToken = default)
            => CallAsync<ManageSheetsResult>("manage_sheets", request, cancellationToken);

        public Task<ManageFamilyGeometryResult> ManageFamilyGeometryAsync(ManageFamilyGeometryRequest request, CancellationToken cancellationToken = default)
            => CallAsync<ManageFamilyGeometryResult>("manage_family_geometry", request, cancellationToken);

        public Task<ManageProjectParametersResult> ManageProjectParametersAsync(ManageProjectParametersRequest request, CancellationToken cancellationToken = default)
            => CallAsync<ManageProjectParametersResult>("manage_project_parameters", request, cancellationToken);

        public Task<ExportModelResult> ExportModelAsync(ExportModelRequest request, CancellationToken cancellationToken = default)
            => CallAsync<ExportModelResult>("export_model", request, cancellationToken);

        public async Task LogActivityAsync(LogActivityRequest request, CancellationToken cancellationToken = default)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(400);
                await SendRequestAsync("log_activity", request, cts.Token).ConfigureAwait(false);
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpClient", caughtEx);
                // Best-effort activity pane reporting; never fail or block local SQL tools.
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            FailAllPending(new ObjectDisposedException(nameof(RevitMcpClient)));

            if (_connectLock.Wait(200))
            {
                try
                {
                    ResetConnectionLocked();
                }
                finally
                {
                    _connectLock.Release();
                }
            }
            else
            {
                try { _receiveCts?.Cancel(); } catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpClient", caughtEx); }
                try { _pipeClient?.Dispose(); } catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpClient", caughtEx); }
            }

            _connectLock.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}
