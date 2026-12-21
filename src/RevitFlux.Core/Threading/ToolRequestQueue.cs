using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;

namespace RevitFlux.Core.Threading;

public enum ToolRequestState { Queued, Running, Completed, Withdrawn, Abandoned }

/// <summary>One tool call. Owns its result and completion signal, so requests cannot
/// overwrite each other's outcome.</summary>
public sealed class ToolRequest
{
    internal ToolRequest(ICortexTool tool, JObject input, CortexSession session, string id)
    {
        Id = id;
        Tool = tool;
        Input = input;
        Session = session;
    }

    /// <summary>Job id, used by get_job_result once the caller stopped waiting.</summary>
    public string Id { get; }
    public ICortexTool Tool { get; }
    public JObject Input { get; }
    public CortexSession Session { get; }
    /// <summary>Where the request was made (instance, connection, document). Checked again on
    /// the Revit thread: a write never runs in a model other than the one it was asked for.</summary>
    public Tasks.ScopeToken? Scope { get; internal set; }
    /// <summary>The caller's idempotency key (taken out of the arguments): a write with the same
    /// key runs once; a resend gets the first outcome.</summary>
    public string? IdempotencyKey { get; internal set; }
    /// <summary>What the write depends on beyond its model (selection, active view, revision).</summary>
    public Tasks.ScopeDependency DependsOn { get; internal set; } = Tasks.ScopeDependency.Document;
    /// <summary>The revision the caller planned against (ifRevision, taken out of the arguments).</summary>
    public long? ExpectedRevision { get; internal set; }
    /// <summary>ifRevision was not a whole number: the request is refused before it runs.</summary>
    internal string? ArgumentProblem { get; set; }
    public CortexResult<object>? Result { get; internal set; }
    internal ToolRequestState State = ToolRequestState.Queued;
    /// <summary>The caller chose not to wait (waitSeconds); the request still runs and its
    /// result is kept for get_job_result.</summary>
    internal bool Detached;
    internal DateTime FinishedUtc;
    /// <summary>Stopwatch timestamp at enqueue, for the queue wait.</summary>
    internal long EnqueuedAt;
    /// <summary>Its completion was already told to the caller in another reply.</summary>
    internal bool Announced;
    // Not disposed explicitly: an abandoned request may still be signalled later.
    internal readonly ManualResetEvent Done = new ManualResetEvent(false);
    /// <summary>The status panel's row for this call, if any.</summary>
    internal ActivityItem? Activity;

    public bool Wait(int milliseconds) => Done.WaitOne(milliseconds);
}

/// <summary>
/// FIFO of tool calls: socket threads enqueue, the Revit thread drains.
/// Revit-free so the timeout races can be unit tested.
/// </summary>
public sealed class ToolRequestQueue
{
    private readonly object _lock = new object();
    private readonly Queue<ToolRequest> _queue = new Queue<ToolRequest>();
    private readonly Action<ToolRequest, CortexResult<object>>? _completedAfterTimeout;
    // Requests the caller stopped waiting for, by id, so their outcome can still be read.
    private readonly Dictionary<string, ToolRequest> _jobs = new Dictionary<string, ToolRequest>();
    private const int MaxJobs = 20;
    // Per process, not per queue: a queue made again (Reinitialize) never reuses a job id or task key.
    private static int _counter;
    private ToolRequest? _current;

    /// <summary>Calls that may wait at once; one more is refused at once (nothing runs) so a
    /// runaway client cannot grow the queue without bound.</summary>
    public const int MaxQueued = 64;

    /// <summary>How long one Drain may keep the Revit thread before handing it back to Revit
    /// (between calls, never inside one). Waiting callers raise the event again.</summary>
    public int SliceMs { get; set; } = 500;

    /// <summary>Calls refused because the queue was full (since start).</summary>
    public int Refused { get; private set; }

    /// <summary>Where measured calls go; null keeps none (tests). The plugin sets MetricsLog.Record.</summary>
    public Action<Metrics.CallMetric>? Measured { get; set; }

    /// <summary>A request the caller stopped waiting for (detached or timed out) has finished.
    /// Raised on the Revit thread.</summary>
    public event Action<ToolRequest, CortexResult<object>>? JobFinished;

