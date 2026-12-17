using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace RevitFlux.Core.Memory;

/// <summary>
/// A task that changed the model and was checked afterwards: what it read (inputs), what it
/// made (outputs), each as UniqueId → fingerprint at that moment. A later session compares them
/// with the model now: inputs that changed mean the work may be out of date; outputs that changed
/// were edited by someone and must be kept; missing ones were deleted.
/// </summary>
public sealed class VerifiedRun
{
    [JsonProperty("id")] public string Id { get; set; } = "";
    [JsonProperty("task")] public string Task { get; set; } = "";
    [JsonProperty("summary")] public string Summary { get; set; } = "";
    [JsonProperty("at")] public DateTime At { get; set; }
    /// <summary>The view (UniqueId) and its name then, for the reply.</summary>
    [JsonProperty("view", NullValueHandling = NullValueHandling.Ignore)] public string? View { get; set; }
    [JsonProperty("viewName", NullValueHandling = NullValueHandling.Ignore)] public string? ViewName { get; set; }
    [JsonProperty("decisions", NullValueHandling = NullValueHandling.Ignore)] public List<int>? Decisions { get; set; }
    [JsonProperty("inputs")] public Dictionary<string, string> Inputs { get; set; } = new Dictionary<string, string>();
    [JsonProperty("outputs")] public Dictionary<string, string> Outputs { get; set; } = new Dictionary<string, string>();
    /// <summary>How to run it again (tool and arguments without ids of this session).</summary>
    [JsonProperty("rerun", NullValueHandling = NullValueHandling.Ignore)] public string? Rerun { get; set; }
}

public sealed class RunChanges
{
    public VerifiedRun Run { get; set; } = null!;
    public List<string> ChangedInputs { get; } = new List<string>();
    public List<string> MissingInputs { get; } = new List<string>();
    /// <summary>Outputs someone changed after the run: keep them.</summary>
    public List<string> EditedOutputs { get; } = new List<string>();
    public List<string> MissingOutputs { get; } = new List<string>();
    /// <summary>Elements not checked (the read stopped at its limit): never reported as unchanged.</summary>
    public int NotChecked { get; set; }

    public bool Unchanged => ChangedInputs.Count + MissingInputs.Count + EditedOutputs.Count + MissingOutputs.Count == 0 && NotChecked == 0;
    public bool OutOfDate => ChangedInputs.Count + MissingInputs.Count + MissingOutputs.Count > 0;
}

public static class VerifiedRunLog
{
    public const int MaxRuns = 30;
    public const int MaxElementsPerRun = 2000;

    /// <summary>Compares a run with the model now. <paramref name="current"/> gives an element's
    /// fingerprint now, or null when it no longer exists; <paramref name="budget"/> caps reads.</summary>
    public static RunChanges Compare(VerifiedRun run, Func<string, string?> current, int budget = int.MaxValue)
    {
        var changes = new RunChanges { Run = run };
        var read = 0;
        void Check(Dictionary<string, string> then, List<string> changed, List<string> missing)
        {
            foreach (var pair in then.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (read >= budget) { changes.NotChecked++; continue; }
                read++;
                var now = current(pair.Key);
                if (now == null) missing.Add(pair.Key);
                else if (now != pair.Value) changed.Add(pair.Key);
            }
        }
        Check(run.Inputs, changes.ChangedInputs, changes.MissingInputs);
        Check(run.Outputs, changes.EditedOutputs, changes.MissingOutputs);
        return changes;
    }

    /// <summary>Adds a run; the oldest go past <see cref="MaxRuns"/>. A run of the same task in
    /// the same view replaces the earlier one (its baseline is the latest verified state).</summary>
    public static void Add(List<VerifiedRun> runs, VerifiedRun run)
    {
        if (run.Inputs.Count + run.Outputs.Count > MaxElementsPerRun)
            throw new ArgumentException($"A run keeps at most {MaxElementsPerRun} elements.");
        runs.RemoveAll(r => r.Task == run.Task && r.View == run.View);
        runs.Add(run);
        if (runs.Count > MaxRuns) runs.RemoveRange(0, runs.Count - MaxRuns);
    }
}
