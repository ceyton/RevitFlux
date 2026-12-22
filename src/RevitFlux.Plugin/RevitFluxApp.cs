using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using RevitFlux.Core.Session;
using RevitFlux.Plugin.Caching;
using RevitFlux.Plugin.Communication;
using RevitFlux.Plugin.Discovery;
using RevitFlux.Plugin.Threading;
using RevitFlux.Plugin.UI;
using System;
using System.Reflection;

namespace RevitFlux.Plugin;

public class RevitFluxApp : IExternalApplication
{
    private SocketService? _socketService;
    private CortexRouter? _router;
    private CortexSession? _session;
    private DocumentChangeWatcher? _cacheWatcher;
    private UIApplication? _uiApplication;
    private int _port = 8090;
    private Autodesk.Revit.UI.PushButton? _connectButton;
    private ExternalEvent? _toggleEvent;
    private ExternalEvent? _selectEvent;
    private readonly UI.SelectElementsHandler _selectHandler = new UI.SelectElementsHandler();
    private ExternalEvent? _pickEvent;
    private readonly Graphs.PickHandler _pickHandler = new Graphs.PickHandler();
    private UI.StatusPanelHost? _statusPanel;
    private Graphs.GraphCanvasHost? _canvas;
    private Graphs.GraphTool? _graphTool;
    private System.Windows.Threading.Dispatcher? _revitDispatcher;
    private string _revitVersion = "";

    public static RevitFluxApp? Instance { get; private set; }

    /// <summary>
    /// Fired on the calling thread whenever the server starts, stops, or crashes.
    /// Subscribers must marshal to the UI thread themselves if needed.
    /// </summary>
    public event Action? ServiceStateChanged;

    /// <summary>
    /// True while the service runs. A TCP probe is no longer a test: with several Revits only the
    /// first holds the port (a probe would reach that one), the others serve on their pipe.
    /// </summary>
    public bool IsServiceRunning => _socketService?.IsRunning == true;

    private static string? JournalPath(UIControlledApplication application)
    {
        try { return application.ControlledApplication.RecordingJournalFilename; }
        catch { return null; }
    }

    /// <summary>The TCP port in use, 0 while running on the pipe only (another Revit holds it).</summary>
    public int Port => _socketService?.IsRunning == true ? _socketService.TcpPort ?? 0 : _port;
    public UIApplication? UiApplication => _uiApplication;
    public CortexRouter? Router => _router;
    public CortexSession? Session => _session;

