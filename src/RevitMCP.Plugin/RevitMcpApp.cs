using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using RevitMCP.Plugin.Commands;
using RevitMCP.Plugin.Core;
using RevitMCP.Plugin.Ipc;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared;
using RevitMCP.Shared.AppControl;
using RevitMCP.Shared.Ipc;
using RevitMCP.Shared.Session;
using RevitMCP.Shared.Updates;

namespace RevitMCP.Plugin
{
    public class RevitMcpApp : IExternalApplication, IDisposable
    {
        static RevitMcpApp()
        {
            AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
        }

        private static Assembly? OnAssemblyResolve(object? sender, ResolveEventArgs args)
        {
            try
            {
                var assemblyName = new AssemblyName(args.Name).Name;
                if (string.IsNullOrEmpty(assemblyName)) return null;

                var folder = Path.GetDirectoryName(typeof(RevitMcpApp).Assembly.Location);
                if (folder != null)
                {
                    var targetDll = Path.Combine(folder, assemblyName + ".dll");
                    if (File.Exists(targetDll))
                    {
                        return Assembly.LoadFrom(targetDll);
                    }
                }
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpApp", caughtEx);
                // Fallback to default resolver
            }
            return null;
        }

        private static RevitMcpApp? _instance;
        public static RevitMcpApp Instance => _instance ?? throw new InvalidOperationException("RevitMcpApp is not initialized.");

        private UIControlledApplication? _uiApp;
        private RevitTaskDispatcher? _taskDispatcher;
        private NamedPipeIpcServer? _pipeServer;
        private ActivityEventPublisher? _activityPublisher;

        private readonly object _stateLock = new object();
        private int _processId;
        private string _revitVersion = string.Empty;
        private string _pipeName = string.Empty;
        private volatile string _uiState = RevitUiStates.Starting;
        private volatile string? _busyReason = "Revit is starting up";
        private volatile bool _hasSeenIdling;
        private volatile bool _isApplicationInitialized;
        private DateTime? _lastIdlingUtc;
        private DateTime _startTimeUtc = DateTime.UtcNow;
        private IntPtr _mainWindowHandle = IntPtr.Zero;
        private string _mainWindowTitle = string.Empty;
        private volatile string? _editMode;
        private string? _activeDocTitle;
        private string? _activeDocPath;
        private string? _activeDocKey;
        private bool _isDocOpen;
        private List<SessionOpenDocumentInfo> _openDocuments = new List<SessionOpenDocumentInfo>();
        private DateTime _lastHeartbeatUtc = DateTime.UtcNow;

