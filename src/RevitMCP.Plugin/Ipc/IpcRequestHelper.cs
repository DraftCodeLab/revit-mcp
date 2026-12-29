using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Logging;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Ipc;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Ipc
{
    /// <summary>
    /// Helper utilities for IPC parameter deserialization and structured activity execution.
    /// </summary>
    public static class IpcRequestHelper
    {
        private static readonly JsonSerializerOptions ParamsJsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        public static bool TryParseParams<T>(
            JsonRpcRequest request,
            string methodName,
            out T result,
            out JsonRpcResponse? errorResponse) where T : class, new()
        {
            if (request.Params == null)
            {
                result = new T();
                errorResponse = null;
                return true;
            }

            try
            {
                if (request.Params is JsonElement je)
                {
                    result = JsonSerializer.Deserialize<T>(je.GetRawText(), ParamsJsonOptions) ?? new T();
                }
                else
                {
                    string json = JsonSerializer.Serialize(request.Params);
                    result = JsonSerializer.Deserialize<T>(json, ParamsJsonOptions) ?? new T();
                }

                errorResponse = null;
                return true;
            }
            catch (Exception ex)
            {
                result = null!;
                errorResponse = JsonRpcResponse.CreateError(
                    request.Id,
                    JsonRpcErrorCodes.InvalidParams,
                    $"Invalid {methodName} parameters: {ex.Message}");
                return false;
            }
        }

        public static async Task<JsonRpcResponse> DispatchSimpleAsync<TResult>(
            IpcContext context,
            object? requestId,
            string operationName,
            Func<UIApplication, TResult> work,
            CancellationToken cancellationToken,
            bool readOnly = false)
        {
            try
            {
                var result = await context.Dispatcher.DispatchAsync(
                    app => (object?)work(app),
                    operationName,
                    "MCP",
                    cancellationToken,
                    readOnly).ConfigureAwait(false);

                return JsonRpcResponse.Success(requestId, result);
            }
            catch (RevitUiBusyException ex)
            {
                return JsonRpcResponse.CreateError(requestId, JsonRpcErrorCodes.RevitUiBusy, ex.Message);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return JsonRpcResponse.CreateError(requestId, JsonRpcErrorCodes.InternalError, ex.Message);
            }
        }

        public static (string Agent, string Summary) ResolveAgentActivity(
            IAgentAction request,
            string? action = null,
            string? fallbackOperation = null,
            long count = 0)
        {
            string summary = HumanFriendlyNaming.ResolveActivitySummary(request.ActionSummary, action, fallbackOperation, count);
            string agent = HumanFriendlyNaming.ResolveAgentName(request.AgentName);
            return (agent, summary);
        }

        public static Task<JsonRpcResponse> DispatchAgentActionAsync<TRequest, TResult>(
            IpcContext context,
            object? requestId,
            TRequest request,
            string? action,
            string? fallbackOperation,
            long count,
            Func<UIApplication, TResult> work,
            Func<TResult, (bool success, List<long>? affectedIds, string? errorMessage)> outcomeExtractor,
            CancellationToken cancellationToken,
            bool readOnly = false)
            where TRequest : IAgentAction
        {
            var (agent, summary) = ResolveAgentActivity(request, action, fallbackOperation, count);
            return DispatchWithActivityAsync(
                context,
                requestId,
                agent,
                summary,
                work,
                outcomeExtractor,
                cancellationToken,
                readOnly);
        }

        public static Task<JsonRpcResponse> DispatchWithActivityAsync<TResult>(
            IpcContext context,
            object? requestId,
            string agentName,
            string summary,
            Func<UIApplication, TResult> work,
            Func<TResult, (bool success, List<long>? affectedIds, string? errorMessage)> outcomeExtractor,
            CancellationToken cancellationToken,
            bool readOnly = false)
        {
            return DispatchWithActivityAsync(
                context,
                requestId,
                agentName,
                summary,
                (app, _) => work(app),
                outcomeExtractor,
                cancellationToken,
                readOnly);
        }

        public static async Task<JsonRpcResponse> DispatchWithActivityAsync<TResult>(
            IpcContext context,
            object? requestId,
            string agentName,
            string summary,
            Func<UIApplication, Action<double?, string?>, TResult> work,
            Func<TResult, (bool success, List<long>? affectedIds, string? errorMessage)> outcomeExtractor,
            CancellationToken cancellationToken,
            bool readOnly = false)
        {
            string activityId = context.ActivityPublisher?.BeginActivity(agentName, summary) ?? string.Empty;
            var sw = Stopwatch.StartNew();
            Action<double?, string?> reportProgress = (p, msg) =>
                context.ActivityPublisher?.UpdateProgress(activityId, p, msg);

            try
            {
                var rawResult = await context.Dispatcher.DispatchAsync(
                    app => (object?)work(app, reportProgress),
                    summary,
                    agentName,
                    cancellationToken,
                    readOnly).ConfigureAwait(false);

                sw.Stop();

                var typedResult = (TResult)rawResult!;
                var (success, affectedIds, errorMessage) = outcomeExtractor(typedResult);
                context.ActivityPublisher?.CompleteActivity(
                    activityId,
                    success ? "Success" : "Error",
                    sw.ElapsedMilliseconds,
                    affectedIds,
                    errorMessage);

                AuditLogger.LogAction(agentName, summary, success, sw.ElapsedMilliseconds, errorMessage);

                return JsonRpcResponse.Success(requestId, typedResult);
            }
            catch (RevitUiBusyException ex)
            {
                sw.Stop();
                context.ActivityPublisher?.CompleteActivity(activityId, "Error", sw.ElapsedMilliseconds, null, ex.Message);
                AuditLogger.LogAction(agentName, summary, false, sw.ElapsedMilliseconds, ex.Message);

                return JsonRpcResponse.CreateError(requestId, JsonRpcErrorCodes.RevitUiBusy, ex.Message);
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                context.ActivityPublisher?.CompleteActivity(activityId, "Error", sw.ElapsedMilliseconds, null, "Canceled");
                AuditLogger.LogAction(agentName, summary, false, sw.ElapsedMilliseconds, "Canceled");
                throw;
            }
            catch (Exception ex)
            {
                sw.Stop();
                context.ActivityPublisher?.CompleteActivity(activityId, "Error", sw.ElapsedMilliseconds, null, ex.Message);
                AuditLogger.LogAction(agentName, summary, false, sw.ElapsedMilliseconds, ex.Message);

                return JsonRpcResponse.CreateError(requestId, JsonRpcErrorCodes.InternalError, ex.Message);
            }
        }
    }
}
