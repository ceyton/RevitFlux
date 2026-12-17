using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitFlux.Core.Index;

/// <summary>
/// The open models' indexes, by document token. An index exists only once a tool asked for it
/// (lazy); change events before that are ignored, since the first build reads the model as it
/// is. Closing a model drops its index. Everything runs on Revit's thread, but a lock keeps a
/// late reply from another thread safe.
/// </summary>
public sealed class ModelIndexRegistry
{
    public static ModelIndexRegistry Shared { get; } = new ModelIndexRegistry();

    private sealed class Entry
    {
        public ModelIndex Index { get; } = new ModelIndex();
        public IIndexReader? Reader { get; set; }
    }

    private readonly object _lock = new object();
    private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);

    public int Count { get { lock (_lock) return _entries.Count; } }

    /// <summary>The index of this model if one was built; null otherwise (nothing is started).</summary>
    public ModelIndex? Find(string token)
    {
        lock (_lock) return _entries.TryGetValue(token, out var e) ? e.Index : null;
    }

    /// <summary>
    /// The model's index, built or brought up to date within <paramref name="budget"/>. What is
    /// left continues in idle slices (<see cref="RefreshIdle"/>); the index status says so.
    /// </summary>
    public ModelIndex Ensure(string token, IIndexReader reader, TimeSpan budget)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(token, out var e)) _entries[token] = e = new Entry();
            e.Reader = reader;
            IndexRefresher.Run(e.Index, reader, budget);
            return e.Index;
        }
    }

    /// <summary>One idle slice for this model. True when work is left (ask Revit for another idle call).</summary>
    public bool RefreshIdle(string token, TimeSpan? slice = null)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(token, out var e) || e.Reader == null) return false;
            var idx = e.Index;
            if (idx.Complete) return false;
            var r = IndexRefresher.Run(idx, e.Reader, slice ?? IndexRefresher.IdleSlice);
            return r.Remaining > 0 || idx.RebuildReason != null;
        }
    }

    /// <summary>A committed, undone or redone change (or a rolled-back preview group) in this model.</summary>
    public void Changed(string token, IEnumerable<long> added, IEnumerable<long> modified, IEnumerable<long> deleted)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(token, out var e)) e.Index.Changed(added, modified, deleted);
        }
    }

    /// <summary>Coverage is uncertain (sync with central, link reload): the index rebuilds lazily.</summary>
    public void Invalidate(string token, string reason)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(token, out var e)) e.Index.Invalidate(reason);
        }
    }

    public void Closed(string token)
    {
        lock (_lock) _entries.Remove(token);
    }

    /// <summary>Tests: start from nothing.</summary>
    public void Clear()
    {
        lock (_lock) _entries.Clear();
    }
}