    public Result OnStartup(UIControlledApplication application)
    {
        Instance = this;
        _revitDispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        try { _revitVersion = application.ControlledApplication.VersionNumber; } catch { }

        // Roslyn (send_code_to_revit, net8+) needs Microsoft.CodeAnalysis 4.12 plus its
        // System.Collections.Immutable / System.Reflection.Metadata 8.0 dependencies.
        // Revit loads every add-in into ONE shared AssemblyLoadContext and does not probe
        // our plugin folder for these, so a sibling add-in's older copy (or the missing
        // 8.0 deps) breaks the bind with "Could not load Microsoft.CodeAnalysis 4.12.0.0".
        // Serve our own bundled copies from the plugin folder so they always win.
        AppDomain.CurrentDomain.AssemblyResolve += ResolveBundledDependency;

        try
        {
            // Create ribbon panel
            CreateRibbonPanel(application);

            // Initialize session, router, and tools
            var store = new SessionStore();
            _session = new CortexSession(store);
            _session.ConfirmAction = (action, count, desc) =>
                ConfirmationHelper.Confirm(action, count, desc, _session);
            _session.CriticalConfirmAction = ConfirmationHelper.ConfirmCritical;
            // Keyed writes run once, also across a crash (unknown outcomes are kept to reconcile).
            _session.Journal = new Core.Tasks.OutcomeJournal(Core.Tasks.OutcomeJournal.DefaultFile);
            _session.AutoModeChanged += OnAutoModeChanged;
            _session.AutoModeActivity += () => _statusPanel?.Refresh();
            _session.Authority.Changed += OnDelegationChanged;
            var analyzer = new DocumentAnalyzer();

            _router = new CortexRouter(_session, analyzer);
            _router.DescribeDocument = Threading.DocumentScope.Describe;
            var tokens = _router.DocumentTokens;
            Threading.DocumentScope.TokenOf = doc => tokens.TokenOf(doc);

            var toolsAssembly = LoadToolsAssembly();
            if (toolsAssembly != null)
            {
                _router.RegisterToolsFromAssembly(toolsAssembly);
            }
            _router.RegisterTool(new BatchExecuteTool(_router));
            _graphTool = new Graphs.GraphTool(_router);
            _router.RegisterTool(_graphTool);
            _router.RegisterTool(new Graphs.WidgetTool(_graphTool));
            _canvas = new Graphs.GraphCanvasHost(new CanvasActions(this), () => UI.RevitSettingsHost.IsRevitDark);
            Graphs.GraphTool.Canvas = _canvas;

            // Create thread dispatcher for Revit main thread execution
            var executionHandler = new ToolExecutionHandler();
            var externalEvent = ExternalEvent.Create(executionHandler);
            executionHandler.RaiseAgain = () => externalEvent.Raise();
            var dispatcher = new RevitThreadDispatcher(executionHandler, externalEvent, JournalPath(application));
            _router.SetDispatcher(dispatcher);

            // Load disabled tools, read-only mode, and port from settings
            LoadDisabledTools();
            LoadReadOnlyMode();
            LoadPort();

            _toggleEvent = ExternalEvent.Create(new UI.ToggleServiceHandler());
            _selectEvent = ExternalEvent.Create(_selectHandler);
            _pickEvent = ExternalEvent.Create(_pickHandler);

            // Create socket service but do NOT start automatically
            _socketService = new SocketService(_router, _port, instanceFolder: Core.Security.InstanceFile.DefaultFolder,
                version: _revitVersion);

            // Listen for document events
            application.ControlledApplication.DocumentOpened += OnDocumentOpened;
            application.ControlledApplication.DocumentClosing += OnDocumentClosing;
            application.DialogBoxShowing += OnDialogBoxShowing;

            // Subscribe the tool-result cache to model-change events. The watcher
            // bumps DocumentVersion and drops Document/Transaction entries so
            // cached reads can never outlive the model state they describe.
            _cacheWatcher = new DocumentChangeWatcher(_session, doc => _router?.DocumentTokens.Find(doc));
            _cacheWatcher.Attach(application.ControlledApplication);

            // Capture UIApplication when Revit is idle (needed for ViewActivated hook)
            application.Idling += OnIdling;

            System.Diagnostics.Trace.WriteLine(
                $"[RevitFlux] Started. {_router.TotalToolCount} tools registered.");

            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[RevitFlux] Startup failed: {ex}");
            return Result.Failed;
        }
    }

    /// <summary>
    /// A Revit dialog during a RevitFlux call: answered when the model declared an answer
    /// (dialog_answers), otherwise left to the user. Either way the call's reply lists it.
    /// Dialogs outside RevitFlux calls are never touched.
    /// </summary>
    private void OnDialogBoxShowing(object? sender, Autodesk.Revit.UI.Events.DialogBoxShowingEventArgs e)
    {
        try
        {
            var report = CallReport.Current;
            if (report == null || _session == null || ConfirmationHelper.ShowingOwnDialog) return;
            var text = e switch
            {
                Autodesk.Revit.UI.Events.TaskDialogShowingEventArgs t => t.Message,
                Autodesk.Revit.UI.Events.MessageBoxShowingEventArgs m => m.Message,
                _ => null
            };
            if (_session.Dialogs.TryAnswer(e.DialogId, text, System.DateTime.UtcNow, out var code, out var answer))
                report.AddDialog(e.DialogId, text, e.OverrideResult(code) ? answer : answer + " (refused by Revit)");
            else
                report.AddDialog(e.DialogId, text, null);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[RevitFlux] Dialog hook failed: {ex.Message}");
        }
    }

