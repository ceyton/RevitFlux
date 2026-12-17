using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitFlux.Core.Index;

/// <summary>How one element refers to another. The reader stores each as an edge From → To.</summary>
public enum Relation
{
    OfType,
    OnLevel,
    HostedBy,
    Tags,
    Dimensions,
    DrawnIn,
    Shows,
    UsesTemplate,
    OpensInto,
    BoundedBy,
    InRoom,
    InCategory,
    Schedules,
    CreatedIn,
    DemolishedIn,
    InOption
}

/// <summary>How sure a link is. Ordered: a path is as strong as its weakest step.</summary>
public enum Evidence
{
    /// <summary>Could be affected (a schedule of the same category).</summary>
    Possible = 0,
    /// <summary>Revit worked it out from geometry (a door's rooms, an element's room).</summary>
    Geometric = 1,
    /// <summary>A stored reference (a tag's element, a host, a template).</summary>
    Verified = 2
}

/// <summary>
/// What an edge means for change: <see cref="Forward"/> = a change of From affects To (a tag
/// drawn in a view changes the view); <see cref="Back"/> = a change of To affects From (a door
/// moves, its tag is affected). Relations that only group elements (type, level, category to
/// its elements, phase) do not spread a change to the rest of the group.
/// </summary>
public sealed class RelationInfo
{
    public RelationInfo(Evidence evidence, bool forward, bool back, string phrase)
    {
        Evidence = evidence;
        Forward = forward;
        Back = back;
        Phrase = phrase;
    }

    public Evidence Evidence { get; }
    public bool Forward { get; }
    public bool Back { get; }
    /// <summary>"From {Phrase} To", e.g. "Tag 4001 tags Door 3003".</summary>
    public string Phrase { get; }

    private static readonly Dictionary<Relation, RelationInfo> Table = new Dictionary<Relation, RelationInfo>
    {
        [Relation.OfType] = new RelationInfo(Evidence.Verified, false, true, "is of type"),
        [Relation.OnLevel] = new RelationInfo(Evidence.Verified, false, true, "is on"),
        [Relation.HostedBy] = new RelationInfo(Evidence.Verified, false, true, "is hosted by"),
        [Relation.Tags] = new RelationInfo(Evidence.Verified, false, true, "tags"),
        [Relation.Dimensions] = new RelationInfo(Evidence.Verified, false, true, "dimensions"),
        [Relation.DrawnIn] = new RelationInfo(Evidence.Verified, true, false, "is drawn in"),
        [Relation.Shows] = new RelationInfo(Evidence.Verified, false, true, "shows"),
        [Relation.UsesTemplate] = new RelationInfo(Evidence.Verified, false, true, "uses template"),
        [Relation.OpensInto] = new RelationInfo(Evidence.Geometric, true, false, "opens into"),
        [Relation.BoundedBy] = new RelationInfo(Evidence.Verified, false, true, "is bounded by"),
        [Relation.InRoom] = new RelationInfo(Evidence.Geometric, true, false, "is in"),
        [Relation.InCategory] = new RelationInfo(Evidence.Possible, true, false, "is in category"),
        [Relation.Schedules] = new RelationInfo(Evidence.Possible, false, true, "schedules"),
        [Relation.CreatedIn] = new RelationInfo(Evidence.Verified, false, false, "is created in"),
        [Relation.DemolishedIn] = new RelationInfo(Evidence.Verified, false, false, "is demolished in"),
        [Relation.InOption] = new RelationInfo(Evidence.Verified, false, false, "is in design option"),
    };

    public static RelationInfo Of(Relation r) => Table[r];
}

/// <summary>One element as the index knows it. Ids are this session's handles; UniqueId is durable.</summary>
public sealed class IndexNode
{
    public long Id { get; set; }
    public string UniqueId { get; set; } = "";
    /// <summary>Revit class, e.g. Wall, FamilyInstance, IndependentTag, ViewPlan, Category.</summary>
    public string Kind { get; set; } = "";
    public string? Category { get; set; }
    public long? CategoryId { get; set; }
    public string? Name { get; set; }
    public string? Workset { get; set; }
    public List<(long To, Relation Rel)> Out { get; set; } = new List<(long, Relation)>();

    /// <summary>"Doors 'Single 900' [3003]": what a person reads in a path.</summary>
    public string Label => $"{Category ?? Kind}{(string.IsNullOrEmpty(Name) ? "" : " '" + Name + "'")} [{Id}]";
}