        private const uint WmNull = 0x0000;
        private const uint SmtoAbortIfHung = 0x0002;
        private const uint UiResponsivenessProbeTimeoutMs = 100;
        private static readonly TimeSpan MainWindowCacheInterval = TimeSpan.FromSeconds(1);
        private DateTime _lastMainWindowCacheUtc = DateTime.MinValue;
        private static readonly TimeSpan FreshStateAge = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan IdlingWakeWait = TimeSpan.FromMilliseconds(500);
        private readonly ManualResetEventSlim _idlingSignal = new ManualResetEventSlim(false);
        private bool _disposed;
        private int _uiThreadId;

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowEnabled(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hWnd,
            uint msg,
            UIntPtr wParam,
            IntPtr lParam,
            uint fuFlags,
            uint uTimeout,
            out UIntPtr lpdwResult);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        public Result OnStartup(UIControlledApplication application)
        {
            _instance = this;
            _uiApp = application;

            try
            {
                McpStorageContext.Initialize();

                using var currentProcess = Process.GetCurrentProcess();
                _processId = currentProcess.Id;
                _uiThreadId = Environment.CurrentManagedThreadId;
                _startTimeUtc = currentProcess.StartTime.ToUniversalTime();
                _revitVersion = application.ControlledApplication.VersionNumber;
                _pipeName = NamedPipeUtils.GetPipeName(_revitVersion, _processId);

                lock (_stateLock)
                {
                    _uiState = RevitUiStates.Starting;
                    _busyReason = "Revit is starting up";
                    _hasSeenIdling = false;
                    _isApplicationInitialized = false;
                    _lastIdlingUtc = null;
                }

                RefreshMainWindowCacheOnUiThread(application.MainWindowHandle);

                // 1. Initialize Task Dispatcher
                _taskDispatcher = new RevitTaskDispatcher
                {
                    IsEditModeActive = () => _uiState == RevitUiStates.InSketchMode,
                    WakeIdling = () =>
                    {
                        IntPtr hWnd = _mainWindowHandle;
                        if (hWnd != IntPtr.Zero)
                        {
                            PostMessage(hWnd, WmNull, IntPtr.Zero, IntPtr.Zero);
                        }
                    }
                };

                string uiLanguage = UpdateLanguage.ResolveLanguage(
                    UpdateStateStore.LoadState(UpdateStateStore.GetStateFilePath(McpStorageContext.RootDirectory)).PreferredLanguage);

                // 2. Activity Event Publisher (headless JSONL + live push to RevitMCP.App)
                _activityPublisher = new ActivityEventPublisher(GetCurrentSessionInfo);

                // 3. Register Ribbon Panel & Button to open/focus RevitMCP.App
                CreateRibbon(application, uiLanguage);

                // 4. Start Named Pipe IPC Server
                _pipeServer = new NamedPipeIpcServer(
                    _pipeName,
                    _taskDispatcher,
                    _activityPublisher,
                    GetFreshSessionInfo);
                _pipeServer.Start();

                // 5. Subscribe to application events
                application.ControlledApplication.ApplicationInitialized += OnApplicationInitialized;
                application.ControlledApplication.DocumentOpened += OnDocumentOpened;
                application.ControlledApplication.DocumentCreated += OnDocumentCreated;
                application.ControlledApplication.DocumentClosed += OnDocumentClosed;
                application.ControlledApplication.DocumentSavedAs += OnDocumentSavedAs;
                application.ControlledApplication.DocumentChanged += DocumentChangeTracker.OnDocumentChanged;
                application.ControlledApplication.DocumentSaved += DocumentChangeTracker.OnDocumentSaved;
                application.ControlledApplication.DocumentSynchronizedWithCentral += DocumentChangeTracker.OnDocumentSynchronizedWithCentral;
#if !(REVIT_2019 || REVIT_2020)
                application.ControlledApplication.DocumentReloadedLatest += DocumentChangeTracker.OnDocumentReloadedLatest;
#endif
                application.Idling += OnIdling;

                // 6. Write session file
                UpdateSessionRegistry();

                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Revit MCP Error", "Startup error: " + ex.Message);
                return Result.Failed;
            }
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            try
            {
                _pipeServer?.Stop();
                _idlingSignal.Set();
                SessionRegistry.UnregisterSession(_revitVersion, _processId);

                if (_uiApp != null)
                {
                    _uiApp.ControlledApplication.ApplicationInitialized -= OnApplicationInitialized;
                    _uiApp.ControlledApplication.DocumentOpened -= OnDocumentOpened;
                    _uiApp.ControlledApplication.DocumentCreated -= OnDocumentCreated;
                    _uiApp.ControlledApplication.DocumentClosed -= OnDocumentClosed;
                    _uiApp.ControlledApplication.DocumentSavedAs -= OnDocumentSavedAs;
                    _uiApp.ControlledApplication.DocumentChanged -= DocumentChangeTracker.OnDocumentChanged;
                    _uiApp.ControlledApplication.DocumentSaved -= DocumentChangeTracker.OnDocumentSaved;
                    _uiApp.ControlledApplication.DocumentSynchronizedWithCentral -= DocumentChangeTracker.OnDocumentSynchronizedWithCentral;
#if !(REVIT_2019 || REVIT_2020)
                    _uiApp.ControlledApplication.DocumentReloadedLatest -= DocumentChangeTracker.OnDocumentReloadedLatest;
#endif
                    _uiApp.Idling -= OnIdling;
                }

                Dispose();
                return Result.Succeeded;
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpApp", caughtEx);
                return Result.Failed;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _pipeServer?.Dispose();
            _pipeServer = null;
            _idlingSignal.Dispose();
            GC.SuppressFinalize(this);
        }

        private void CreateRibbon(UIControlledApplication application, string uiLanguage)
        {
            string tabName = "DraftCode";
            try
            {
                RevitMCP.Plugin.UI.RibbonBuilder.BuildRibbon(application, tabName, uiLanguage);
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpApp", caughtEx);
                // Tab may already exist
            }
        }

        private void OnApplicationInitialized(object? sender, ApplicationInitializedEventArgs e)
        {
            _isApplicationInitialized = true;
            RefreshMainWindowCacheOnUiThread(_uiApp?.MainWindowHandle ?? IntPtr.Zero);
            lock (_stateLock)
            {
                if (!_hasSeenIdling)
                {
                    _busyReason = "Revit is initializing UI (waiting for first Idling)";
                }
            }
            UpdateSessionRegistry();
        }

        private void OnDocumentOpened(object? sender, DocumentOpenedEventArgs e)
        {
            if (e.Document != null)
            {
                RefreshOpenDocumentsOnUiThread(e.Document.Application, e.Document);
            }
        }

        private void OnDocumentCreated(object? sender, DocumentCreatedEventArgs e)
        {
            if (e.Document != null)
            {
                RefreshOpenDocumentsOnUiThread(e.Document.Application, e.Document);
            }
        }

        private void OnDocumentSavedAs(object? sender, DocumentSavedAsEventArgs e)
        {
            if (e.Document != null)
            {
                RefreshOpenDocumentsOnUiThread(e.Document.Application, e.Document);
            }
        }

        private void OnDocumentClosed(object? sender, DocumentClosedEventArgs e)
        {
            string? closedKey;
            lock (_stateLock)
            {
                closedKey = _activeDocKey;
                _activeDocTitle = null;
                _activeDocPath = null;
                _activeDocKey = null;
                _isDocOpen = false;
                _editMode = null;
                _openDocuments = new List<SessionOpenDocumentInfo>();
            }

            if (sender is Autodesk.Revit.ApplicationServices.Application app)
            {
                RefreshOpenDocumentsOnUiThread(app, null);
            }
            else
            {
                RefreshMainWindowCacheOnUiThread(_uiApp?.MainWindowHandle ?? IntPtr.Zero);
                UpdateSessionRegistry();
            }

            if (!string.IsNullOrWhiteSpace(closedKey))
            {
                AppControlPipe.TrySendFireAndForget(new AppControlMessage
                {
                    Command = AppControlCommands.DocumentClosed,
                    ProcessId = _processId,
                    DocumentKey = closedKey
                });
            }
        }

        private void OnIdling(object? sender, IdlingEventArgs e)
        {
            bool stateChanged = false;
            lock (_stateLock)
            {
                _lastIdlingUtc = DateTime.UtcNow;
                _idlingSignal.Set();
                if (!_hasSeenIdling)
                {
                    _hasSeenIdling = true;
                    stateChanged = true;
                }
            }

            if (sender is UIApplication uiapp)
            {
                if (DateTime.UtcNow - _lastMainWindowCacheUtc >= MainWindowCacheInterval)
                {
                    _lastMainWindowCacheUtc = DateTime.UtcNow;
                    RefreshMainWindowCacheOnUiThread(uiapp.MainWindowHandle);
                }

                // Revit does not deliver ExternalEvent while an edit mode is active, but
                // Idling still fires. Service read-only requests from here so inspection
                // tools keep working during sketch / in-place / group editing.
                _taskDispatcher?.ExecuteReadOnly(uiapp);

                var doc = uiapp.ActiveUIDocument?.Document;
                string newState;
                string? newEditMode;
                if (doc != null)
                {
                    // IsModifiable covers every edit mode; IsInEditMode() is used when the
                    // target Revit API exposes it. Keep both so the state is correct
                    // across Revit versions.
                    bool inEditMode = IsDocumentInEditMode(doc);
                    newState = inEditMode ? RevitUiStates.InSketchMode : RevitUiStates.Ready;
                    newEditMode = inEditMode ? ResolveEditModeName(doc) : null;
                }
                else
                {
                    newState = RevitUiStates.Ready;
                    newEditMode = null;
                }

                lock (_stateLock)
                {
                    if (!(_taskDispatcher?.IsExecuting ?? false))
                    {
                        if (_uiState != newState)
                        {
                            stateChanged = true;
                        }
                        _uiState = newState;
                        _editMode = newEditMode;
                        _busyReason = null;
                    }
                }

                string? currentDocTitle;
                string? currentDocPath;
                int cachedDocCount;
                lock (_stateLock)
                {
                    currentDocTitle = _activeDocTitle;
                    currentDocPath = _activeDocPath;
                    cachedDocCount = _openDocuments.Count;
                }

                int liveDocCount = CountNonLinkedDocuments(uiapp.Application);
                string? liveDocPath = doc == null
                    ? null
                    : (doc.IsModelInCloud ? doc.GetCloudModelPath()?.GetModelGUID().ToString() : doc.PathName);

                bool docsChanged = liveDocCount != cachedDocCount ||
                                   (doc != null && (currentDocTitle != doc.Title || !string.Equals(currentDocPath, liveDocPath, StringComparison.OrdinalIgnoreCase))) ||
                                   (doc == null && currentDocTitle != null);

                if (docsChanged)
                {
                    RefreshOpenDocumentsOnUiThread(uiapp.Application, doc);
                }
            }

            // Periodically refresh heartbeat in session registry (or immediately on state transitions)
            if (stateChanged || (DateTime.UtcNow - _lastHeartbeatUtc).TotalSeconds > 10)
            {
                _lastHeartbeatUtc = DateTime.UtcNow;
                UpdateSessionRegistry();
            }
        }

        internal static void TryRefreshDocumentsFromUiThread(UIApplication uiApp)
        {
            try
            {
                _instance?.RefreshOpenDocumentsOnUiThread(uiApp.Application, uiApp.ActiveUIDocument?.Document);
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpApp", caughtEx);
            }
        }

        private static int CountNonLinkedDocuments(Autodesk.Revit.ApplicationServices.Application app)
        {
            int count = 0;
            try
            {
                foreach (Document d in app.Documents)
                {
                    if (!d.IsLinked) count++;
                }
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpApp", caughtEx);
            }
            return count;
        }

        private void RefreshOpenDocumentsOnUiThread(Autodesk.Revit.ApplicationServices.Application? app, Document? activeDoc)
        {
            var openDocs = new List<SessionOpenDocumentInfo>();
            if (app != null)
            {
                try
                {
                    foreach (Document d in app.Documents)
                    {
                        if (d.IsLinked) continue;
                        bool isActive = DocumentInspectAndCloseService.SameDocument(d, activeDoc);
                        var info = DocumentInspectAndCloseService.ToDocumentInfo(d, isActive);
                        openDocs.Add(new SessionOpenDocumentInfo
                        {
                            Title = info.Title,
                            PathName = string.IsNullOrWhiteSpace(info.PathName) ? null : info.PathName,
                            IsActive = info.IsActive,
                            IsWorkshared = info.IsWorkshared,
                            IsDetached = info.IsDetached,
                            WorksharingRole = info.WorksharingRole,
                            CentralModelPath = info.CentralModelPath,
                            IsFamilyDocument = info.IsFamilyDocument
                        });
                    }
                }
                catch (Exception caughtEx)
                {
                    RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpApp", caughtEx);
                }
            }

            string? activeTitle = activeDoc?.Title;
            string? activePath = activeDoc == null
                ? null
                : (activeDoc.IsModelInCloud ? activeDoc.GetCloudModelPath()?.GetModelGUID().ToString() : activeDoc.PathName);
            string? activeKey = activeDoc == null ? null : DocumentKeyResolver.Resolve(activeDoc);

            lock (_stateLock)
            {
                _openDocuments = openDocs;
                _activeDocTitle = activeTitle;
                _activeDocPath = activePath;
                _activeDocKey = activeKey;
                _isDocOpen = activeDoc != null || openDocs.Count > 0;
            }
            RefreshMainWindowCacheOnUiThread(_uiApp?.MainWindowHandle ?? IntPtr.Zero);
            UpdateSessionRegistry();
        }

        private static readonly MethodInfo? IsInEditModeMethod =
            typeof(Document).GetMethod("IsInEditMode", Type.EmptyTypes);

        private static readonly MethodInfo? GetActiveEditModeMethod =
            typeof(Document).GetMethod("GetActiveEditMode", Type.EmptyTypes);

        /// <summary>
        /// IsInEditMode() is not present in every Revit API package this add-in builds
        /// against, so resolve it at runtime and fall back to IsModifiable.
        /// </summary>
        private static bool IsDocumentInEditMode(Document doc)
        {
            try
            {
                if (IsInEditModeMethod != null)
                {
                    return (bool)(IsInEditModeMethod.Invoke(doc, null) ?? false);
                }
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpApp", caughtEx);
                // Fall back to the modifiable flag.
            }

            return doc.IsModifiable;
        }

        /// <summary>
        /// Precise edit mode name on Revit 2026+ (Sketch, InPlaceFamily, Group, ...).
        /// Older versions do not expose the mode kind, so they report a generic name.
        /// </summary>
        private static string ResolveEditModeName(Document doc)
        {
            try
            {
                if (GetActiveEditModeMethod != null)
                {
                    object? mode = GetActiveEditModeMethod.Invoke(doc, null);
                    string? name = mode?.ToString();
                    if (!string.IsNullOrWhiteSpace(name) &&
                        !string.Equals(name, "None", StringComparison.OrdinalIgnoreCase))
                    {
                        return name!;
                    }
                }
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpApp", caughtEx);
                // Fall through to the generic name.
            }

            return "EditMode";
        }

        private void UpdateSessionRegistry()
        {
            try
            {
                var session = GetCurrentSessionInfo();
                SessionRegistry.RegisterSession(session);
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpApp", caughtEx);
                // Ignore transient write errors
            }
        }

        /// <summary>
        /// Refreshes the cached Revit main window handle and title. Must only be called on the Revit UI thread:
        /// calling Process.MainWindowTitle or GetWindowText from a background IPC thread sends WM_GETTEXT
        /// synchronously and blocks until the Revit UI thread becomes idle.
        /// </summary>
        private void RefreshMainWindowCacheOnUiThread(IntPtr preferredHandle)
        {
            try
            {
                IntPtr handle = preferredHandle;
                if (handle == IntPtr.Zero)
                {
                    using var currentProcess = Process.GetCurrentProcess();
                    handle = currentProcess.MainWindowHandle;
                }

                string title = string.Empty;
                if (handle != IntPtr.Zero)
                {
                    int len = GetWindowTextLength(handle);
                    if (len > 0)
                    {
                        var sb = new StringBuilder(len + 1);
                        if (GetWindowText(handle, sb, sb.Capacity) > 0)
                        {
                            title = sb.ToString();
                        }
                    }
                }

                lock (_stateLock)
                {
                    if (handle != IntPtr.Zero)
                    {
                        _mainWindowHandle = handle;
                    }
                    if (!string.IsNullOrEmpty(title))
                    {
                        _mainWindowTitle = title;
                    }
                }
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitMcpApp", caughtEx);
                // Best-effort UI cache refresh; never fail Revit callbacks.
            }
        }

        private static bool IsWindowUnresponsive(IntPtr hWnd)
        {
            return SendMessageTimeout(
                hWnd,
                WmNull,
                UIntPtr.Zero,
                IntPtr.Zero,
                SmtoAbortIfHung,
                UiResponsivenessProbeTimeoutMs,
                out _) == IntPtr.Zero;
        }

        /// <summary>
        /// The UI state (edit mode, active document) is refreshed only in Idling, and an idle Revit raises none.
        /// Before answering an IPC request, wake Revit and give it a moment to raise one, so the state is current.
        /// An idle Revit answers the wake with Idling; one that does not is in an edit mode, an active tool or an
        /// operation, where an ExternalEvent would not be delivered.
        /// </summary>
        public RevitSessionInfo GetFreshSessionInfo()
        {
            IntPtr hWnd;
            DateTime? last;
            bool shouldWake = false;
            lock (_stateLock)
            {
                hWnd = _mainWindowHandle;
                last = _lastIdlingUtc;
                bool stale = last.HasValue && DateTime.UtcNow - last.Value >= FreshStateAge;
                if (stale && hWnd != IntPtr.Zero
                    && Environment.CurrentManagedThreadId != _uiThreadId
                    && _taskDispatcher?.IsExecuting != true)
                {
                    _idlingSignal.Reset();
                    shouldWake = true;
                }
            }

            bool unanswered = false;
            if (shouldWake && PostMessage(hWnd, WmNull, IntPtr.Zero, IntPtr.Zero))
            {
                _idlingSignal.Wait(IdlingWakeWait);
                lock (_stateLock)
                {
                    unanswered = _lastIdlingUtc == last;
                }
            }

            RevitSessionInfo info = GetCurrentSessionInfo();
            if (unanswered && info.UiState == RevitUiStates.Ready)
            {
                info.UiState = RevitUiStates.Busy;
                info.BusyReason = "Revit did not become idle when asked (an edit mode, an active tool, or an operation is in progress). Finish or cancel it in Revit, then retry.";
            }

            return info;
        }

        public RevitSessionInfo GetCurrentSessionInfo()
        {
            IntPtr mainWindowHandle;
            string mainWindowTitle;
            string uiState;
            string? busyReason;
            DateTime? lastIdlingUtc;
            bool hasSeenIdling;
            bool isAppInit;
            string? editMode;

            bool isDocOpen;
            string? activeDocPath;
            string? activeDocTitle;
            string? activeDocKey;
            List<SessionOpenDocumentInfo> openDocuments;

            lock (_stateLock)
            {
                mainWindowHandle = _mainWindowHandle;
                mainWindowTitle = _mainWindowTitle;
                uiState = _uiState;
                busyReason = _busyReason;
                lastIdlingUtc = _lastIdlingUtc;
                hasSeenIdling = _hasSeenIdling;
                isAppInit = _isApplicationInitialized;
                editMode = _editMode;
                activeDocPath = _activeDocPath;
                activeDocTitle = _activeDocTitle;
                activeDocKey = _activeDocKey;
                isDocOpen = _isDocOpen;
                openDocuments = _openDocuments.ToList();
            }

            if (_taskDispatcher?.IsExecuting == true)
            {
                uiState = RevitUiStates.Processing;
                string? op = _taskDispatcher.CurrentActionSummary;
                busyReason = string.IsNullOrWhiteSpace(op)
                    ? "Executing Revit MCP operation"
                    : $"Executing: {op}";
            }
            else if (!hasSeenIdling)
            {
                uiState = RevitUiStates.Starting;
                busyReason ??= isAppInit
                    ? "Revit is initializing UI (waiting for first Idling)"
                    : "Revit is starting up";
            }
            else if (uiState == RevitUiStates.Ready || uiState == RevitUiStates.InSketchMode)
            {
                if (mainWindowHandle != IntPtr.Zero && !IsWindowEnabled(mainWindowHandle))
                {
                    uiState = RevitUiStates.ModalActive;
                    busyReason = "A modal dialog is open in Revit";
                }
                else if (mainWindowHandle != IntPtr.Zero && IsWindowUnresponsive(mainWindowHandle))
                {
                    uiState = RevitUiStates.Busy;
                    busyReason = "Revit UI thread is unresponsive (may be opening, creating, saving, or synchronizing a model, starting up, or executing another operation)";
                }
                // No rule on the age of the last Idling: an idle Revit raises none. GetFreshSessionInfo asks
                // Revit for one instead.
            }

            return new RevitSessionInfo
            {
                ProcessId = _processId,
                RevitVersion = _revitVersion,
                PipeName = _pipeName,
                MainWindowHandle = mainWindowHandle.ToInt64(),
                MainWindowTitle = mainWindowTitle,
                ActiveDocumentPath = activeDocPath,
                ActiveDocumentTitle = activeDocTitle,
                ActiveDocumentKey = activeDocKey,
                IsDocumentOpen = isDocOpen,
                OpenDocuments = openDocuments,
                UiState = uiState,
                BusyReason = busyReason,
                LastIdlingUtc = lastIdlingUtc,
                EditMode = editMode,
                StartTimeUtc = _startTimeUtc,
                LastHeartbeatUtc = DateTime.UtcNow
            };
        }
    }
}
