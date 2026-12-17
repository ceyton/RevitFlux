using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;

namespace RevitFlux.Core.Execution;

/// <summary>The undo boundary around a batch: one Revit transaction group on the host.</summary>
public interface IUndoGroup
{
    /// <summary>Keeps the work as one undo item. False when the host refused.</summary>
    bool Commit();
    /// <summary>Undoes everything in the group. False when the host refused.</summary>
    bool RollBack();
}

/// <summary>What happened to one planned step.</summary>
public enum StepOutcome { NotStarted, Succeeded, Failed, RolledBack }

/// <summary>One planned call and what came of it.</summary>
public sealed class BatchStep
{
    public BatchStep(int index, string tool, JObject args)
    {
        Index = index;
        Tool = tool;
        Args = args;
    }

    public int Index { get; }
    public string Tool { get; }
    public JObject Args { get; }
    public StepOutcome Outcome { get; internal set; } = StepOutcome.NotStarted;
    public CortexResult<object>? Result { get; internal set; }
    /// <summary>Elements this step created and changed (from the host's change events).</summary>
    public List<long> Added { get; } = new List<long>();
    public List<long> Modified { get; } = new List<long>();
}

/// <summary>The outcome of a batch, true to what the model now holds.</summary>
public sealed class BatchOutcome
{
    public List<BatchStep> Steps { get; } = new List<BatchStep>();
    public bool Atomic { get; set; }
    public bool RolledBack { get; set; }
    /// <summary>The undo boundary could not be closed as asked: the model state is unknown.</summary>
    public string? GroupError { get; set; }
    /// <summary>Declared postconditions that failed after the steps ran (checked before the
    /// group closed, so an atomic batch was rolled back).</summary>
    public List<string> Postconditions { get; } = new List<string>();
    public BatchStep? FailedStep => Steps.FirstOrDefault(s => s.Outcome == StepOutcome.Failed);
    /// <summary>Steps whose changes are in the model now. Only these may enter history. None when
    /// the group could not be closed: then what the model holds is unknown.</summary>
    public IEnumerable<BatchStep> Committed => GroupError != null ? Enumerable.Empty<BatchStep>()
        : Steps.Where(s => s.Outcome == StepOutcome.Succeeded);
    public bool AllSucceeded => GroupError == null && Postconditions.Count == 0 && Steps.All(s => s.Outcome == StepOutcome.Succeeded);

    /// <summary>A reply that never claims success for a partial batch.</summary>
    public CortexResult<object> ToResult()
    {
        var rows = new JArray();
        foreach (var s in Steps)
        {
            var row = new JObject { ["call"] = s.Index + 1, ["tool"] = s.Tool, ["outcome"] = Name(s.Outcome) };
            if (s.Result != null)
            {
                if (s.Result.Success) { if (s.Result.Data != null) row["data"] = s.Result.Data as JToken ?? JToken.FromObject(s.Result.Data); }
                else row["error"] = s.Result.Error?.Message;
            }
            if (s.Added.Count > 0) row["addedIds"] = new JArray(s.Added.Take(50));
            rows.Add(row);
        }
        var committed = Committed.Count();
        var body = new JObject
        {
            ["results"] = rows,
            ["committed"] = committed,
            ["of"] = Steps.Count,
        };
        var notStarted = Steps.Count(s => s.Outcome == StepOutcome.NotStarted);
        if (notStarted > 0) body["notStarted"] = notStarted;
        if (RolledBack) body["rolledBack"] = true;
        if (GroupError != null) body["groupError"] = GroupError;
        if (Postconditions.Count > 0) body["postconditions"] = new JArray(Postconditions.Take(20));
        if (AllSucceeded) return CortexResult<object>.Ok(body);

        string message;
        if (GroupError != null) message = $"The batch could not be closed: {GroupError}. Check the model before retrying.";
        else if (Postconditions.Count > 0)
            message = (RolledBack ? "The result did not match the plan, so everything was rolled back: " : "The result does not match the plan: ")
                      + string.Join("; ", Postconditions.Take(3));
        else
        {
            var f = FailedStep!;
            message = RolledBack
                ? $"Call {f.Index + 1} ({f.Tool}) failed: {f.Result?.Error?.Message}. Atomic batch: everything was rolled back, nothing changed."
                : $"Call {f.Index + 1} ({f.Tool}) failed: {f.Result?.Error?.Message}. {committed} call(s) before it are kept; {notStarted} did not run.";
        }
        return CortexResult<object>.Fail(CortexErrorCode.Unknown, message,
            context: body.Properties().ToDictionary(p => p.Name, p => (object)p.Value));
    }

