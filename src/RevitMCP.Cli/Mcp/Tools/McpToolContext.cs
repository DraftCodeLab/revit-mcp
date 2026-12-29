using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Database;
using RevitMCP.Cli.Routing;
using RevitMCP.Cli.Scripting;
using RevitMCP.Shared.Knowledge;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Cli.Mcp.Tools
{
    public class McpToolContext
    {
        private readonly AsyncLocal<Func<double, string?, CancellationToken, Task>?> _progressReporter = new();
        private readonly AsyncLocal<string?> _currentToolName = new();
        private readonly ConcurrentDictionary<string, byte> _describedTools = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _describedGroups = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _shownKnowledgeIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _pendingRecoveryKnowledgeIds = new(StringComparer.OrdinalIgnoreCase);

        public IRevitSessionRouter Router { get; }
        public IKnowledgeManager KnowledgeManager { get; }
        public JsonSerializerOptions JsonOptions { get; }
        public ScriptScratchStore ScriptStore { get; }
        public IModelDbStore ModelDbStore { get; }
        public McpOutputGuard OutputGuard { get; }

        public McpToolContext(
            IRevitSessionRouter router,
            IKnowledgeManager knowledgeManager,
            JsonSerializerOptions jsonOptions,
            ScriptScratchStore? scriptStore = null,
            IModelDbStore? modelDbStore = null,
            McpOutputGuard? outputGuard = null)
        {
            Router = router;
            KnowledgeManager = knowledgeManager;
            JsonOptions = jsonOptions;
            ScriptStore = scriptStore ?? new ScriptScratchStore();
            ModelDbStore = modelDbStore ?? new ModelDbStore();
            OutputGuard = outputGuard ?? new McpOutputGuard();
        }

        public void MarkToolDescribed(string toolName)
        {
            if (!string.IsNullOrWhiteSpace(toolName))
            {
                _describedTools[toolName.Trim()] = 1;
            }
        }

        public void MarkGroupDescribed(string groupName)
        {
            if (!string.IsNullOrWhiteSpace(groupName))
            {
                _describedGroups[groupName.Trim()] = 1;
            }
        }

        public bool HasDescribedGroupOrAnyTool(string groupName, IEnumerable<string> toolsInGroup)
        {
            if (_describedGroups.ContainsKey(groupName)) return true;
            return toolsInGroup.Any(t => _describedTools.ContainsKey(t));
        }

        public void MarkKnowledgeShown(IEnumerable<string> ids)
        {
            foreach (string id in ids)
            {
                if (!string.IsNullOrWhiteSpace(id)) _shownKnowledgeIds[id.Trim()] = 1;
            }
        }

        public bool WasKnowledgeShown(string id)
            => !string.IsNullOrWhiteSpace(id) && _shownKnowledgeIds.ContainsKey(id.Trim());

        public void TrackPendingRecoveryKnowledge(IEnumerable<string> ids)
        {
            foreach (string id in ids)
            {
                if (!string.IsNullOrWhiteSpace(id)) _pendingRecoveryKnowledgeIds[id.Trim()] = 1;
            }
        }

        public List<string> ConsumePendingRecoveryKnowledge()
        {
            var consumed = new List<string>();
            foreach (string key in _pendingRecoveryKnowledgeIds.Keys.ToList())
            {
                if (_pendingRecoveryKnowledgeIds.TryRemove(key, out _))
                {
                    consumed.Add(key);
                }
            }
            return consumed;
        }

        public IDisposable PushToolName(string? toolName)
            => new AsyncLocalScope<string?>(_currentToolName, toolName);

        public string GuardTextOutput(string text, string? toolName = null)
        {
            return OutputGuard.Guard(text, toolName ?? _currentToolName.Value, JsonOptions);
        }

        public IDisposable PushProgressReporter(Func<double, string?, CancellationToken, Task>? reporter)
            => new AsyncLocalScope<Func<double, string?, CancellationToken, Task>?>(_progressReporter, reporter);

        public Task ReportProgressAsync(double progress, string? message = null, CancellationToken cancellationToken = default)
        {
            var reporter = _progressReporter.Value;
            return reporter != null
                ? reporter(progress, message, cancellationToken)
                : Task.CompletedTask;
        }

        public JsonRpcResponse FormatMcpTextResult(object? idValue, string text, bool isError = false, bool bypassOutputGuard = false)
        {
            string guardedText = bypassOutputGuard ? text : GuardTextOutput(text);
            return JsonRpcResponse.Success(idValue, new
            {
                content = new[]
                {
                    new
                    {
                        type = "text",
                        text = guardedText
                    }
                },
                isError = isError
            });
        }

        public JsonRpcResponse FormatMcpErrorResult(object? idValue, string errorMessage)
        {
            return FormatMcpTextResult(idValue, errorMessage, isError: true);
        }
    }
}