    /// <summary>Runs on the Revit thread right before a tool, with its fresh report: the plugin
    /// records the warnings the model already has, before the tool can add any.</summary>
    public Action<ToolRequest, CallReport>? CallStarting { get; set; }

    /// <summary>Runs on the Revit thread right after a tool: the plugin checks the reported
    /// changes against the model.</summary>
    public Action<ToolRequest, CallReport>? CallEnding { get; set; }

    /// <summary>Wraps the tool's execution on the Revit thread: the plugin runs previews inside
    /// an undo boundary that is always rolled back. Null runs the tool directly.</summary>
    public Func<ToolRequest, Func<CortexResult<object>>, CortexResult<object>>? Around { get; set; }

    /// <summary>Whether a request writes to the model (the plugin's read-only list). Writes whose
    /// scope moved on between enqueue and run are refused; unknown = treated as a write.</summary>
    public Func<ToolRequest, bool>? IsWrite { get; set; }

    /// <summary>Why the request may no longer run in the current scope; null when it may.</summary>
    /// <remarks>
    /// Reads always run. Writes never run in another model, Revit or connection. A write that
    /// acts on the selection or the active view is refused when that moved on while it waited;
    /// one sent with ifRevision is refused when the model changed since. Previews are only
    /// checked for the model: they change nothing.
    /// </remarks>
    public string? ScopeProblem(ToolRequest request)
    {
        if (request.ArgumentProblem != null) return request.ArgumentProblem;
        if (IsWrite != null && !IsWrite(request)) return null;
        var preview = PreviewPolicy.Resolve(request.Tool.Name, request.Input, readOnlyTool: false).Mode == CallMode.Preview;
        var on = preview ? Tasks.ScopeDependency.Document : request.DependsOn;
        return Execution.ActionContract.ScopeProblem(request.Scope, request.Session.CurrentScope(), on,
            preview ? null : request.ExpectedRevision, request.Session.ModelRevision);
    }

    public ToolRequestQueue(Action<ToolRequest, CortexResult<object>>? completedAfterTimeout = null)
    {
        _completedAfterTimeout = completedAfterTimeout;
    }

