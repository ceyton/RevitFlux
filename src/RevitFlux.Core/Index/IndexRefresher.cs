using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace RevitFlux.Core.Index;

/// <summary>Reads elements for the index on Revit's thread. The plugin's reader knows Revit types.</summary>
public interface IIndexReader
{
    /// <summary>Every element the index covers (types and instances with a category, views, levels, phases, ...).</summary>
    IEnumerable<long> AllIds();

    /// <summary>One element and what it refers to; null when the model no longer has it.</summary>
    IndexNode? Read(long id);
}

public sealed class SliceResult
{
    public int Read { get; set; }
    public int Remaining { get; set; }
    public double ElapsedMs { get; set; }
    public bool Overran { get; set; }
    public bool Started { get; set; }
}

/// <summary>
/// Brings the index up to date in bounded slices: changed elements first, then the build queue.
/// Stops once the slice's time is used, so Revit stays responsive; the next idle moment goes on.
/// A slice that ran past twice its budget (one slow element) is counted as an overrun.
/// </summary>
public static class IndexRefresher
{
    public static readonly TimeSpan IdleSlice = TimeSpan.FromMilliseconds(25);

    public static SliceResult Run(ModelIndex index, IIndexReader reader, TimeSpan budget, Func<double>? clockMs = null)
    {
        var sw = Stopwatch.StartNew();
        double Now() => clockMs?.Invoke() ?? sw.Elapsed.TotalMilliseconds;
        var start = Now();
        var result = new SliceResult();
        if (index.RebuildReason != null && !index.Building)
        {
            index.StartRebuild(reader.AllIds());
            result.Started = true;
        }
        while (Now() - start < budget.TotalMilliseconds && index.TryTake(out var id, out var seq))
        {
            IndexNode? node;
            try { node = reader.Read(id); }
            catch (Exception)
            {
                index.Failed(id, seq);
                continue;
            }
            index.Apply(id, node, seq);
            result.Read++;
        }
        // Let the index finish a rebuild pass that has nothing left to read.
        if (index.PendingCount == 0 && index.DirtyCount == 0 && index.Building) index.TryTake(out _, out _);
        result.ElapsedMs = Now() - start;
        result.Overran = result.ElapsedMs > budget.TotalMilliseconds * 2;
        if (result.Overran) index.Overruns++;
        index.LastSliceMs = result.ElapsedMs;
        result.Remaining = index.PendingCount + index.DirtyCount;
        return result;
    }
}