    private static string Name(StepOutcome o) => o switch
    {
        StepOutcome.NotStarted => "not started",
        StepOutcome.RolledBack => "rolled back",
        _ => o.ToString().ToLowerInvariant()
    };

    /// <summary>
    /// The committed steps of a batch reply (success or failure), for history: each
    /// {index, tool, addedIds}. Steps that failed, were rolled back or never ran are absent.
    /// </summary>
    public static List<(int index, string tool, List<long> added)> CommittedFrom(JToken? reply)
    {
        var list = new List<(int, string, List<long>)>();
        if (reply?["results"] is not JArray rows) return list;
        foreach (var row in rows.OfType<JObject>())
        {
            if (row["outcome"]?.Value<string>() != "succeeded" || reply["groupError"] != null) continue;
            var added = (row["addedIds"] as JArray)?.Select(t => t.Value<long>()).ToList() ?? new List<long>();
            list.Add((row["call"]!.Value<int>() - 1, row["tool"]!.Value<string>()!, added));
        }
        return list;
    }
}

/// <summary>
/// Runs planned calls in order inside one undo group. Stops at the first failure (a failed
/// result, a reply whose data says success:false, or an exception). Atomic rolls everything
/// back; otherwise the steps before the failure are kept. Host-independent so the partial and
/// rollback paths are tested without Revit.
/// </summary>
public static class BatchRunner
{
    public delegate CortexResult<object> StepExecutor(BatchStep step);

    /// <param name="track">Opens per-step change tracking (the call report's step) and returns
    /// a callback that copies the step's added and modified ids when the step ends; may be null.</param>
    /// <param name="postcondition">Checks the declared outcome after every step succeeded and
    /// before the group closes; problems roll an atomic batch back.</param>
    public static BatchOutcome Run(IReadOnlyList<BatchStep> steps, bool atomic, IUndoGroup group,
        StepExecutor execute, Func<BatchStep, IDisposable?>? track = null,
        Func<IReadOnlyList<BatchStep>, IReadOnlyList<string>>? postcondition = null)
    {
        var outcome = new BatchOutcome { Atomic = atomic };
        outcome.Steps.AddRange(steps);
        var failed = false;
        try
        {
            foreach (var step in steps)
            {
                CortexResult<object> r;
                using (track?.Invoke(step))
                {
                    try { r = execute(step); }
                    catch (Exception ex) { r = CortexResult<object>.Fail(CortexErrorCode.Unknown, $"{step.Tool} failed: {ex.Message}"); }
                }
                r = ItemFailure(r);
                step.Result = r;
                step.Outcome = r.Success ? StepOutcome.Succeeded : StepOutcome.Failed;
                if (!r.Success) { failed = true; break; }
            }
            if (!failed && postcondition != null)
            {
                IReadOnlyList<string> problems;
                try { problems = postcondition(steps); }
                catch (Exception ex) { problems = new[] { "the check itself failed: " + ex.Message }; }
                if (problems.Count > 0)
                {
                    outcome.Postconditions.AddRange(problems);
                    failed = true;
                }
            }
        }
        finally
        {
            if (failed && atomic)
            {
                if (group.RollBack())
                {
                    outcome.RolledBack = true;
                    foreach (var s in steps.Where(s => s.Outcome == StepOutcome.Succeeded)) s.Outcome = StepOutcome.RolledBack;
                }
                else outcome.GroupError = "Revit refused to roll the batch back";
            }
            else if (!group.Commit())
            {
                outcome.GroupError = "Revit refused to keep the batch";
            }
        }
        return outcome;
    }

    /// <summary>A success whose data reports success:false or failed items is a failure.</summary>
    public static CortexResult<object> ItemFailure(CortexResult<object> r)
    {
        if (!r.Success || r.Data == null) return r;
        JToken? data;
        try { data = r.Data as JToken ?? JToken.FromObject(r.Data); } catch { return r; }
        if (data is not JObject o) return r;
        if (o["success"]?.Type == JTokenType.Boolean && !o["success"]!.Value<bool>())
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, o["error"]?.ToString() ?? o["message"]?.ToString() ?? "The call reported a failure");
        return r;
    }
}
