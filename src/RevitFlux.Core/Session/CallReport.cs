using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Core.Session;

/// <summary>
/// What one tool call did to the model, attached to its reply: the Revit warnings it raised
/// (deleted without a dialog, so the model would otherwise never see them) and the elements it
/// added, modified or deleted. Revit-free; the plugin feeds it from the failure preprocessor and
/// DocumentChanged. Only the Revit thread touches it, one call at a time.
/// </summary>
public sealed class CallReport
{
    public const int MaxIds = 10;
    public const int MaxWarningGroups = 5;
    public const int MaxWarningIds = 6;

    // Per thread: the tool, its failure preprocessor and DocumentChanged all run on Revit's thread.
    [ThreadStatic] private static CallReport? _current;

    /// <summary>The report of the call running now, or null outside a call.</summary>
    public static CallReport? Current => _current;

    public static CallReport Begin() => _current = new CallReport();

    /// <summary>
    /// A separate report for a trial run inside a call (a predicted graph output): it collects
    /// the trial's changes; the call's own report is back in place when the scope is disposed.
    /// </summary>
    public static IDisposable Scratch(out CallReport scratch)
    {
        var saved = _current;
        scratch = _current = new CallReport();
        return new Restore(saved);
    }

    private sealed class Restore : IDisposable
    {
        private readonly CallReport? _saved;
        private bool _done;
        public Restore(CallReport? saved) => _saved = saved;
        public void Dispose()
        {
            if (_done) return;
            _done = true;
            _current = _saved;
        }
    }

    public static CallReport? End()
    {
        var report = _current;
        _current = null;
        return report;
    }

    private readonly Ordered _added = new Ordered();
    private readonly HashSet<long> _modified = new HashSet<long>();
    private readonly Ordered _deleted = new Ordered();

    /// <summary>Changes of one committed transaction. Net effect over the call: added then
    /// deleted disappears, added then modified stays added.</summary>
    public void AddChanges(IEnumerable<long> added, IEnumerable<long> modified, IEnumerable<long> deleted)
    {
        if (_paused > 0) return;
        if (_steps.Count > 0)
        {
            added = added.ToList(); modified = modified.ToList(); deleted = deleted.ToList();
            foreach (var step in _steps) step.Apply(added, modified, deleted, undo: false);
        }
        foreach (var id in added)
        {
            if (!_deleted.Remove(id)) _added.Add(id);
        }
        foreach (var id in modified)
        {
            if (!_added.Contains(id)) _modified.Add(id);
        }
        foreach (var id in deleted)
        {
            _modified.Remove(id);
            if (!_added.Remove(id)) _deleted.Add(id);
        }
    }

    /// <summary>A rolled-back group or an undo reverses earlier changes of this call: what it
    /// adds back was deleted, what it deletes was added, what it touches is restored.</summary>
    public void UndoChanges(IEnumerable<long> added, IEnumerable<long> modified, IEnumerable<long> deleted)
    {
        if (_paused > 0) return;
        if (_steps.Count > 0)
        {
            added = added.ToList(); modified = modified.ToList(); deleted = deleted.ToList();
            foreach (var step in _steps) step.Apply(added, modified, deleted, undo: true);
        }
        foreach (var id in added)
        {
            if (!_deleted.Remove(id)) _added.Add(id);
        }
        foreach (var id in modified) _modified.Remove(id);
        foreach (var id in deleted)
        {
            if (!_added.Remove(id)) _deleted.Add(id);
        }
    }

    private int _paused;
    private readonly List<Step> _steps = new List<Step>();

    /// <summary>Collects the changes of one part of the call (a node of a graph run) until disposed,
    /// on top of the call's own totals.</summary>
    public Step BeginStep()
    {
        var step = new Step(this);
        _steps.Add(step);
        return step;
    }

    /// <summary>Changes of one part of a call. Net effect, like the call's own.</summary>
    public sealed class Step : IDisposable
    {
        private CallReport? _owner;
        private readonly Ordered _added = new Ordered();
        private readonly Ordered _modified = new Ordered();

        internal Step(CallReport owner) => _owner = owner;

        public IReadOnlyList<long> Added => _added.Items.ToList();
        public IReadOnlyList<long> Modified => _modified.Items.ToList();

        internal void Apply(IEnumerable<long> added, IEnumerable<long> modified, IEnumerable<long> deleted, bool undo)
        {
            foreach (var id in added) _added.Add(id);
            if (!undo) foreach (var id in modified) { if (!_added.Contains(id)) _modified.Add(id); }
            else foreach (var id in modified) _modified.Remove(id);
            foreach (var id in deleted) { _added.Remove(id); _modified.Remove(id); }
        }

        /// <summary>Drops what a rolled-back group undid: elements that no longer exist.</summary>
        public void Verify(Func<long, bool> exists)
        {
            foreach (var id in _added.Items.ToList()) if (!exists(id)) _added.Remove(id);
            foreach (var id in _modified.Items.ToList()) if (!exists(id)) _modified.Remove(id);
        }

        public void Dispose()
        {
            _owner?._steps.Remove(this);
            _owner = null;
        }
    }

