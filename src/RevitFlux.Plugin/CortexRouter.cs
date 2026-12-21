using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Caching;
using RevitFlux.Core.Discovery;
using RevitFlux.Core.Results;
using RevitFlux.Core.Security;
using RevitFlux.Core.Tasks;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Plugin.Threading;

namespace RevitFlux.Plugin;

public class CortexRouter
{
    private readonly Dictionary<string, ICortexTool> _tools = new();
    private readonly Dictionary<string, ToolSafetyRegistration> _toolSafety =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly CortexSession _session;
    private readonly IDocumentAnalyzer _analyzer;
    private readonly AuditLogger _auditLogger;
    // volatile: set once from OnStartup (UI thread) but read from the socket
    // worker thread inside Route. The cheap guarantee is a full acquire/release
    // barrier so the worker never sees a partially-initialised dispatcher.
    private volatile RevitThreadDispatcher? _dispatcher;

    // UI-thread id, captured when the dispatcher is wired in OnStartup.
    // Used to detect callers that are ALREADY on the UI thread (e.g. WPF
    // button handlers) so we can run the
    // tool inline instead of dispatching via ExternalEvent — which would
    // deadlock because Revit's external-event machinery can only fire when
    // the UI thread is idle, and a UI-thread caller blocked in
    // WaitForCompletion holds it busy until timeout.
    private int _uiThreadId;
    // H27: read on socket worker threads (Route) and written from the WPF UI thread
    // (SetDisabledTools). A mutated HashSet races (Clear/Add visible mid-read). System
    // .Collections.Immutable is unavailable on net48 (R23/R24) without an extra NuGet, so
    // we use copy-on-write: writers build a brand-new HashSet and swap the volatile
    // reference atomically; readers only ever see a fully-built, never-mutated instance.
    private volatile HashSet<string> _disabledTools = new();
    private bool _readOnlyMode;

    /// <summary>
    /// Prefixes that identify read-only (query-only) tools.
    /// Tools matching these prefixes are allowed in read-only mode.
    /// </summary>
    private static readonly string[] ReadOnlyPrefixes = new[]
    {
        "get_", "list_", "find_", "analyze_", "check_",
        "measure_", "audit_", "export_", "say_hello",
        "clash_detection", "lines_per_view_count"
    };

    private sealed class ToolSafetyRegistration
    {
        public ToolSafetyRegistration(bool readOnly, bool destructive, bool declared)
        {
            ReadOnly = readOnly;
            Destructive = destructive;
            Declared = declared;
        }

        public bool ReadOnly { get; }
        public bool Destructive { get; }
        public bool Declared { get; }
    }

    public CortexRouter(CortexSession session, IDocumentAnalyzer analyzer, AuditLogger? auditLogger = null)
    {
        _session = session;
        _analyzer = analyzer;
        _auditLogger = auditLogger ?? new AuditLogger();
    }

