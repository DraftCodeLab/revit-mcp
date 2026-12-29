using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Plugin.Failures
{
    public class SmartFailuresPreprocessor : IFailuresPreprocessor
    {
        private readonly IScriptExecutionContext? _context;
        private int _resolveAttempts;

        public List<WarningRecord> CapturedWarnings { get; } = new List<WarningRecord>();

        public SmartFailuresPreprocessor(IScriptExecutionContext? context = null)
        {
            _context = context;
        }

        private void Record(WarningRecord record)
        {
            CapturedWarnings.Add(record);
            _context?.AddWarning(record);
        }

        public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
        {
            IList<FailureMessageAccessor> failureMessages = failuresAccessor.GetFailureMessages();
            if (failureMessages == null || failureMessages.Count == 0)
            {
                return FailureProcessingResult.Continue;
            }

            bool hasUnresolvedErrors = false;
            bool resolvedAnyError = false;

            foreach (var failure in failureMessages)
            {
                FailureSeverity severity = failure.GetSeverity();
                string message = failure.GetDescriptionText();
                string defId = failure.GetFailureDefinitionId().Guid.ToString();
                var failingIds = failure.GetFailingElementIds()
                    .Select(id => id.ToLongId())
                    .ToList();

                if (severity == FailureSeverity.Warning)
                {
                    // Non-critical warning (e.g. Duplicate Mark, wall overlap, off-axis, room tag outside):
                    // Automatically delete warning to prevent modal dialog popup in Revit!
                    Record(new WarningRecord
                    {
                        Severity = "Warning",
                        DefinitionId = defId,
                        Message = message,
                        ElementIds = failingIds,
                        ActionTaken = "AutoSuppressed"
                    });

                    failuresAccessor.DeleteWarning(failure);
                }
                else if (severity == FailureSeverity.Error)
                {
                    if (failure.HasResolutions())
                    {
                        if (_resolveAttempts >= 3)
                        {
                            Record(new WarningRecord
                            {
                                Severity = "Error",
                                DefinitionId = defId,
                                Message = message,
                                ElementIds = failingIds,
                                ActionTaken = "Rollback (max resolve attempts reached)"
                            });
                            hasUnresolvedErrors = true;
                        }
                        else
                        {
                            failuresAccessor.ResolveFailure(failure);
                            Record(new WarningRecord
                            {
                                Severity = "Error",
                                DefinitionId = defId,
                                Message = message,
                                ElementIds = failingIds,
                                ActionTaken = "Resolved"
                            });
                            resolvedAnyError = true;
                        }
                    }
                    else
                    {
                        Record(new WarningRecord
                        {
                            Severity = "Error",
                            DefinitionId = defId,
                            Message = message,
                            ElementIds = failingIds,
                            ActionTaken = "Rollback"
                        });
                        hasUnresolvedErrors = true;
                    }
                }
            }

            if (hasUnresolvedErrors)
            {
                _resolveAttempts = 0;
                return FailureProcessingResult.ProceedWithRollBack;
            }

            if (resolvedAnyError)
            {
                _resolveAttempts++;
                return FailureProcessingResult.ProceedWithCommit;
            }

            _resolveAttempts = 0;
            return FailureProcessingResult.Continue;
        }
    }

    /// <summary>
    /// Attaches <see cref="SmartFailuresPreprocessor"/> to <see cref="Autodesk.Revit.ApplicationServices.Application.FailuresProcessing"/>
    /// for the duration of an MCP operation so that even manual <c>new Transaction(...)</c> calls
    /// inside <c>execute_csharp</c> (or any handler without a local preprocessor) automatically suppress
    /// benign Revit warnings and capture them into the active <see cref="IScriptExecutionContext"/>.
    /// Supports nested scopes on the Revit UI thread without registering duplicate handlers.
    /// </summary>
    public sealed class SmartFailuresScope : IDisposable
    {
        [ThreadStatic]
        private static Stack<SmartFailuresPreprocessor>? _stack;

        [ThreadStatic]
        private static EventHandler<FailuresProcessingEventArgs>? _activeHandler;

        [ThreadStatic]
        private static Autodesk.Revit.ApplicationServices.Application? _subscribedApp;

        private bool _disposed;

        private SmartFailuresScope()
        {
        }

        public static SmartFailuresScope Attach(UIApplication? uiApp, IScriptExecutionContext? context = null)
        {
            var scope = new SmartFailuresScope();
            var application = uiApp?.Application;
            if (application == null)
            {
                scope._disposed = true;
                return scope;
            }

            _stack ??= new Stack<SmartFailuresPreprocessor>();
            _stack.Push(new SmartFailuresPreprocessor(context));

            if (_activeHandler == null)
            {
                _activeHandler = OnFailuresProcessing;
                _subscribedApp = application;
                application.FailuresProcessing += _activeHandler;
            }

            return scope;
        }

        private static void OnFailuresProcessing(object? sender, FailuresProcessingEventArgs e)
        {
            try
            {
                if (e == null || _stack == null || _stack.Count == 0) return;

                FailuresAccessor? accessor = e.GetFailuresAccessor();
                if (accessor == null) return;

                // If a local IFailuresPreprocessor already handled/cleared all failures,
                // leave the processing result untouched to avoid duplicate work.
                IList<FailureMessageAccessor> messages = accessor.GetFailureMessages();
                if (messages == null || messages.Count == 0) return;

                SmartFailuresPreprocessor active = _stack.Peek();
                FailureProcessingResult result = active.PreprocessFailures(accessor);
                if (result != FailureProcessingResult.Continue)
                {
                    e.SetProcessingResult(result);
                }
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("SmartFailuresPreprocessor", caughtEx);
                // Never crash Revit's failure pipeline from the fallback hook.
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (_stack != null && _stack.Count > 0)
            {
                _stack.Pop();
            }

            if ((_stack == null || _stack.Count == 0) && _activeHandler != null && _subscribedApp != null)
            {
                try
                {
                    _subscribedApp.FailuresProcessing -= _activeHandler;
                }
                catch (Exception caughtEx)
                {
                    RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("SmartFailuresPreprocessor", caughtEx);
                    // Ignore unsubscription errors during Revit shutdown.
                }
                finally
                {
                    _activeHandler = null;
                    _subscribedApp = null;
                }
            }
        }
    }
}
