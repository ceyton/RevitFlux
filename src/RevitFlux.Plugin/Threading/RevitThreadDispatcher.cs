using System;
using System.Diagnostics;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Threading;
using RevitFlux.Core.Tools;

namespace RevitFlux.Plugin.Threading;

public class RevitThreadDispatcher
{
    private const int RaiseIntervalMs = 1000;
    private readonly ToolRequestQueue _queue;
    private readonly ExternalEvent _externalEvent;
    private readonly string? _journalPath;

    public RevitThreadDispatcher(ToolExecutionHandler handler, ExternalEvent externalEvent, string? journalPath = null)
    {
        _queue = handler.Queue;
        _queue.JobFinished += (request, result) => _jobFinished?.Invoke(request.Id, result);
        _queue.CallStarting = (request, report) =>
        {
            if (IsReadOnly?.Invoke(request.Tool.Name) == true) return;
            if (request.Session.Store.Get<object>("activeDocument") is Autodesk.Revit.DB.Document doc)
                Caching.DocumentChangeWatcher.LoadWarningBaseline(report, doc);
        };
        _queue.CallEnding = (request, report) =>
        {
            if (request.Session.Store.Get<object>("activeDocument") is not Autodesk.Revit.DB.Document doc) return;
            report.Document = DocumentKey(doc);
            if (report.HasChanges) report.Verify(id => Caching.DocumentChangeWatcher.Exists(doc, id));
        };
        // Reads answer for the model in front; anything that can write must still be in the
        // model it was requested for.
        _queue.IsWrite = request => IsReadOnly?.Invoke(request.Tool.Name) != true;
        _queue.Around = (request, execute) =>
        {
            var name = request.Tool.Name;
            if (IsReadOnly?.Invoke(name) == true) return execute();
            if (PreviewPolicy.Resolve(name, request.Input, readOnlyTool: false).Mode != CallMode.Preview) return execute();
            if (request.Session.Store.Get<object>("activeDocument") is not Autodesk.Revit.DB.Document doc) return execute();
            return PreviewSandbox.Run(doc, execute);
        };
        _externalEvent = externalEvent;
        _journalPath = journalPath;
    }

    /// <summary>Tells models apart for the status panel: path when saved, else title.</summary>
    public static string DocumentKey(Autodesk.Revit.DB.Document doc) =>
        string.IsNullOrEmpty(doc.PathName) ? doc.Title : doc.PathName;

    /// <param name="waitMs">When set and shorter than the timeout, stop waiting after this
    /// long and return a job id; the call still runs and get_job_result returns its result.</param>
    public CortexResult<object> Execute(ICortexTool tool, JObject input, CortexSession session,
        int timeoutMs = 120000, int waitMs = -1)
    {
        var request = _queue.Enqueue(tool, input, session);
        var clock = Stopwatch.StartNew();
        var detachAfter = waitMs >= 0 && waitMs < timeoutMs ? waitMs : -1;
        var limit = detachAfter >= 0 ? detachAfter : timeoutMs;

        while (true)
        {
            // Pending is fine: the already-raised event drains the whole queue. Raising
            // again while queued covers an event that fired just before we enqueued.
            if (_queue.GetState(request) == ToolRequestState.Queued)
                _externalEvent.Raise();

            var remaining = limit - clock.ElapsedMilliseconds;
            if (remaining <= 0) break;
            if (request.Wait((int)Math.Min(RaiseIntervalMs, remaining)))
                return Completed(request);
        }

        if (detachAfter >= 0)
        {
            if (!_queue.Detach(request)) return Completed(request);
            var queued = _queue.GetState(request) == ToolRequestState.Queued;
            if (queued) _externalEvent.Raise();
            return CortexResult<object>.Ok(new JObject
            {
                ["jobId"] = request.Id,
                ["status"] = queued ? "queued" : "running",
                ["next"] = "run_tool get_job_result {jobId}"
            });
        }

        switch (_queue.Cancel(request))
        {
            case ToolRequestState.Completed:
                return Completed(request);
            case ToolRequestState.Withdrawn:
                return CortexResult<object>.Fail(CortexErrorCode.Timeout,
                    $"Tool '{tool.Name}' did NOT run: Revit did not become available within {timeoutMs / 1000}s. {Blocker()}",
                    suggestion: "The request was withdrawn, so retrying is safe once Revit is idle.");
            default:
                if (session.AwaitingAnswer)
                    return CortexResult<object>.Fail(CortexErrorCode.Timeout,
                        $"Tool '{tool.Name}' waited {timeoutMs / 1000}s for the user's approval in Revit (job {request.Id}). An approval given now is not used.",
                        suggestion: "Ask the user to close that dialog, then call again with waitSeconds (run_tool): the approval may then take as long as it needs.");
                return CortexResult<object>.Fail(CortexErrorCode.Timeout,
                    $"Tool '{tool.Name}' started but did not finish within {timeoutMs / 1000}s. It keeps running as job {request.Id}.",
                    suggestion: $"Call run_tool get_job_result {{\"jobId\":\"{request.Id}\"}} for its result before retrying. " +
                                "For long work pass waitSeconds to get a job id at once.");
        }
    }

