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

    public bool IsEmpty => _warnings.Count == 0 && _added.Count + _modified.Count + _deleted.Count == 0;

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