/// <summary>An element that was deleted, kept so a path can still name it.</summary>
public sealed class GoneNode
{
    public long Id { get; set; }
    public string UniqueId { get; set; } = "";
    public string Label { get; set; } = "";
    public long Revision { get; set; }
}

/// <summary>
/// A lazy, in-memory index of one open model: elements and how they refer to each other, kept
/// current from change events. Built on first use, in slices (see <see cref="IndexRefresher"/>).
/// Never persisted: element ids are session handles. Not thread-safe by itself; the registry
/// locks around every use.
/// </summary>
public sealed class ModelIndex
{
    public const int MaxGone = 2000;

    private readonly Dictionary<long, IndexNode> _nodes = new Dictionary<long, IndexNode>();
    private readonly Dictionary<long, List<(long From, Relation Rel)>> _in = new Dictionary<long, List<(long, Relation)>>();
    private readonly Dictionary<string, long> _byUid = new Dictionary<string, long>(StringComparer.Ordinal);
    private readonly Dictionary<long, GoneNode> _gone = new Dictionary<long, GoneNode>();
    private readonly Queue<long> _goneOrder = new Queue<long>();
    // Work: ids waiting to be read, with the change number that asked for it.
    private readonly Dictionary<long, long> _dirty = new Dictionary<long, long>();
    private readonly SortedDictionary<long, long> _dirtyOrder = new SortedDictionary<long, long>();
    private readonly Queue<long> _pending = new Queue<long>();
    private readonly HashSet<long> _pendingSet = new HashSet<long>();
    private HashSet<long>? _seenInRebuild;
    private long _seq;

    /// <summary>Bumped on every applied change; a result read at an older revision is stale.</summary>
    public long Revision { get; private set; }
    public int Count => _nodes.Count;
    public int DirtyCount => _dirty.Count;
    public int PendingCount => _pending.Count;
    public bool Building => _seenInRebuild != null;
    /// <summary>Set when the index cannot trust its coverage (sync with central, first use).</summary>
    public string? RebuildReason { get; private set; } = "not built yet";
    public bool Complete => RebuildReason == null && !Building && _pending.Count == 0 && _dirty.Count == 0;
    public int Overruns { get; internal set; }
    public double LastSliceMs { get; internal set; }
    public long ReadsTotal { get; internal set; }
    public DateTime? BuiltAt { get; private set; }
    public int DroppedLateResults { get; private set; }

    public IndexNode? Node(long id) => _nodes.TryGetValue(id, out var n) ? n : null;

    public long? IdOf(string uniqueId) => _byUid.TryGetValue(uniqueId, out var id) ? id : (long?)null;

    public GoneNode? Gone(long id) => _gone.TryGetValue(id, out var g) ? g : null;

    public IEnumerable<IndexNode> Nodes => _nodes.Values;

    public IReadOnlyList<(long From, Relation Rel)> In(long id) =>
        _in.TryGetValue(id, out var list) ? list : (IReadOnlyList<(long, Relation)>)Array.Empty<(long, Relation)>();

    public string LabelOf(long id) => Node(id)?.Label ?? (Gone(id) is { } g ? g.Label + " (deleted)" : $"[{id}]");

    // ---- Changes

    /// <summary>
    /// Added and modified elements are read again on the next slice. Deleted elements leave
    /// now, using what the index knew: the elements that referred to them are read again too,
    /// so nothing keeps pointing at a deleted element. Returns the ids affected by deletions.
    /// </summary>
    public IReadOnlyCollection<long> Changed(IEnumerable<long> added, IEnumerable<long> modified, IEnumerable<long> deleted)
    {
        foreach (var id in added) MarkDirty(id);
        foreach (var id in modified) MarkDirty(id);
        var affected = new HashSet<long>();
        foreach (var id in deleted)
        {
            foreach (var (from, _) in In(id).ToList()) { affected.Add(from); MarkDirty(from); }
            Remove(id);
            Clean(id);
        }
        Revision++;
        return affected;
    }

    /// <summary>Coverage is uncertain (another user's changes arrived, a link reloaded): rebuild.</summary>
    public void Invalidate(string reason)
    {
        RebuildReason = reason;
        Revision++;
    }

    private void MarkDirty(long id)
    {
        if (_dirty.TryGetValue(id, out var old)) _dirtyOrder.Remove(old);
        _dirty[id] = ++_seq;
        _dirtyOrder[_seq] = id;
    }

    private void Clean(long id)
    {
        if (_dirty.TryGetValue(id, out var seq)) _dirtyOrder.Remove(seq);
        _dirty.Remove(id);
    }