    public ToolRequest Enqueue(ICortexTool tool, JObject input, CortexSession session)
    {
        var request = new ToolRequest(tool, input, session, "j" + System.Threading.Interlocked.Increment(ref _counter))
        {
            Activity = ActivityLog.Ambient,
            Scope = session.CurrentScope(),
            IdempotencyKey = TakeKey(input)
        };
        request.ArgumentProblem = Execution.ActionContract.TakeExpectedRevision(input, out var expected);
        request.ExpectedRevision = expected;
        request.DependsOn = Execution.ActionContract.DependenciesOf(tool.Name, input)
            | (expected != null ? Tasks.ScopeDependency.Revision : Tasks.ScopeDependency.None);
        request.EnqueuedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_lock)
        {
            var waiting = _queue.Count(r => r.State == ToolRequestState.Queued);
            if (waiting < MaxQueued)
            {
                _queue.Enqueue(request);
                return request;
            }
            Refused++;
            request.Result = CortexResult<object>.Fail(CortexErrorCode.Timeout,
                $"Revit is busy: {waiting} calls are waiting. '{tool.Name}' did NOT run.",
                suggestion: "Wait for the running calls (get_job_result), then send it again; batch_execute runs many changes as one call.");
            request.State = ToolRequestState.Completed;
            request.FinishedUtc = DateTime.UtcNow;
        }
        request.Done.Set();
        return request;
    }

    private static string? TakeKey(JObject input)
    {
        if (input["idempotencyKey"] is not JToken k) return null;
        input.Remove("idempotencyKey");
        var key = k.Type == JTokenType.String ? k.Value<string>()?.Trim() : null;
        return string.IsNullOrEmpty(key) ? null : key;
    }

    /// <summary>
    /// Checks the outcome journal for a keyed write. Returns the answer when the call must not
    /// run (already done, different arguments, or an unknown earlier outcome); null to run it,
    /// with <paramref name="key"/> set when the outcome is to be recorded.
    /// </summary>
    private CortexResult<object>? Admit(ToolRequest request, out string? key)
    {
        key = null;
        var journal = request.Session.Journal;
        if (request.IdempotencyKey == null || journal == null) return null;
        if (IsWrite != null && !IsWrite(request)) return null; // reads are always safe to repeat
        if (PreviewPolicy.Resolve(request.Tool.Name, request.Input, readOnlyTool: false).Mode == CallMode.Preview) return null;
        var digest = ArgsDigest(request.Input);
        var admission = journal.Begin(request.IdempotencyKey, request.Tool.Name, digest,
            request.Scope?.DocumentToken ?? "", request.Id, out var existing);
        switch (admission)
        {
            case Tasks.JournalAdmission.Run:
                key = request.IdempotencyKey;
                return null;
            case Tasks.JournalAdmission.Replay:
                return CortexResult<object>.Ok(new JObject
                {
                    ["replayed"] = true,
                    ["idempotencyKey"] = existing!.Key,
                    ["outcome"] = existing.State.ToString(),
                    ["summary"] = existing.Summary,
                    ["finished"] = existing.FinishedUtc?.ToString("o"),
                    ["result"] = existing.Result,
                    ["note"] = "Already done with this key: nothing ran again."
                });
            case Tasks.JournalAdmission.Conflict:
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                    $"idempotencyKey '{request.IdempotencyKey}' was already used for {existing!.Tool} with other arguments. Nothing ran.",
                    suggestion: "Use a new key for a different change.");
            default:
                return CortexResult<object>.Fail(CortexErrorCode.PermissionDenied,
                    $"The earlier call with idempotencyKey '{request.IdempotencyKey}' has no known outcome ({existing!.Summary ?? existing.State.ToString()}). Nothing ran.",
                    suggestion: "Check the model for its result, then settle it: write_outcomes reconcile {key, state, note}.",
                    context: new Dictionary<string, object> { ["outcome"] = "Unknown", ["tool"] = existing.Tool, ["started"] = existing.StartedUtc.ToString("o") });
        }
    }

    /// <summary>
    /// The task steps every write gets, where the tool did not record its own: scope, preview,
    /// run, check (the changes were found in the model at call end) and what was kept after a
    /// failure. Reads get none.
    /// </summary>
    private void NoteSteps(ToolRequest request, CallReport report, CortexResult<object> result, string? scopeProblem, bool journalAnswered)
    {
        var write = IsWrite?.Invoke(request) ?? true;
        if (!write && report.TaskSteps.Count == 0) return;
        var error = result.Error?.Message ?? "failed";
        if (scopeProblem != null)
        {
            report.NoteStep(Tasks.TaskStage.Resolve, Tasks.StepState.Failed, scopeProblem);
            return;
        }
        if (journalAnswered)
        {
            report.NoteStep(Tasks.TaskStage.Execute, Tasks.StepState.Skipped,
                result.Success ? "already done with this key: nothing ran again" : error);
            return;
        }
        if (!write) return;
        // Declined or refused: nothing ran, and the approval step already says why.
        if (report.TaskSteps.Any(s => s.Stage == Tasks.TaskStage.Authorize && s.State == Tasks.StepState.Failed)) return;
        var preview = PreviewPolicy.Resolve(request.Tool.Name, request.Input, readOnlyTool: false).Mode == CallMode.Preview;
        if (preview)
        {
            if (!report.HasTaskStep(Tasks.TaskStage.Preview))
                report.NoteStep(Tasks.TaskStage.Preview, result.Success ? Tasks.StepState.Done : Tasks.StepState.Failed,
                    result.Success ? "previewed: nothing changed" : error);
            return;
        }
        if (!report.HasTaskStep(Tasks.TaskStage.Execute))
            report.NoteStep(Tasks.TaskStage.Execute, result.Success ? Tasks.StepState.Done : Tasks.StepState.Failed,
                result.Success ? Summary(result) ?? "done" : error);
        var changes = report.ChangeSummary();
        if (result.Success && changes != null && !report.HasTaskStep(Tasks.TaskStage.Verify))
            report.NoteStep(Tasks.TaskStage.Verify, Tasks.StepState.Done, "the changes are in the model at the end");
        if (!result.Success && changes != null && !report.HasTaskStep(Tasks.TaskStage.Recover))
            report.NoteStep(Tasks.TaskStage.Recover, Tasks.StepState.Failed, "kept after the failure: " + changes + ". Check them, or undo in Revit");
    }

    private static string? Summary(CortexResult<object> result)
    {
        try
        {
            var text = result.Data is JObject o ? o["summary"]?.ToString() : null;
            return string.IsNullOrEmpty(text) ? null : text!.Length > 160 ? text.Substring(0, 157) + "…" : text;
        }
        catch { return null; }
    }

    private static void FinishJournal(ToolRequest request, string key, CortexResult<object> result)
    {
        var journal = request.Session.Journal!;
        JToken? data = null;
        try { data = result.Data == null ? null : JToken.FromObject(result.Data); } catch { }
        if (result.Success)
        {
            journal.Finish(key, Tasks.OutcomeState.Committed, (data as JObject)?["summary"]?.ToString(), data);
            return;
        }
        // A failed batch may have kept earlier steps (non-atomic): partial, not "not run".
        var committed = result.Error?.Context != null && result.Error.Context.TryGetValue("committed", out var c)
            && c is System.Collections.IEnumerable list && list.Cast<object>().Any();
        journal.Finish(key, committed ? Tasks.OutcomeState.Partial : Tasks.OutcomeState.NotRun, result.Error?.Message,
            committed ? JToken.FromObject(result.Error!.Context!) : null);
    }

    private static string ArgsDigest(JObject input)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var bytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(Canonical(input).ToString(Newtonsoft.Json.Formatting.None)));
        return string.Concat(bytes.Take(12).Select(b => b.ToString("x2")));
    }

    private static JToken Canonical(JToken t) => t switch
    {
        JObject o => new JObject(o.Properties().OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => new JProperty(p.Name, Canonical(p.Value)))),
        JArray a => new JArray(a.Select(Canonical)),
        _ => t.DeepClone()
    };

    public ToolRequestState GetState(ToolRequest request)
    {
        lock (_lock) return request.State;
    }

    /// <summary>
    /// Stop waiting for a request. Withdrawn means it never started and never will;
    /// Abandoned means it is running now; Completed means the result is available.
    /// </summary>
    public ToolRequestState Cancel(ToolRequest request)
    {
        lock (_lock)
        {
            if (request.State == ToolRequestState.Queued) request.State = ToolRequestState.Withdrawn;
            else if (request.State == ToolRequestState.Running)
            {
                request.State = ToolRequestState.Abandoned;
                Remember(request);
            }
            return request.State;
        }
    }

    /// <summary>
    /// Stop waiting but let the request run (queued or running). Returns false when it has
    /// already completed, so the caller can return its result instead.
    /// </summary>
    public bool Detach(ToolRequest request)
    {
        lock (_lock)
        {
            if (request.State == ToolRequestState.Completed) return false;
            request.Detached = true;
            Remember(request);
            return true;
        }
    }

    /// <summary>The request running on the Revit thread now, if any.</summary>
    public ToolRequest? Current
    {
        get { lock (_lock) return _current; }
    }

    /// <summary>
    /// State of a job: "queued", "running", "done" (with its result), or null when the id is
    /// unknown. A finished job is forgotten after it is read.
    /// </summary>
    public string? Lookup(string id, out CortexResult<object>? result, out string? tool) =>
        Lookup(id, out result, out tool, out _);

    /// <param name="detached">True when the caller chose not to wait (waitSeconds), false after a timeout.</param>
    public string? Lookup(string id, out CortexResult<object>? result, out string? tool, out bool detached)
    {
        result = null;
        tool = null;
        detached = false;
        lock (_lock)
        {
            if (!_jobs.TryGetValue(id, out var r)) return null;
            tool = r.Tool.Name;
            detached = r.Detached;
            if (r.FinishedUtc == default)
                return r.State == ToolRequestState.Queued ? "queued" : "running";
            result = r.Result;
            _jobs.Remove(id);
            return "done";
        }
    }

    /// <summary>
    /// Jobs that finished since the caller last heard of them, each reported once, so the model
    /// does not have to poll get_job_result. A result up to <paramref name="maxChars"/> is handed
    /// over and forgotten; a larger one stays for get_job_result. Null when there is nothing new.
    /// </summary>
    public JArray? TakeFinished(int maxChars = 2000)
    {
        JArray? list = null;
        lock (_lock)
        {
            foreach (var r in _jobs.Values.Where(r => r.FinishedUtc != default && !r.Announced).OrderBy(r => r.FinishedUtc).ToList())
            {
                r.Announced = true;
                var item = new JObject { ["jobId"] = r.Id, ["tool"] = r.Tool.Name };
                JToken? result = null;
                // A success hands over its data alone; a failure keeps its error.
                try { result = r.Result == null ? null : r.Result.Success ? (r.Result.Data == null ? JValue.CreateNull() : JToken.FromObject(r.Result.Data)) : JToken.FromObject(r.Result); } catch { }
                if (result != null && result.ToString(Newtonsoft.Json.Formatting.None).Length <= maxChars)
                {
                    item["result"] = result;
                    _jobs.Remove(r.Id);
                }
                else
                {
                    item["success"] = r.Result?.Success;
                    item["next"] = "run_tool get_job_result {jobId}";
                }
                (list ??= new JArray()).Add(item);
            }
        }
        return list;
    }

    private void Remember(ToolRequest request)
    {
        _jobs[request.Id] = request;
        if (_jobs.Count <= MaxJobs) return;
        // Drop the oldest finished job; unfinished ones are kept.
        string? oldest = null;
        var when = DateTime.MaxValue;
        foreach (var kv in _jobs)
        {
            if (kv.Value.FinishedUtc != default && kv.Value.FinishedUtc < when)
            {
                when = kv.Value.FinishedUtc;
                oldest = kv.Key;
            }
        }
        if (oldest != null) _jobs.Remove(oldest);
    }

    /// <summary>
    /// Runs queued requests on the Revit thread, oldest first, until the queue is empty or
    /// <see cref="SliceMs"/> has passed (checked between calls). Returns true when requests are
    /// left: raise the event again so Revit can repaint and take input in between.
    /// </summary>
    public bool Drain()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var ran = 0;
        while (true)
        {
            ToolRequest request;
            lock (_lock)
            {
                if (_queue.Count == 0) return false;
                if (ran > 0 && clock.ElapsedMilliseconds >= SliceMs) return _queue.Any(r => r.State == ToolRequestState.Queued);
                request = _queue.Dequeue();
                if (request.State != ToolRequestState.Queued) continue;
                request.State = ToolRequestState.Running;
                _current = request;
            }
            try { Run(request); }
            finally { lock (_lock) _current = null; }
            ran++;
        }
    }

    private void Run(ToolRequest request)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var memoryBefore = Measured != null ? GC.GetTotalMemory(false) : 0;
        CortexResult<object> result;
        var previous = request.Session.IsExecutionAbandoned;
        request.Session.IsExecutionAbandoned = () => GetState(request) == ToolRequestState.Abandoned;
        var report = CallReport.Begin();
        report.Tool = request.Tool.Name;
        try { CallStarting?.Invoke(request, report); } catch { /* extra; never block the call */ }
        var ran = System.Diagnostics.Stopwatch.GetTimestamp();
        string? journalKey = null;
        string? scopeProblem = null;
        var journalAnswered = false;
        try
        {
            scopeProblem = ScopeProblem(request);
            CortexResult<object> Execute() => request.Tool.Execute(request.Input, request.Session);
            if (scopeProblem != null)
                result = CortexResult<object>.Fail(request.ArgumentProblem != null ? CortexErrorCode.InvalidInput : CortexErrorCode.PermissionDenied, scopeProblem);
            else if (Admit(request, out journalKey) is { } answered)
            {
                result = answered;
                journalAnswered = true;
            }
            else
            {
                // A preview's changes are rolled back: they never move the model revision.
                var preview = PreviewPolicy.Resolve(request.Tool.Name, request.Input, readOnlyTool: false).Mode == CallMode.Preview;
                var wasPreview = request.Session.InPreview;
                request.Session.InPreview = wasPreview || preview;
                try { result = Around != null ? Around(request, Execute) : Execute(); }
                finally { request.Session.InPreview = wasPreview; }
            }
        }
        catch (Exception ex)
        {
            result = CortexResult<object>.Fail(CortexErrorCode.Unknown, $"Unhandled exception: {ex.Message}");
        }
        finally
        {
            request.Session.IsExecutionAbandoned = previous;
        }
        // Tools reply "cancelled by user" to every refused confirmation; this one was not a no.
        if (report.AnswerTooLate && !result.Success && result.Error?.Code == CortexErrorCode.Cancelled)
            result = CortexResult<object>.Fail(CortexErrorCode.Timeout,
                $"The approval for '{request.Tool.Name}' came after the call had timed out, so it was not used and the change was not made.",
                suggestion: "Call it again with waitSeconds (run_tool): the approval may then take as long as it needs.",
                context: result.Error.Context);
        if (journalKey != null) FinishJournal(request, journalKey, result);
        var ending = System.Diagnostics.Stopwatch.GetTimestamp();
        try { CallEnding?.Invoke(request, report); } catch { /* extra; never lose the result */ }
        Measure(request, report, result, started, ran, ending, memoryBefore);
        NoteSteps(request, report, result, scopeProblem, journalAnswered);
        var trail = report.TaskSteps.Count > 0 ? request.Session.Trail.Append(report.TaskKey ?? request.Id, report.TaskSteps) : null;
        if (request.Activity != null)
        {
            var detail = report.ToDetail(trail);
            if (!detail.IsEmpty) request.Activity.Detail = detail;
        }
        result = Attach(result, CallReport.End(), request.Session.ModelRevision);

        bool abandoned, detached;
        lock (_lock)
        {
            abandoned = request.State == ToolRequestState.Abandoned;
            detached = request.Detached;
            // Kept for get_job_result in every case; the waiting caller reads it too.
            request.Result = result;
            request.FinishedUtc = DateTime.UtcNow;
            if (!abandoned) request.State = ToolRequestState.Completed;
        }
        request.Done.Set();
        if (abandoned)
        {
            try { _completedAfterTimeout?.Invoke(request, result); } catch { }
        }
        if (abandoned || detached)
        {
            try { JobFinished?.Invoke(request, result); } catch { }
        }
    }

    private static long Ms(long from, long to) => (to - from) * 1000 / System.Diagnostics.Stopwatch.Frequency;

    /// <summary>Anonymized timing of one call: queue wait, warning baseline (start), the tool
    /// (run), change check (end), the tool's own phases, memory and change count.</summary>
    private void Measure(ToolRequest request, CallReport report, CortexResult<object> result, long started, long ran, long ending, long memoryBefore)
    {
        if (Measured == null) return;
        try
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var phases = new Dictionary<string, long>(StringComparer.Ordinal)
            {
                ["queue"] = Ms(request.EnqueuedAt, started),
                ["start"] = Ms(started, ran),
                ["run"] = Ms(ran, ending),
                ["end"] = Ms(ending, now)
            };
            if (report.Phases != null) foreach (var p in report.Phases) phases[Metrics.MetricsLog.SafeTool(p.Key)] = p.Value;
            var write = IsWrite?.Invoke(request) ?? true;
            var mode = !write ? "read" : PreviewPolicy.Resolve(request.Tool.Name, request.Input, readOnlyTool: false).Mode == CallMode.Preview ? "preview" : "apply";
            Measured(new Metrics.CallMetric
            {
                Source = "revit", Tool = request.Tool.Name, Action = Metrics.MetricsLog.SafeAction(request.Input["action"]), Mode = mode,
                Ok = result.Success, Code = result.Success ? null : result.Error?.Code.ToString(),
                Ms = Ms(started, now), Phases = phases,
                MemoryKb = (GC.GetTotalMemory(false) - memoryBefore) / 1024,
                Changed = report.ChangeCount > 0 ? report.ChangeCount : (int?)null
            });
        }
        catch { /* measuring never breaks a call */ }
    }

    /// <summary>
    /// Adds the call's warnings and changes to its result: to the data of a success, to the
    /// error context of a failure (a script can commit some work and then fail). A result
    /// that is not a JSON object is returned unchanged.
    /// </summary>
    internal static CortexResult<object> Attach(CortexResult<object> result, CallReport? report, long? revision = null)
    {
        if (report == null || report.IsEmpty) return result;
        var extra = new JObject();
        report.WriteTo(extra);
        // The model's revision after a change: a later write can say ifRevision to run only on this state.
        if (revision != null && extra["modelChanges"] is JObject changes) changes["revision"] = revision;
        return CortexResult<object>.WithFields(result, extra);
    }
}