    public Result OnShutdown(UIControlledApplication application)
    {
        try
        {
            if (_session != null)
            {
                _session.AutoModeChanged -= OnAutoModeChanged;
                _session.Authority.Changed -= OnDelegationChanged;
            }
            _socketService?.Stop();
            _statusPanel?.Shutdown();
            _canvas?.Shutdown();
            Graphs.GraphTool.Canvas = null;
            application.ControlledApplication.DocumentOpened -= OnDocumentOpened;
            application.ControlledApplication.DocumentClosing -= OnDocumentClosing;
            application.DialogBoxShowing -= OnDialogBoxShowing;
            application.Idling -= OnIdling;
            if (_uiApplication != null)
            {
                _uiApplication.ViewActivated -= OnViewActivated;
                _uiApplication.SelectionChanged -= OnSelectionChanged;
            }

            _cacheWatcher?.Dispose();
            _cacheWatcher = null;

            // Delete all TEMP scripts generated during this session
            CleanupTempScripts();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[RevitFlux] Shutdown error: {ex.Message}");
        }
        return Result.Succeeded;
    }

    public void StartService(Document? activeDocument = null)
    {
        if (_socketService != null && !_socketService.IsRunning)
        {
            // Initialize session with active document if available
            if (activeDocument != null && _router != null)
            {
                var locale = LocaleDetector.Detect(activeDocument);
                _router.OnDocumentChanged(activeDocument, locale);
                // Re-store UIApplication after session reinitialize (needed by send_code_to_revit)
                if (_uiApplication != null)
                    _session?.Store.Set("uiApplication", _uiApplication);
                System.Diagnostics.Trace.WriteLine(
                    $"[RevitFlux] Session initialized with document: {activeDocument.Title}, locale: {locale}");
            }

            if (activeDocument != null) _socketService.DocumentTitle = activeDocument.Title;
            // A new connection: requests bound to the previous one never run on this one.
            _session?.BumpConnectionGeneration();
            _socketService.Start();

            UpdateConnectionButtonIcon();
            _statusPanel?.SetService(true, Port);
            ServiceStateChanged?.Invoke();
        }
    }

    /// <summary>Asks Revit to switch the service. Safe from a modeless window.</summary>
    public void RequestToggle() => _toggleEvent?.Raise();

    public void StopService()
    {
        _socketService?.Stop();
        // Approving without asking never outlives the connection it was given for.
        if (_session != null)
        {
            _session.AutoMode = false;
            _session.Authority.RevokeAll("RevitFlux was turned off");
            _session.BumpConnectionGeneration();
        }
        UpdateConnectionButtonIcon();
        _statusPanel?.SetService(false, Port);
        ServiceStateChanged?.Invoke();
    }

    /// <summary>
    /// Shows the floating status panel. Revit's UI thread only: it reads Revit's theme and
    /// main window. The panel itself runs on its own thread.
    /// </summary>
    public void ShowStatusPanel()
    {
        try
        {
            if (_statusPanel == null)
            {
                var owner = _uiApplication?.MainWindowHandle ?? System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
                _statusPanel = new UI.StatusPanelHost(_router!.Activity, new StatusActions(this), owner,
                    UI.RevitSettingsHost.IsRevitDark);
            }
            _statusPanel.SetService(_socketService?.IsRunning == true, Port);
            _statusPanel.Show();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[RevitFlux] Could not show the status panel: {ex.Message}");
        }
    }

    /// <summary>Shows the node canvas. Any thread.</summary>
    public void ShowCanvas() => _canvas?.Show(null);

    /// <summary>What the canvas asks of the add-in, called on the canvas thread.</summary>
    private sealed class CanvasActions : Graphs.IGraphActions
    {
        private readonly RevitFluxApp _app;
        public CanvasActions(RevitFluxApp app) => _app = app;

        public Core.Graphs.CallHistory History => _app._router!.History;
        public Core.Graphs.GraphStore Store => _app._graphTool!.Store;

        public System.Collections.Generic.IReadOnlyList<string> ToolNames() =>
            System.Linq.Enumerable.ToList(System.Linq.Enumerable.Where(_app._router!.GetAvailableToolNames(),
                n => !_app._router.IsToolReadOnly(n) && Core.Graphs.CallHistory.Records(n) && n != "send_code_to_revit"));

        public System.Collections.Generic.IReadOnlyList<string> ReadToolNames() =>
            System.Linq.Enumerable.ToList(System.Linq.Enumerable.Where(_app._router!.GetAvailableToolNames(),
                n => _app._router.IsToolReadOnly(n) && Core.Graphs.CallHistory.Records(n)));