    /// <summary>Ignores changes and warnings until disposed: for a trial run a tool commits and
    /// then rolls back (a delete probe, a temporary crop). Its rollback cannot be matched
    /// reliably, and a modification it undid would otherwise still count.</summary>
    /// <summary>A probe or temporary change is running: its changes are not the call's.</summary>
    public bool IsPaused => _paused > 0;

    public IDisposable Pause()
    {
        _paused++;
        return new PauseScope(this);
    }

    private sealed class PauseScope : IDisposable
    {
        private CallReport? _report;
        public PauseScope(CallReport report) => _report = report;
        public void Dispose()
        {
            if (_report != null) _report._paused--;
            _report = null;
        }
    }

    /// <summary>
    /// Checks the changes against the model at the end of the call. Revit raises no event when a
    /// transaction group is rolled back (dry runs, previews), so what it undid is dropped here:
    /// an added element that no longer exists, a deleted one that exists again. A modification
    /// the rollback undid cannot be told apart and still counts.
    /// </summary>
    public void Verify(Func<long, bool> exists)
    {
        foreach (var id in _added.Items.ToList()) if (!exists(id)) _added.Remove(id);
        foreach (var id in _deleted.Items.ToList()) if (exists(id)) _deleted.Remove(id);
        _modified.RemoveWhere(id => !exists(id));
    }

    public bool HasChanges => _added.Count + _modified.Count + _deleted.Count > 0;

    /// <summary>Elements added, modified and deleted (net), for the call's metrics.</summary>
    public int ChangeCount => _added.Count + _modified.Count + _deleted.Count;

    private Dictionary<string, long>? _phases;

    /// <summary>Named parts of the call's time, in ms (see Metrics.Phase.Time). Not part of the reply.</summary>
    public IReadOnlyDictionary<string, long>? Phases => _phases;

    public void AddPhase(string name, long ms)
    {
        _phases ??= new Dictionary<string, long>(StringComparer.Ordinal);
        _phases[name] = (_phases.TryGetValue(name, out var was) ? was : 0) + Math.Max(0, ms);
    }