    /// <summary>Tells read-only tools apart: they skip the warning snapshot.</summary>
    public Func<string, bool>? IsReadOnly { get; set; }

    /// <summary>A job the caller stopped waiting for has finished: job id and result.</summary>
    public event Action<string, CortexResult<object>>? JobFinished
    {
        add => _jobFinished += value;
        remove => _jobFinished -= value;
    }
    private Action<string, CortexResult<object>>? _jobFinished;

    /// <summary>Finished jobs not yet reported, for the next reply of any tool.</summary>
    public JArray? TakeFinishedJobs() => _queue.TakeFinished();

    /// <summary>Answers get_job_result without the Revit thread.</summary>
    public CortexResult<object> JobResult(string? jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "jobId is required");
        var state = _queue.Lookup(jobId!.Trim(), out var result, out var tool, out var detached);
        if (state == null)
            return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound,
                $"Unknown job '{jobId}'. Results are kept until read once (a small one is also read when another reply lists it in finishedJobs), for the last 20 jobs.");
        if (state != "done")
        {
            if (state == "queued") _externalEvent.Raise();
            var current = _queue.Current;
            return CortexResult<object>.Ok(new JObject
            {
                ["jobId"] = jobId,
                ["tool"] = tool,
                ["status"] = state,
                ["blockedBy"] = state == "queued" ? Blocker(current) : null,
                // A running job can be waiting on a dialog it raised (TaskDialog, Revit warning).
                ["dialog"] = state == "running" ? JournalProbe.OpenDialog(_journalPath) : null
            });
        }
        if (result == null)
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"Job '{jobId}' finished without a result.");
        if (!result.Success) return result;
        var data = result.Data as JObject ?? JObject.FromObject(result.Data!);
        data["jobId"] = jobId;
        if (!detached) data["completedAfterTimeout"] = true;
        return CortexResult<object>.Ok(data);
    }

    private string Blocker(ToolRequest? current = null)
    {
        current ??= _queue.Current;
        var dialog = JournalProbe.OpenDialog(_journalPath);
        // A running job may itself be waiting on a dialog (a script's TaskDialog, a Revit warning).
        if (current != null)
            return $"Revit is still running '{current.Tool.Name}' (job {current.Id})." +
                   (dialog != null ? $" A Revit dialog is open: \"{dialog}\". Ask the user to answer it." : "");
        return dialog != null
            ? $"A Revit dialog is open: \"{dialog}\". Ask the user to answer it."
            : "Revit is busy, in an edit mode, or showing a dialog.";
    }

    private static CortexResult<object> Completed(ToolRequest request) =>
        request.Result ?? CortexResult<object>.Fail(CortexErrorCode.Unknown, "No result from tool execution");
}