        public void Pick(Graphs.PickMode mode, Action<Graphs.PickResult> done)
        {
            _app._pickHandler.Set(mode, done);
            if (_app._pickEvent?.Raise() is not ExternalEventRequest.Accepted and not ExternalEventRequest.Pending)
                done(Graphs.PickResult.Fail("Revit is busy. Finish what is going on there and try again."));
        }

        public Newtonsoft.Json.Linq.JObject Apply(Core.Graphs.FluxGraph graph, string key,
            System.Collections.Generic.IReadOnlyCollection<string> muted, Newtonsoft.Json.Linq.JArray? resolve)
        {
            var input = new Newtonsoft.Json.Linq.JObject
            {
                ["action"] = "apply",
                ["graph"] = Newtonsoft.Json.Linq.JObject.FromObject(graph),
                ["key"] = key,
                ["muted"] = new Newtonsoft.Json.Linq.JArray(muted)
            };
            if (resolve != null) input["resolve"] = resolve;
            var result = _app._router!.Route("graph", input);
            if (result.Success)
                return result.Data as Newtonsoft.Json.Linq.JObject
                       ?? Newtonsoft.Json.Linq.JObject.FromObject(result.Data!);
            return new Newtonsoft.Json.Linq.JObject
            {
                ["success"] = false,
                ["error"] = result.Error?.Message ?? "The run failed",
                ["rolledBack"] = result.Error?.Code != Core.Results.CortexErrorCode.Timeout
            };
        }

        public void Keep(Core.Graphs.FluxGraph graph) => _app._router!.Route("graph", new Newtonsoft.Json.Linq.JObject
        {
            ["action"] = "keep",
            ["graph"] = Newtonsoft.Json.Linq.JObject.FromObject(graph)
        });

        public void Select(System.Collections.Generic.IReadOnlyList<long> ids, Action<string> done)
        {
            _app._selectHandler.Set(ids, true, null, done);
            if (_app._selectEvent?.Raise() is not ExternalEventRequest.Accepted and not ExternalEventRequest.Pending)
                done("Revit is busy. Try again in a moment.");
        }
    }

    /// <summary>The panel's buttons, called on the panel's thread.</summary>
    private sealed class StatusActions : UI.IStatusActions
    {
        private readonly RevitFluxApp _app;
        public StatusActions(RevitFluxApp app) => _app = app;

        // ExternalEvent.Raise is safe from any thread.
        public void ToggleService() => _app.RequestToggle();

        public UI.AutoApproveState AutoApprove => _app._session is { AutoMode: true } s
            ? new UI.AutoApproveState(true, s.AutoApproved, s.AutoModeSinceUtc)
            : default;

        public void StopAutoApprove()
        {
            if (_app._session != null) _app._session.AutoMode = false;
        }

        // Authority is thread-safe; the panel reads and stops delegations directly.
        public (string Title, string Detail)? Delegation =>
            _app._session == null ? null : Core.Tasks.DelegationActions.Banner(_app._session.Authority);

        public void StopDelegation() => _app._session?.Authority.RevokeAll("stopped from the status panel");

        public void SelectElements(System.Collections.Generic.IReadOnlyList<long> ids, bool zoom, string? document, Action<string> done)
        {
            _app._selectHandler.Set(ids, zoom, document, done);
            if (_app._selectEvent?.Raise() is not ExternalEventRequest.Accepted and not ExternalEventRequest.Pending)
                done("Revit is busy. Try again in a moment.");
        }

        public void OpenSettings() => _app._revitDispatcher?.BeginInvoke(new Action(() =>
        {
            var owner = _app._uiApplication?.MainWindowHandle ?? System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
            Commands.OpenSettings.ShowWindow(_app, _app._revitVersion, owner);
        }));
    }

    private void UpdateConnectionButtonIcon()
    {
        if (_connectButton == null) return;
        bool active = IsServiceRunning;
        _connectButton.Image = IconFactory.CreateConnectionIcon(16, active);
        _connectButton.LargeImage = IconFactory.CreateConnectionIcon(32, active);
        _connectButton.ToolTip = active
            ? (Port > 0 ? $"RevitFlux running on port {Port} — click to stop" : "RevitFlux running (pipe) — click to stop")
            : "Start RevitFlux server";
    }

