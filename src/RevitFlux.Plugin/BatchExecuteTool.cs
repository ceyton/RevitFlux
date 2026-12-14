using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;

namespace RevitFlux.Plugin;

/// <summary>
/// Runs several tool calls in one pass on the Revit thread, inside one transaction group:
/// one round trip and one undo step. Stops at the first failure; atomic rolls everything back.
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

        var results = new JArray();
        var failed = false;
        using var group = new TransactionGroup(doc, "RevitFlux: Batch");
        group.Start();
        // "Allow the rest of this batch" lasts until the batch ends; the router clears it after the call.
        session.InBatch = true;
        var report = CallReport.Current;
        try
        {
            foreach (var (name, tool, args) in planned)
            {
                if (report != null) report.Tool = name;
                CortexResult<object> r;
                try { r = tool.Execute((JObject)args.DeepClone(), session); }
                catch (Exception ex) { r = CortexResult<object>.Fail(CortexErrorCode.Unknown, $"{name} failed: {ex.Message}"); }

                var row = new JObject { ["tool"] = name, ["success"] = r.Success };
                if (r.Success) { if (r.Data != null) row["data"] = r.Data as JToken ?? JToken.FromObject(r.Data); }
                else row["error"] = JToken.FromObject(r.Error!);
                results.Add(row);
                if (!r.Success) { failed = true; break; }
            }
        }
        finally
        {
            session.InBatch = false;
            session.ApproveAll = false;
            if (report != null) report.Tool = Name;
            if (group.HasStarted() && !group.HasEnded())
            {
                if (failed && atomic) group.RollBack();
                else group.Assimilate();
            }
        }

        var result = new JObject { ["results"] = results, ["completed"] = results.Count(r => r["success"]!.Value<bool>()), ["of"] = planned.Count };
        if (failed) result["stoppedAt"] = results.Count;
        if (failed && atomic) result["rolledBack"] = true;
        return CortexResult<object>.Ok(result);
    }
}