    /// <summary>"2 added · 1 modified", or null when nothing changed.</summary>
    public string? ChangeSummary()
    {
        var parts = new List<string>();
        if (_added.Count > 0) parts.Add($"{_added.Count} added");
        if (_modified.Count > 0) parts.Add($"{_modified.Count} modified");
        if (_deleted.Count > 0) parts.Add($"{_deleted.Count} deleted");
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    /// <summary>New Revit warnings this call raised so far (ones the model already had are not counted).</summary>
    public int NewWarnings => _warnings.Sum(g => g.Count);

    // Warnings that existed before the call, by failure definition: Revit posts them again
    // when a call touches one of their elements. Loaded once, at the first warning.
    private Dictionary<string, List<HashSet<long>>>? _baseline;
    private readonly HashSet<string> _seen = new HashSet<string>();
    private readonly List<WarningGroup> _warnings = new List<WarningGroup>();

    public bool HasBaseline => _baseline != null;

    public void SetBaseline(IEnumerable<KeyValuePair<string, IEnumerable<long>>> existing)
    {
        _baseline = new Dictionary<string, List<HashSet<long>>>();
        foreach (var pair in existing)
        {
            if (!_baseline.TryGetValue(pair.Key, out var list)) _baseline[pair.Key] = list = new List<HashSet<long>>();
            list.Add(new HashSet<long>(pair.Value));
        }
    }

    /// <summary>Records a warning the call raised. Returns false when it is not new: the model
    /// had it already (same definition, its elements a subset), or this call reported it before.</summary>
    public bool AddWarning(string definition, string text, IReadOnlyCollection<long> elementIds)
    {
        if (_paused > 0) return false;
        if (_baseline != null && _baseline.TryGetValue(definition, out var existing)
            && existing.Any(set => elementIds.All(set.Contains)))
            return false;
        if (!_seen.Add(definition + "|" + string.Join(",", elementIds.OrderBy(i => i)))) return false;

        var group = _warnings.FirstOrDefault(g => g.Text == text);
        if (group == null) _warnings.Add(group = new WarningGroup(text));
        group.Count++;
        foreach (var id in elementIds) group.Ids.Add(id);
        return true;
    }

    /// <summary>Adds "revitWarnings" and "modelChanges" to <paramref name="target"/>; nothing when the call
    /// raised no warning and changed nothing. Counts are always complete; id lists are capped.</summary>
    public void WriteTo(JObject target)
    {
        if (_warnings.Count > 0)
        {
            target["revitWarnings"] = new JArray(_warnings.Take(MaxWarningGroups).Select(g => new JObject
            {
                ["text"] = g.Text,
                ["count"] = g.Count,
                ["ids"] = new JArray(g.Ids.Items.Take(MaxWarningIds))
            }));
            var omitted = _warnings.Skip(MaxWarningGroups).Sum(g => g.Count);
            if (omitted > 0) target["revitWarningsOmitted"] = omitted;
        }

        if (_dialogs.Count > 0)
        {
            target["dialogs"] = new JArray(_dialogs);
            if (_dialogCount > _dialogs.Count) target["dialogsOmitted"] = _dialogCount - _dialogs.Count;
        }

        if (_added.Count + _modified.Count + _deleted.Count == 0) return;
        var changes = new JObject();
        if (_added.Count > 0)
        {
            changes["added"] = _added.Count;
            changes["addedIds"] = new JArray(_added.Items.Take(MaxIds));
        }
        if (_modified.Count > 0) changes["modified"] = _modified.Count;
        if (_deleted.Count > 0)
        {
            changes["deleted"] = _deleted.Count;
            changes["deletedIds"] = new JArray(_deleted.Items.Take(MaxIds));
        }
        target["modelChanges"] = changes;
    }

    public bool IsEmpty => _warnings.Count == 0 && _dialogs.Count == 0 && _added.Count + _modified.Count + _deleted.Count == 0;

    /// <summary>The tool running now (inside a batch: the current call). For dialogs and the panel.</summary>
    public string? Tool { get; set; }

    /// <summary>The model the call worked on, so the panel can tell whether its ids still apply.</summary>
    public string? Document { get; set; }

    /// <summary>A confirmation was allowed, or due, only after the caller stopped waiting.</summary>
    public bool AnswerTooLate { get; set; }

    private readonly List<string> _approvals = new List<string>();

    /// <summary>Records how a confirmation was answered. Shown in the status panel only, never in the reply.</summary>
    public void NoteApproval(string text)
    {
        if (_approvals.Count < 10) _approvals.Add(text);
        NoteStep(Tasks.TaskStage.Authorize, Tasks.TaskTrail.ApprovalState(text), text);
    }

    private readonly List<Tasks.TaskStep> _taskSteps = new List<Tasks.TaskStep>();

    /// <summary>Groups this call with earlier ones of the same task (a plan's digest): the panel
    /// shows their steps together. Null: the call is its own task.</summary>
    public string? TaskKey { get; set; }

    /// <summary>Records a step of the task (plan, preview, run, check, undo). Panel only.</summary>
    public void NoteStep(Tasks.TaskStage stage, Tasks.StepState state, string text)
    {
        if (_taskSteps.Count < Tasks.TaskTrail.MaxSteps) _taskSteps.Add(new Tasks.TaskStep(stage, state, text, DateTime.UtcNow));
    }

    public IReadOnlyList<Tasks.TaskStep> TaskSteps => _taskSteps;

    public bool HasTaskStep(Tasks.TaskStage stage) => _taskSteps.Any(s => s.Stage == stage);

    /// <summary>Everything the status panel shows for this call. Id lists keep up to
    /// <see cref="ActivityDetail.MaxIds"/>; the counts stay complete. <paramref name="trail"/>:
    /// the task's steps so far, earlier calls included.</summary>
    public ActivityDetail ToDetail(IReadOnlyList<Tasks.TaskStep>? trail = null) => new ActivityDetail(
        Document,
        _added.Items.Take(ActivityDetail.MaxIds).ToList(), _added.Count,
        _modified.Take(ActivityDetail.MaxIds).ToList(), _modified.Count,
        _deleted.Items.Take(ActivityDetail.MaxIds).ToList(), _deleted.Count,
        _warnings.Select(g => new ActivityWarning(g.Text, g.Count, g.Ids.Items.Take(ActivityDetail.MaxIds).ToList())).ToList(),
        _dialogs.Select(d => $"{d["text"] ?? d["id"]} → {d["answer"]}").ToList(),
        _approvals.ToList(),
        trail ?? _taskSteps.ToList());

    // Revit dialogs shown during the call, with who answered them.
    private const int MaxDialogs = 5;
    private readonly List<JObject> _dialogs = new List<JObject>();
    private int _dialogCount;

    /// <summary>Records a dialog: <paramref name="answer"/> is the declared answer, or null when the user answers.</summary>
    public void AddDialog(string? id, string? text, string? answer)
    {
        _dialogCount++;
        if (_dialogs.Count >= MaxDialogs) return;
        var o = new JObject { ["id"] = id };
        if (!string.IsNullOrEmpty(text)) o["text"] = text!.Length > 200 ? text.Substring(0, 200) + "..." : text;
        o["answer"] = answer ?? "user";
        _dialogs.Add(o);
    }

    private sealed class WarningGroup
    {
        public WarningGroup(string text) => Text = text;
        public string Text { get; }
        public int Count;
        public Ordered Ids { get; } = new Ordered();
    }

    /// <summary>Set that keeps insertion order, so the first ids shown are the first touched.
    /// Removal is lazy: a call can add and delete many thousands of elements.</summary>
    private sealed class Ordered
    {
        private readonly HashSet<long> _set = new HashSet<long>();
        private readonly List<long> _list = new List<long>();
        public int Count => _set.Count;
        public IEnumerable<long> Items => _list.Where(_set.Contains).Distinct();
        public bool Contains(long id) => _set.Contains(id);
        public void Add(long id) { if (_set.Add(id)) _list.Add(id); }
        public bool Remove(long id) => _set.Remove(id);
    }
}