    /// <summary>
    /// Auto mode turned on or off (any thread). The status panel shows it with a Stop button;
    /// it is shown when Auto mode turns on, even if the user had hidden it.
    /// </summary>
    private void OnAutoModeChanged(bool active)
    {
        _statusPanel?.Refresh();
        if (active) _revitDispatcher?.BeginInvoke(new Action(ShowStatusPanel));
    }

    /// <summary>A delegation started, ended or was used (any thread). Shown like Auto mode:
    /// while one is in force the panel shows it with Stop.</summary>
    private void OnDelegationChanged()
    {
        _statusPanel?.Refresh();
        if (_session?.Authority.Active().Count > 0) _revitDispatcher?.BeginInvoke(new Action(ShowStatusPanel));
    }

    private void CreateRibbonPanel(UIControlledApplication application)
    {
        const string tabName = "RevitFlux";
        application.CreateRibbonTab(tabName);
        RibbonPanel panel = application.CreateRibbonPanel(tabName, "AI Assistant");
        string assemblyLocation = Assembly.GetExecutingAssembly().Location;

        // Connection toggle button
        var connectBtnData = new PushButtonData(
            "ID_REVITFLUX_TOGGLE", "RevitFlux\r\nSwitch",
            assemblyLocation, "RevitFlux.Plugin.Commands.ToggleConnection");
        connectBtnData.ToolTip = "Start RevitFlux server";
        connectBtnData.Image = IconFactory.CreateConnectionIcon(16, false);
        connectBtnData.LargeImage = IconFactory.CreateConnectionIcon(32, false);
        _connectButton = panel.AddItem(connectBtnData) as Autodesk.Revit.UI.PushButton;

        // Live status panel
        var statusBtn = new PushButtonData(
            "ID_REVITFLUX_STATUS", "Status",
            assemblyLocation, "RevitFlux.Plugin.Commands.ShowStatus");
        statusBtn.ToolTip = "Show the RevitFlux status panel: connection, the current call and recent calls";
        statusBtn.Image = IconFactory.CreateStatusIcon(16);
        statusBtn.LargeImage = IconFactory.CreateStatusIcon(32);
        panel.AddItem(statusBtn);

        // Node canvas
        var canvasBtn = new PushButtonData(
            "ID_REVITFLUX_CANVAS", "Canvas",
            assemblyLocation, "RevitFlux.Plugin.Commands.ShowCanvas");
        canvasBtn.ToolTip = "Turn what the assistant did into nodes you can edit, drive with sliders and run again";
        canvasBtn.Image = IconFactory.CreateCanvasIcon(16);
        canvasBtn.LargeImage = IconFactory.CreateCanvasIcon(32);
        panel.AddItem(canvasBtn);

        // Settings button
        var settingsBtn = new PushButtonData(
            "ID_REVITFLUX_SETTINGS", "Settings",
            assemblyLocation, "RevitFlux.Plugin.Commands.OpenSettings");
        settingsBtn.ToolTip = "RevitFlux settings";
        settingsBtn.Image = IconFactory.CreateSettingsIcon(16);
        settingsBtn.LargeImage = IconFactory.CreateSettingsIcon(32);
        panel.AddItem(settingsBtn);
    }

    private void OnDocumentOpened(object? sender, DocumentOpenedEventArgs args)
    {
        var doc = args.Document;
        // Linked and background documents must not replace the one the user works in;
        // ViewActivated follows real switches.
        if (doc == null || doc.IsLinked || ActiveDocument != null) return;

        var locale = LocaleDetector.Detect(doc);
        _router!.OnDocumentChanged(doc, locale);
        if (_socketService != null) _socketService.DocumentTitle = doc.Title;

        // Re-store UIApplication after session reinitialize (needed by send_code_to_revit)
        if (_uiApplication != null)
            _session?.Store.Set("uiApplication", _uiApplication);

        System.Diagnostics.Trace.WriteLine(
            $"[RevitFlux] Document opened. Locale: {locale}, " +
            $"Capabilities: {_router!.GetAvailableToolNames().Count} tools available");
    }

    private Document? ActiveDocument => _session?.Store.Get<object>("activeDocument") as Document;

