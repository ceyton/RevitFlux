using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Execution;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;

namespace RevitFlux.Plugin;

/// <summary>
/// Runs several tool calls in one pass on the Revit thread, inside one transaction group:
/// one round trip and one undo step. Stops at the first failure; atomic rolls everything back.
/// The reply is a failure whenever any call failed, and names exactly which calls are kept.
/// Every call is checked before any runs.
/// </summary>
[ToolSafety(false, false)]
public sealed class BatchExecuteTool : ICortexTool, ICommandTimeoutTool
{
    public const int MaxCalls = 50;

    private readonly CortexRouter _router;

    public BatchExecuteTool(CortexRouter router) => _router = router;

    public string Name => "batch_execute";
    public string Category => "Meta";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Run several tool calls in one pass and one undo step.";
    public int CommandTimeoutSeconds => 600;

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No active document in session");
        var calls = (input["calls"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();
        if (calls.Count == 0) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "calls needs [{method, params}]");
        if (calls.Count > MaxCalls) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"At most {MaxCalls} calls per batch");
        var atomic = input["atomic"]?.Value<bool>() ?? false;

        // Check every call first, so a bad one late in the list runs nothing.
        var planned = new List<(string name, ICortexTool tool, JObject args)>();
        for (var i = 0; i < calls.Count; i++)
        {
            var name = calls[i]["method"]?.Value<string>() ?? "";
            var args = calls[i]["params"] as JObject ?? new JObject();
            args.Remove("waitSeconds");
            var problem = _router.BatchProblem(name, args, out var tool);
            if (problem != null)
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Call {i + 1} ({name}): {problem}. Nothing was run.");
            planned.Add((name, tool!, args));
        }

        var steps = planned.Select((p, i) => new BatchStep(i, p.name, p.args)).ToList();
        var tools = planned.Select(p => p.tool).ToList();
        var report = CallReport.Current;
        // "Allow the rest of this batch" lasts until the batch ends; the router clears it after the call.
        session.InBatch = true;
        BatchOutcome outcome;
        using (var group = new TransactionGroup(doc, "RevitFlux: Batch"))
        {
            group.Start();
            try
            {
                outcome = BatchRunner.Run(steps, atomic, new RevitUndoGroup(group),
                    step =>
                    {
                        if (report != null) report.Tool = step.Tool;
                        // The shared action path: a call that says success:false is a failed step.
                        return _router.RunInline(step.Tool, (JObject)step.Args.DeepClone(), Core.Execution.ActionOrigin.Batch);
                    },
                    report == null ? null : step => new StepTracker(report.BeginStep(), step, doc));
            }
            finally
            {
                session.InBatch = false;
                session.ApproveAll = false;
                if (report != null) report.Tool = Name;
            }
        }
        return outcome.ToResult();
    }

    /// <summary>Copies a step's verified added and modified ids when the step ends.</summary>
    private sealed class StepTracker : IDisposable
    {
        private readonly CallReport.Step _step;
        private readonly BatchStep _target;
        private readonly Document _doc;

        public StepTracker(CallReport.Step step, BatchStep target, Document doc)
        {
            _step = step;
            _target = target;
            _doc = doc;
        }

        public void Dispose()
        {
            _step.Verify(id => Caching.DocumentChangeWatcher.Exists(_doc, id));
            _target.Added.AddRange(_step.Added);
            _target.Modified.AddRange(_step.Modified);
            _step.Dispose();
        }
    }
}