    /// <summary>
    /// Scan an assembly for all ICortexTool implementations and register them.
    /// </summary>
    public void RegisterToolsFromAssembly(Assembly assembly)
    {
        var toolTypes = assembly.GetTypes()
            .Where(t => typeof(ICortexTool).IsAssignableFrom(t) && !t.IsInterface && !t.IsAbstract);

        foreach (var type in toolTypes)
        {
            try
            {
                var tool = (ICortexTool)Activator.CreateInstance(type)!;
                RegisterTool(tool, type);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine(
                    $"[RevitFlux] Failed to register tool {type.Name}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Why a call cannot go in a batch_execute, or null. Same gates as a direct call, and no
    /// nested batches, scripts (they must be called directly), job lookups or saves.
    /// </summary>
    public string? BatchProblem(string toolName, JObject input, out ICortexTool? tool) =>
        InlineProblem(toolName, input, Core.Execution.ActionOrigin.Batch, out tool);

    /// <summary>
    /// Runs one tool inside another call (a batch call or a graph node) through the shared
    /// action contract: the same refusals, preview/apply rule and reading of the reply as a
    /// direct call. <paramref name="mode"/> Apply forces a node's recorded dryRun off (a graph
    /// run applies); null keeps the call's own choice (a batch).
    /// </summary>
    public CortexResult<object> RunInline(string toolName, JObject args, Core.Execution.ActionOrigin origin, CallMode? mode = null)
    {
        if (mode is { } m)
        {
            args = PreviewPolicy.ForMode(toolName, args, IsToolReadOnly(toolName), m, out var modeError);
            if (modeError != null) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"{toolName}: {modeError}");
        }
        var problem = InlineProblem(toolName, args, origin, out var tool);
        if (problem != null) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"{toolName}: {problem}");
        // Inline: the batch or graph was checked for its model when it was queued; inner steps
        // are not refused for changes an earlier step made, but never run in another model.
        if (_session.DocumentToken == null && tool!.RequiresDocument)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"{toolName}: no model is open");
        return Core.Execution.ActionContract.Execute(tool!, args, _session);
    }

    private string? InlineProblem(string toolName, JObject input, Core.Execution.ActionOrigin origin, out ICortexTool? tool)
    {
        tool = null;
        if (Core.Execution.ActionContract.Blocked(toolName, input, origin) is { } blocked) return blocked;
        if (!_tools.TryGetValue(toolName, out tool)) return "unknown tool";
        if (_disabledTools.Contains(toolName)) return "tool is disabled in Settings";
        if (tool.IsDynamic && !_session.Capabilities.IsToolEnabled(toolName) && !RefreshCapabilities(toolName)) return "not available for this document";
        if (_readOnlyMode && !IsToolReadOnly(toolName)) return "blocked in read-only mode";
        return PreviewPolicy.Normalize(toolName, input, IsToolReadOnly(toolName)).Error;
    }

    public void RegisterTool(ICortexTool tool)
    {
        RegisterTool(tool, tool.GetType());
    }

    private void RegisterTool(ICortexTool tool, Type toolType)
    {
        _tools[tool.Name] = tool;

        var safety = ResolveToolSafety(tool, toolType);
        _toolSafety[tool.Name] = safety;

        var prefixReadOnly = IsReadOnlyTool(tool.Name);
        if (safety.Declared && safety.ReadOnly != prefixReadOnly)
        {
            System.Diagnostics.Trace.WriteLine(
                $"[RevitFlux] Tool safety mismatch for {tool.Name}: " +
                $"declared ReadOnly={safety.ReadOnly}, prefix ReadOnly={prefixReadOnly}.");
        }
        else if (!safety.Declared)
        {
            System.Diagnostics.Trace.WriteLine(
                $"[RevitFlux] Tool {tool.Name} has no [ToolSafety]; using prefix fallback.");
        }
    }

    private static ToolSafetyRegistration ResolveToolSafety(ICortexTool tool, Type toolType)
    {
        var aware = tool as IToolSafetyAware;
        if (aware != null)
        {
            var info = aware.GetToolSafety();
            return new ToolSafetyRegistration(info.ReadOnly, info.Destructive, declared: true);
        }

        var attribute = (ToolSafetyAttribute?)Attribute.GetCustomAttribute(
            toolType, typeof(ToolSafetyAttribute), inherit: true);
        if (attribute != null)
        {
            return new ToolSafetyRegistration(
                attribute.ReadOnly, attribute.Destructive, declared: true);
        }

        return new ToolSafetyRegistration(
            IsReadOnlyTool(tool.Name), destructive: false, declared: false);
    }

    /// <summary>Calls of this session, for the status panel.</summary>
    public ActivityLog Activity { get; } = new ActivityLog();

    public CortexResult<object> Route(string toolName, JObject input)
    {
        // A status query, not work: kept out of the activity list.
        if (toolName == "get_job_result") return RouteCall(toolName, input);

        var item = Activity.Begin(toolName);
        CortexResult<object>? result = null;
        // Arguments as sent, before a tool can change them: the call may become a graph node.
        var args = Recordable(toolName) ? (JObject)input.DeepClone() : null;
        ActivityLog.Ambient = item;
        try
        {
            result = RouteCall(toolName, input);
            return result;
        }
        finally
        {
            ActivityLog.Ambient = null;
            Activity.End(item, result ?? CortexResult<object>.Fail(CortexErrorCode.Unknown, "The call threw an exception"));
            // A failed batch can still have kept the calls before its failure.
            if (args != null && result != null && (result.Success || toolName == "batch_execute") && item.State != ActivityState.Background)
            {
                try { Record(toolName, args, item, result); }
                catch (Exception ex) { Trace.WriteLine($"[RevitFlux] Recording a call failed: {ex.Message}"); }
            }
        }
    }

    /// <summary>Model-changing calls of this session, for the node canvas and the graph tool.</summary>
    public Core.Graphs.CallHistory History { get; } = new Core.Graphs.CallHistory();

    public bool HasTool(string name) => _tools.ContainsKey(name);

    private bool Recordable(string toolName) =>
        toolName == "batch_execute" || (_tools.ContainsKey(toolName) && !IsToolReadOnly(toolName) && Core.Graphs.CallHistory.Records(toolName));

    private void Record(string toolName, JObject args, ActivityItem item, CortexResult<object> result)
    {
        args.Remove("waitSeconds");
        // Only calls that changed the model: a write tool asked to list or preview is not an operation.
        var detail = item.Detail;
        if (detail == null || detail.AddedCount + detail.ModifiedCount + detail.DeletedCount == 0) return;
        var at = item.StartedUtc;
        if (toolName == "batch_execute")
        {
            // Only the calls whose changes the model kept: not a failed, rolled-back or unstarted one.
            var calls = (args["calls"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();
            foreach (var (index, name, added) in Core.Execution.BatchOutcome.CommittedFrom(BatchReply(result)))
            {
                if (index < 0 || index >= calls.Count || !Recordable(name) || name == "batch_execute") continue;
                var callArgs = calls[index]["params"] as JObject ?? new JObject();
                callArgs.Remove("waitSeconds");
                callArgs.Remove("dryRun");
                History.Add(new Core.Graphs.RecordedCall(name, callArgs, at, added, null, null, detail.Document) { Model = ModelOf() });
            }
            return;
        }
        History.Add(new Core.Graphs.RecordedCall(toolName, args, at, detail.Added, detail.Modified, item.Summary, detail.Document) { Model = ModelOf() });
    }

    private string? ModelOf() => string.IsNullOrEmpty(_session.ModelIdentity) ? null : _session.ModelIdentity;

    /// <summary>The body of a batch reply: its data on success, its error context on failure.</summary>
    internal static JToken? BatchReply(CortexResult<object> result)
    {
        if (result.Success) return result.Data as JToken ?? (result.Data == null ? null : JToken.FromObject(result.Data));
        var context = result.Error?.Context;
        return context == null ? null : JObject.FromObject(context);
    }

    private CortexResult<object> RouteCall(string toolName, JObject input)
    {
        // Answered from the job table without the Revit thread, which may be busy with the job.
        if (toolName == "get_job_result")
            return _dispatcher?.JobResult(input["jobId"]?.ToString())
                ?? CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No dispatcher: jobs need the Revit plugin");

        // waitSeconds is a dispatch option, not a tool argument.
        var waitMs = -1;
        if (input["waitSeconds"] is JToken wait)
        {
            if (wait.Type is JTokenType.Integer or JTokenType.Float) waitMs = (int)(wait.Value<double>() * 1000);
            input.Remove("waitSeconds");
        }

        if (!_tools.TryGetValue(toolName, out var tool))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                $"Tool '{toolName}' not found",
                suggestion: $"Available tools: {string.Join(", ", GetAvailableToolNames())}");

        if (_disabledTools.Contains(toolName))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                $"Tool '{toolName}' is disabled",
                suggestion: "Enable it in RevitFlux RevitFlux Settings > Safety");

        if (tool.RequiresDocument && _session.Store.Get<object>("activeDocument") == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                "No document open in Revit",
                suggestion: "Open a Revit document before using this tool");

        // Read-only mode: block write tools
        if (_readOnlyMode && !IsToolReadOnly(toolName))
            return CortexResult<object>.Fail(CortexErrorCode.PermissionDenied,
                $"Tool '{toolName}' is blocked in read-only mode",
                suggestion: "Disable read-only mode in Settings to allow write operations");

        // Preview or apply is decided here, once, for every route: the tool sees an explicit dryRun.
        var decision = PreviewPolicy.Normalize(toolName, input, IsToolReadOnly(toolName));
        if (decision.Error != null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, decision.Error);

        var stopwatch = Stopwatch.StartNew();
        CortexResult<object> result;

        // Cache lookup for read-only tools that opted into ICacheableTool.
        // On hit, skip the dispatcher entirely — no UI-thread marshal is needed
        // to return a previously-computed value.
        var cacheable = tool as ICacheableTool;
        string? paramHash = null;
        if (cacheable != null)
        {
            paramHash = HashParams(input);
            if (_session.Cache.TryGet(toolName, paramHash, cacheable.CacheScope,
                    _session.DocumentVersion, out var cached, out var cachedBytes))
            {
                stopwatch.Stop();
                _auditLogger.LogWithPerf(toolName, BuildInputSummary(toolName, input),
                    cached.Success, cached.Error?.Code, elementsAffected: 0,
                    durationMs: stopwatch.ElapsedMilliseconds,
                    // The entry's stored estimate: re-serializing the result on every
                    // hit would defeat the point of caching it.
                    responseBytes: cachedBytes,
                    errorMessage: cached.Error?.Message);
                return WithFinishedJobs(cached);
            }
        }

        try
        {
            // Dispatch path:
            //  - From a background thread (socket worker, listener, etc.):
            //    go through ExternalEvent so the tool runs on Revit's UI
            //    thread (Revit API requirement).
            //  - From the UI thread itself (e.g. a WPF button handler): run inline. Going through
            //    ExternalEvent here would deadlock — see _uiThreadId comment.
            bool onUiThread = _dispatcher != null
                && System.Threading.Thread.CurrentThread.ManagedThreadId == _uiThreadId;

            if (_dispatcher != null && !onUiThread)
            {
                var timeoutSeconds = (tool as ICommandTimeoutTool)?.CommandTimeoutSeconds ?? 120;
                result = _dispatcher.Execute(Gated(tool), input, _session, timeoutSeconds * 1000, waitMs);
            }
            else if (onUiThread && !IsToolReadOnly(toolName))
            {
                // The inline path runs on the UI thread but outside a Revit API
                // context: a tool opening a Transaction here would throw inside
                // Revit. Only read-only tools may pass.
                result = CortexResult<object>.Fail(CortexErrorCode.PermissionDenied,
                    $"Tool '{toolName}' cannot run inline on the UI thread outside a Revit API context",
                    suggestion: "Call the tool through the MCP/TCP bridge so it is dispatched via ExternalEvent.");
            }
            else
            {
                result = Gated(tool).Execute(input, _session);
            }
        }
        finally
        {
            // Reset only the per-batch "Yes to All" flag after each tool. AutoMode
            // ("Auto") must persist across tool calls until the user clicks Stop Auto
            // or the document is reinitialized — calling ResetApproveAll() here would
            // clear AutoMode too and re-prompt on every subsequent destructive op.
            _session.ApproveAll = false;
        }

        // One serialization serves both the audit byte count and the cache entry's
        // estimate — Set used to re-serialize the same result a second time.
        var responseBytes = EstimateResponseBytes(result);

        // Only cache successful results. Failures must always re-execute so a
        // transient error doesn't get stuck in the cache.
        if (cacheable != null && paramHash != null && result.Success)
        {
            _session.Cache.Set(toolName, paramHash, cacheable.CacheScope,
                _session.DocumentVersion, result, knownBytes: responseBytes);
        }

        stopwatch.Stop();

        // Audit log (schema v2): every invocation, with duration and response size.
        // send_code_to_revit also gets a code snapshot (truncated) + SHA-256 hash.
        var inputSummary = BuildInputSummary(toolName, input);
        string? codeSnippet = null;
        string? codeHash = null;
        if (toolName == "send_code_to_revit")
        {
            var code = input["code"]?.Value<string>();
            if (!string.IsNullOrEmpty(code))
            {
                codeSnippet = code!.Length <= 500 ? code : code.Substring(0, 500);
                codeHash = ComputeSha256(code!);
            }
        }

        _auditLogger.LogWithPerf(toolName, inputSummary, result.Success,
            result.Error?.Code, elementsAffected: 0,
            durationMs: stopwatch.ElapsedMilliseconds,
            responseBytes: responseBytes,
            codeSnippet: codeSnippet,
            codeHash: codeHash,
            errorMessage: result.Error?.Message);

        return WithFinishedJobs(result);
    }

    /// <summary>Jobs that finished in the background ride along with the next reply, so the
    /// model hears of them without polling. Added after caching: they belong to this moment.</summary>
    private CortexResult<object> WithFinishedJobs(CortexResult<object> result)
    {
        var finished = _dispatcher?.TakeFinishedJobs();
        return finished == null ? result
            : CortexResult<object>.WithFields(result, new JObject { ["finishedJobs"] = finished });
    }

    private static long EstimateResponseBytes(CortexResult<object> result)
    {
        try
        {
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(result);
            return Encoding.UTF8.GetByteCount(json);
        }
        catch
        {
            return 0;
        }
    }

    private static string ComputeSha256(string input)
    {
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
        var sb = new StringBuilder(bytes.Length * 2);
        foreach (var b in bytes) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }

    /// <summary>
    /// Canonical SHA-256 of a tool's input. Keys are sorted recursively and
    /// the JSON is emitted without whitespace, so calls that differ only in
    /// key order or formatting hit the same cache entry.
    /// </summary>
    internal static string HashParams(JObject input)
    {
        // Emit the canonical JSON directly (object keys sorted recursively, no whitespace)
        // instead of building a parallel sorted JToken tree and deep-cloning every leaf.
        // The byte output is identical to the previous Canonicalize(...).ToString(Formatting.None),
        // so cache keys are unchanged (locked by CortexRouterHashStabilityTests).
        var sw = new System.IO.StringWriter(new StringBuilder(256),
            System.Globalization.CultureInfo.InvariantCulture);
        using (var writer = new JsonTextWriter(sw) { Formatting = Formatting.None })
        {
            WriteCanonical(writer, input);
        }
        return ComputeSha256(sw.ToString());
    }

    private static void WriteCanonical(JsonTextWriter writer, JToken token)
    {
        switch (token.Type)
        {
            case JTokenType.Object:
                writer.WriteStartObject();
                foreach (var prop in ((JObject)token).Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(prop.Name);
                    WriteCanonical(writer, prop.Value);
                }
                writer.WriteEndObject();
                break;
            case JTokenType.Array:
                writer.WriteStartArray();
                foreach (var item in (JArray)token)
                    WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            default:
                token.WriteTo(writer);
                break;
        }
    }

    /// <summary>
    /// Determines if a tool is read-only (query-only) based on naming convention.
    /// </summary>
    public static bool IsReadOnlyTool(string toolName)
    {
        foreach (var prefix in ReadOnlyPrefixes)
        {
            if (toolName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public bool IsToolReadOnly(string toolName)
    {
        return _toolSafety.TryGetValue(toolName, out var safety)
            ? safety.ReadOnly
            : IsReadOnlyTool(toolName);
    }

    public bool IsToolDestructive(string toolName)
    {
        return _toolSafety.TryGetValue(toolName, out var safety) && safety.Destructive;
    }

    public bool ReadOnlyMode
    {
        get => _readOnlyMode;
        set => _readOnlyMode = value;
    }

    private static string BuildInputSummary(string toolName, JObject input)
    {
        if (input == null || !input.HasValues) return "(no params)";

        var parts = new List<string>(input.Count);
        foreach (var prop in input.Properties())
        {
            parts.Add($"{prop.Name}={FormatValue(prop.Name, prop.Value)}");
        }

        return parts.Count > 0 ? string.Join(", ", parts) : "(no params)";
    }

    private static string FormatValue(string name, JToken token)
    {
        // send_code_to_revit and similar tools pass large C# snippets — log
        // length only, never the body.
        if (token.Type == JTokenType.String &&
            (name == "code" || name == "snippet"))
        {
            return $"({token.ToString().Length} chars)";
        }

        switch (token.Type)
        {
            case JTokenType.Null:
            case JTokenType.Undefined:
                return "null";
            case JTokenType.Array:
                var arr = (JArray)token;
                return $"[{arr.Count} items]";
            case JTokenType.Object:
                return token.ToString(Newtonsoft.Json.Formatting.None);
            case JTokenType.String:
                var s = token.ToString();
                return s.Length > 80 ? s.Substring(0, 80) + "..." : s;
            default:
                return token.ToString();
        }
    }

    public void SetDispatcher(RevitThreadDispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        dispatcher.JobFinished += Activity.JobFinished;
        dispatcher.IsReadOnly = IsToolReadOnly;
        // SetDispatcher is called from OnStartup on the Revit UI thread, so
        // capturing here gives us the right id to compare against in Route.
        _uiThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;
    }

    /// <summary>
    /// The model can gain a link, worksets or rooms while it is open, after its features were read.
    /// Reads them again; call on the Revit thread. True when the tool is available now.
    /// </summary>
    private bool RefreshCapabilities(string toolName)
    {
        var document = _session.Store.Get<object>("activeDocument");
        if (document == null) return false;
        var caps = new DocumentCapabilities();
        _analyzer.Analyze(document, caps);
        _session.UpdateCapabilities(caps);
        return caps.IsToolEnabled(toolName);
    }

    /// <summary>A tool the model did not support when last read is checked again as it runs, on the Revit thread.</summary>
    private ICortexTool Gated(ICortexTool tool) =>
        tool.IsDynamic && !_session.Capabilities.IsToolEnabled(tool.Name) ? new GatedTool(this, tool) : tool;

    private sealed class GatedTool : ICortexTool
    {
        private readonly CortexRouter _router;
        private readonly ICortexTool _tool;
        public GatedTool(CortexRouter router, ICortexTool tool) { _router = router; _tool = tool; }
        public string Name => _tool.Name;
        public string Category => _tool.Category;
        public bool RequiresDocument => _tool.RequiresDocument;
        public bool IsDynamic => _tool.IsDynamic;
        public string Description => _tool.Description;
        public CortexResult<object> Execute(JObject input, CortexSession session) => _router.RefreshCapabilities(Name)
            ? _tool.Execute(input, session)
            : CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                $"Tool '{Name}' is not available for this document",
                suggestion: "The model lacks what this tool works on (e.g. linked models, worksets, phases)");
    }

    public void OnDocumentChanged(object document, string? locale = null)
    {
        var caps = new DocumentCapabilities();
        _analyzer.Analyze(document, caps);

        _session.Reinitialize(caps, locale ?? "en");
        _session.Store.Set("activeDocument", document);
        _session.DocumentToken = DocumentTokens.TokenOf(document);
        var (identity, viewId) = DescribeDocument?.Invoke(document) ?? ("", null);
        _session.ModelIdentity = identity;
        _session.ActiveViewId = viewId;
        // Delegations bound to the previous model end here.
        _session.Authority.ScopeChanged(_session.CurrentScope());
    }

    /// <summary>The active document closed: nothing may be bound to it any more.</summary>
    public void OnDocumentClosed(object document)
    {
        var token = DocumentTokens.TokenOf(document);
        var wasActive = _session.DocumentToken != null && token == _session.DocumentToken;
        DocumentTokens.Closed(document);
        // An unsaved model's memory lives as long as the model is open.
        Core.Memory.ProjectMemory.Shared.DropSession(Core.Memory.ProjectIdentityRegistry.SessionKey(token));
        Core.Index.ModelIndexRegistry.Shared.Closed(token);
        if (!wasActive) return;
        _session.DocumentToken = null;
        _session.ActiveViewId = null;
        _session.Authority.ScopeChanged(null);
    }

    /// <summary>Opaque per-open-document tokens: a copy with the same title or path never shares one.</summary>
    public DocumentTokenTable DocumentTokens { get; } = new DocumentTokenTable((a, b) => a.Equals(b));

/// <summary>Reads a document's durable identity and active view (set by the plugin, which
    /// knows Revit types; the router stays loadable without RevitAPI).</summary>
    public Func<object, (string identity, long? viewId)>? DescribeDocument { get; set; }

    public IReadOnlyList<string> GetAvailableToolNames()
    {
        return _tools.Values
            .Where(t => !_disabledTools.Contains(t.Name))
            .Where(t => !t.IsDynamic || _session.Capabilities.IsToolEnabled(t.Name))
            .Select(t => t.Name)
            .OrderBy(n => n)
            .ToList();
    }

    public int TotalToolCount => _tools.Count;

    /// <summary>
    /// Returns all registered tools with their name, category, description, and enabled state.
    /// </summary>
    public IReadOnlyList<(string Name, string Category, string Description, bool IsEnabled)> GetAllToolInfo()
    {
        return _tools.Values
            .OrderBy(t => t.Category)
            .ThenBy(t => t.Name)
            .Select(t => (t.Name, t.Category, t.Description, !_disabledTools.Contains(t.Name)))
            .ToList();
    }

    public void SetDisabledTools(IEnumerable<string> toolNames)
    {
        // H27: build a new set, then swap the reference atomically — readers never observe
        // a Clear/Add window.
        _disabledTools = new HashSet<string>(toolNames);
    }

    public IReadOnlyCollection<string> DisabledTools => _disabledTools;
}