    // ---- Work for the refresher

    /// <summary>
    /// Starts a rebuild when one is due: every id the model has is queued; when the pass ends,
    /// elements the model no longer has are removed.
    /// </summary>
    public void StartRebuild(IEnumerable<long> allIds)
    {
        _pending.Clear();
        _pendingSet.Clear();
        foreach (var id in allIds)
            if (_pendingSet.Add(id)) _pending.Enqueue(id);
        _seenInRebuild = new HashSet<long>();
        RebuildReason = null;
        Revision++;
    }

    /// <summary>Next id to read, changed ones first (oldest change first). Seq goes back with the result.</summary>
    public bool TryTake(out long id, out long seq)
    {
        if (_dirtyOrder.Count > 0)
        {
            var first = _dirtyOrder.First();
            id = first.Value;
            seq = first.Key;
            return true;
        }
        while (_pending.Count > 0)
        {
            id = _pending.Dequeue();
            _pendingSet.Remove(id);
            seq = 0;
            return true;
        }
        id = 0;
        seq = 0;
        if (_seenInRebuild != null) FinishRebuild();
        return false;
    }

    /// <summary>
    /// The result of reading one id (null = the model has no such element). Dropped when the id
    /// changed again after it was taken: a later read will bring the current state.
    /// </summary>
    public bool Apply(long id, IndexNode? node, long seq)
    {
        if (_dirty.TryGetValue(id, out var now))
        {
            if (now != seq) { DroppedLateResults++; return false; }
            Clean(id);
        }
        ReadsTotal++;
        _seenInRebuild?.Add(id);
        if (node == null) Remove(id);
        else Upsert(node);
        Revision++;
        return true;
    }

    /// <summary>Reading the id failed: it is left as the index had it and counted, never retried in a loop.</summary>
    public void Failed(long id, long seq)
    {
        if (_dirty.TryGetValue(id, out var now) && now == seq) Clean(id);
        _seenInRebuild?.Add(id);
        ReadFailures++;
    }

    public int ReadFailures { get; private set; }

    private void FinishRebuild()
    {
        var seen = _seenInRebuild!;
        _seenInRebuild = null;
        foreach (var id in _nodes.Keys.Where(k => k >= 0 && !seen.Contains(k)).ToList()) Remove(id);
        BuiltAt = DateTime.Now;
        Revision++;
    }

    // ---- Graph

    public void Upsert(IndexNode node)
    {
        if (_nodes.TryGetValue(node.Id, out var old))
        {
            foreach (var (to, rel) in old.Out)
                if (_in.TryGetValue(to, out var list)) list.Remove((node.Id, rel));
            if (old.UniqueId != node.UniqueId) _byUid.Remove(old.UniqueId);
        }
        node.Out = node.Out.Where(e => e.To != node.Id).Distinct().ToList();
        _nodes[node.Id] = node;
        if (!string.IsNullOrEmpty(node.UniqueId)) _byUid[node.UniqueId] = node.Id;
        _gone.Remove(node.Id);
        if (node.CategoryId is { } cat && !node.Out.Contains((cat, Relation.InCategory)) && node.Kind != "Category")
        {
            EnsureCategory(cat, node.Category);
            node.Out.Add((cat, Relation.InCategory));
        }
        foreach (var (to, rel) in node.Out)
        {
            if (!_in.TryGetValue(to, out var list)) _in[to] = list = new List<(long, Relation)>();
            list.Add((node.Id, rel));
        }
    }

    /// <summary>Categories are nodes too, so "schedules of this category" is a path.</summary>
    public void EnsureCategory(long id, string? name)
    {
        if (_nodes.ContainsKey(id)) return;
        _nodes[id] = new IndexNode { Id = id, UniqueId = "category:" + id, Kind = "Category", Name = name, Category = "Category" };
    }

    private void Remove(long id)
    {
        if (!_nodes.TryGetValue(id, out var old)) return;
        foreach (var (to, rel) in old.Out)
            if (_in.TryGetValue(to, out var list)) list.Remove((id, rel));
        _nodes.Remove(id);
        _byUid.Remove(old.UniqueId);
        _in.Remove(id);
        _gone[id] = new GoneNode { Id = id, UniqueId = old.UniqueId, Label = old.Label, Revision = Revision };
        _goneOrder.Enqueue(id);
        while (_goneOrder.Count > MaxGone) _gone.Remove(_goneOrder.Dequeue());
    }
}