    private void OnDocumentClosing(object? sender, DocumentClosingEventArgs args)
    {
        try
        {
            // Its token ends with it; nothing queued for it may run in another model.
            _router?.OnDocumentClosed(args.Document);
            // A family or other background document closing must not stop the service.
            var active = ActiveDocument;
            if (active != null && !active.Equals(args.Document)) return;

            // Stop the TCP server to prevent stale commands reaching a different document
            if (_socketService != null && _socketService.IsRunning)
            {
                _socketService.Stop();
                UpdateConnectionButtonIcon();
                _statusPanel?.SetService(false, Port);
                ServiceStateChanged?.Invoke();
                System.Diagnostics.Trace.WriteLine(
                    "[RevitFlux] Server stopped: document closing");
            }

            // Clear session state (store, capabilities, locale). Reinitialize also turns
            // AutoMode off; the status panel follows through AutoModeChanged.
            _session?.Reinitialize(new Core.Discovery.DocumentCapabilities(), "en");

            System.Diagnostics.Trace.WriteLine(
                "[RevitFlux] Session reset: document closing");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine(
                $"[RevitFlux] Error on document closing: {ex.Message}");
        }
    }

    /// <summary>
    /// One short slice of model-index work (about 25 ms) while Revit is idle, for the active
    /// model only and only once a tool built its index. Asks for the next idle call at once
    /// while work is left, so the index catches up without making Revit feel slow.
    /// </summary>
    private void OnSelectionChanged(object? sender, Autodesk.Revit.UI.Events.SelectionChangedEventArgs e) =>
        _session?.BumpSelectionVersion();

    private void RefreshIndex(Autodesk.Revit.UI.Events.IdlingEventArgs e)
    {
        try
        {
            var token = _session?.DocumentToken;
            if (token == null) return;
            if (Core.Index.ModelIndexRegistry.Shared.RefreshIdle(token)) e.SetRaiseWithoutDelay();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[RevitFlux] Index slice failed: {ex.Message}");
        }
    }

    private void OnIdling(object? sender, Autodesk.Revit.UI.Events.IdlingEventArgs e)
    {
        RefreshIndex(e);
        if (_uiApplication != null) return;
        _uiApplication = sender as UIApplication;

        // Hook ViewActivated to detect document switches
        if (_uiApplication != null)
        {
            _uiApplication.ViewActivated += OnViewActivated;
            // A write that acts on the selection is refused when the selection moved on while it waited.
            _uiApplication.SelectionChanged += OnSelectionChanged;

            // Store UIApplication in session for send_code_to_revit
            _session?.Store.Set("uiApplication", _uiApplication);

            // If a document is already open, initialize the session now
            var doc = _uiApplication.ActiveUIDocument?.Document;
            if (doc != null && _router != null &&
                _session?.Store.Get<object>("activeDocument") == null)
            {
                var locale = LocaleDetector.Detect(doc);
                _router.OnDocumentChanged(doc, locale);
                System.Diagnostics.Trace.WriteLine(
                    $"[RevitFlux] Session initialized from Idling: {doc.Title}, locale: {locale}");
            }
        }
    }

    private void OnViewActivated(object? sender, ViewActivatedEventArgs e)
    {
        var doc = e.CurrentActiveView?.Document;
        if (doc == null || _router == null) return;
        // Plans that depend on the view see the switch.
        if (_session != null) _session.ActiveViewId = Threading.DocumentScope.ActiveViewOf(doc);

        // Only update if document changed
        var currentDoc = _session?.Store.Get<object>("activeDocument");
        if (currentDoc != doc)
        {
            var locale = LocaleDetector.Detect(doc);
            _router.OnDocumentChanged(doc, locale);
            if (_socketService != null) _socketService.DocumentTitle = doc.Title;
            // Re-store UIApplication after session reinitialize (needed by send_code_to_revit)
            if (_uiApplication != null)
                _session?.Store.Set("uiApplication", _uiApplication);
            System.Diagnostics.Trace.WriteLine(
                $"[RevitFlux] Document switched: {doc.Title}, locale: {locale}");
        }
    }

    private void LoadPort()
    {
        try
        {
            string settingsPath = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".revitflux", "settings.json");
            if (System.IO.File.Exists(settingsPath))
            {
                var json = System.IO.File.ReadAllText(settingsPath);
                var settings = Newtonsoft.Json.JsonConvert.DeserializeObject<
                    Newtonsoft.Json.Linq.JObject>(json);
                var port = settings?["Port"]?.ToObject<int>();
                if (port.HasValue && port.Value > 0 && port.Value <= 65535)
                {
                    _port = port.Value;
                    System.Diagnostics.Trace.WriteLine(
                        $"[RevitFlux] Port configured: {_port}");
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine(
                $"[RevitFlux] Could not load port setting: {ex.Message}");
        }
    }

    private void LoadReadOnlyMode()
    {
        try
        {
            string settingsPath = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".revitflux", "settings.json");
            if (System.IO.File.Exists(settingsPath))
            {
                var json = System.IO.File.ReadAllText(settingsPath);
                var settings = Newtonsoft.Json.JsonConvert.DeserializeObject<
                    Newtonsoft.Json.Linq.JObject>(json);
                var readOnly = settings?["ReadOnlyMode"]?.ToObject<bool>() ?? false;
                _router!.ReadOnlyMode = readOnly;
                if (readOnly)
                    System.Diagnostics.Trace.WriteLine("[RevitFlux] Read-only mode is ON");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine(
                $"[RevitFlux] Could not load read-only setting: {ex.Message}");
        }
    }

    private void LoadDisabledTools()
    {
        try
        {
            string settingsPath = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".revitflux", "settings.json");
            if (System.IO.File.Exists(settingsPath))
            {
                var json = System.IO.File.ReadAllText(settingsPath);
                var settings = Newtonsoft.Json.JsonConvert.DeserializeObject<
                    Newtonsoft.Json.Linq.JObject>(json);
                var disabled = settings?["DisabledTools"]?
                    .ToObject<string[]>() ?? Array.Empty<string>();
                _router!.SetDisabledTools(disabled);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine(
                $"[RevitFlux] Could not load disabled tools: {ex.Message}");
        }
    }

    private static void CleanupTempScripts()
    {
        var scriptsFolder = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".revitflux", "scripts");
        if (!System.IO.Directory.Exists(scriptsFolder)) return;
        foreach (var file in System.IO.Directory.GetFiles(scriptsFolder, "*.cs"))
        {
            try
            {
                using var reader = new System.IO.StreamReader(file);
                var firstLine = reader.ReadLine() ?? "";
                if (firstLine.TrimStart().StartsWith("// TEMP", StringComparison.OrdinalIgnoreCase))
                    System.IO.File.Delete(file);
            }
            catch { }
        }
    }

    private Assembly? LoadToolsAssembly()
    {
        try
        {
            var pluginDir = System.IO.Path.GetDirectoryName(
                Assembly.GetExecutingAssembly().Location)!;
            var toolsPath = System.IO.Path.Combine(pluginDir, "RevitFlux.Tools.dll");
            return Assembly.LoadFrom(toolsPath);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine(
                $"[RevitFlux] Could not load Tools assembly: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Resolves Roslyn (Microsoft.CodeAnalysis*) and its System.Collections.Immutable /
    /// System.Reflection.Metadata 8.0 dependencies from the plugin's own folder. Revit's
    /// shared AssemblyLoadContext does not probe our folder for these, so without this a
    /// sibling add-in's older copy can win the bind (or the 8.0 deps go unfound), which
    /// breaks send_code_to_revit's Roslyn compiler on Revit 2025+.
    /// Scoped to the Roslyn dependency graph so it never hijacks Revit or other add-ins.
    /// </summary>
    private static Assembly? ResolveBundledDependency(object? sender, ResolveEventArgs args)
    {
        var requested = new AssemblyName(args.Name).Name;
        if (string.IsNullOrEmpty(requested))
            return null;

        bool wanted = requested.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal)
            || requested == "System.Collections.Immutable"
            || requested == "System.Reflection.Metadata";
        if (!wanted)
            return null;

        try
        {
            var dir = System.IO.Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            if (dir == null)
                return null;
            var candidate = System.IO.Path.Combine(dir, requested + ".dll");
            return System.IO.File.Exists(candidate) ? Assembly.LoadFrom(candidate) : null;
        }
        catch
        {
            return null;
        }
    }
}
