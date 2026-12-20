using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Core.Index;

/// <summary>One step of an evidence path, in the direction a change travels.</summary>
public sealed class PathStep
{
    public long From { get; set; }
    public long To { get; set; }
    public Relation Relation { get; set; }
    /// <summary>True when the stored edge points From → To; false when it points To → From.</summary>
    public bool AlongEdge { get; set; }
    public Evidence Evidence => RelationInfo.Of(Relation).Evidence;

    /// <summary>The sentence in the edge's own direction: "Tag [4001] tags Doors [3003]".</summary>
    public string Text(ModelIndex index) => AlongEdge
        ? $"{index.LabelOf(From)} {RelationInfo.Of(Relation).Phrase} {index.LabelOf(To)}"
        : $"{index.LabelOf(To)} {RelationInfo.Of(Relation).Phrase} {index.LabelOf(From)}";
}

public sealed class EvidencePath
{
    public List<PathStep> Steps { get; } = new List<PathStep>();
    /// <summary>The weakest step: a path through a "possible" link is only possible.</summary>
    public Evidence Evidence => Steps.Count == 0 ? Evidence.Verified : Steps.Min(s => s.Evidence);

    public JObject ToJson(ModelIndex index) => new JObject
    {
        ["evidence"] = Evidence.ToString().ToLowerInvariant(),
        ["path"] = new JArray(Steps.Select(s => s.Text(index)))
    };
}

/// <summary>
/// Questions over the index: what a change affects (impact) and why one element is affected by
/// another (the shortest evidence path). Both are bounded and say when they stopped early.
/// </summary>
public static class IndexQueries
{
    public const int DefaultDepth = 5;
    public const int DefaultMaxNodes = 2000;

    /// <summary>Where a change of <paramref name="id"/> goes in one step.</summary>
    public static IEnumerable<PathStep> Next(ModelIndex index, long id)
    {
        var node = index.Node(id);
        if (node != null)
            foreach (var (to, rel) in node.Out)
                if (RelationInfo.Of(rel).Forward) yield return new PathStep { From = id, To = to, Relation = rel, AlongEdge = true };
        foreach (var (from, rel) in index.In(id))
            if (RelationInfo.Of(rel).Back) yield return new PathStep { From = id, To = from, Relation = rel, AlongEdge = false };
    }

    /// <summary>
    /// Everything a change of the seeds can reach, with the path that reaches it (breadth first,
    /// so each path is a shortest one). Stops at <paramref name="maxDepth"/> steps or
    /// <paramref name="maxNodes"/> elements; <paramref name="complete"/> says whether it did.
    /// </summary>
    public static Dictionary<long, EvidencePath> Impact(ModelIndex index, IEnumerable<long> seeds, out bool complete,
        int maxDepth = DefaultDepth, int maxNodes = DefaultMaxNodes, Evidence weakest = Evidence.Possible)
    {
        complete = true;
        var reached = new Dictionary<long, EvidencePath>();
        var frontier = new List<long>();
        foreach (var s in seeds.Distinct())
        {
            reached[s] = new EvidencePath();
            frontier.Add(s);
        }
        for (var depth = 0; depth < maxDepth && frontier.Count > 0; depth++)
        {
            var next = new List<long>();
            foreach (var at in frontier)
                foreach (var step in Next(index, at))
                {
                    if (reached.ContainsKey(step.To) || step.Evidence < weakest) continue;
                    if (reached.Count >= maxNodes) { complete = false; break; }
                    var path = new EvidencePath();
                    path.Steps.AddRange(reached[at].Steps);
                    path.Steps.Add(step);
                    reached[step.To] = path;
                    next.Add(step.To);
                }
            frontier = next;
        }
        // Stopped by depth with somewhere left to go: say so.
        if (complete && frontier.Any(f => Next(index, f).Any(s => !reached.ContainsKey(s.To) && s.Evidence >= weakest)))
            complete = false;
        return reached;
    }

    /// <summary>The elements of an impact, strongest evidence first. Categories are steps on a path
    /// ("schedules Doors"), not something a change affects.</summary>
    public static List<KeyValuePair<long, EvidencePath>> Affected(ModelIndex index, Dictionary<long, EvidencePath> reached) =>
        reached.Where(p => p.Value.Steps.Count > 0 && index.Node(p.Key)?.Kind != "Category")
            .OrderByDescending(p => p.Value.Evidence).ThenBy(p => p.Value.Steps.Count).ToList();

    /// <summary>"Why is <paramref name="to"/> affected by <paramref name="from"/>?" The shortest path, or null.</summary>
    public static EvidencePath? Why(ModelIndex index, long from, long to, int maxDepth = 8, int maxNodes = 20000)
    {
        if (from == to) return new EvidencePath();
        var reached = Impact(index, new[] { from }, out _, maxDepth, maxNodes);
        return reached.TryGetValue(to, out var path) ? path : null;
    }

    /// <summary>Counts and coverage for a reply: never claims complete while work is waiting.</summary>
    public static JObject Status(ModelIndex index)
    {
        var o = new JObject
        {
            ["elements"] = index.Nodes.Count(n => n.Kind != "Category"),
            ["complete"] = index.Complete,
            ["revision"] = index.Revision
        };
        if (index.Building || index.PendingCount > 0) o["building"] = index.PendingCount + " to read";
        if (index.DirtyCount > 0) o["changedToRead"] = index.DirtyCount;
        if (index.RebuildReason != null) o["rebuild"] = index.RebuildReason;
        if (index.Overruns > 0) o["overruns"] = index.Overruns;
        if (index.ReadFailures > 0) o["readFailures"] = index.ReadFailures;
        if (index.DroppedLateResults > 0) o["lateResultsDropped"] = index.DroppedLateResults;
        if (index.BuiltAt is { } at) o["builtAt"] = at.ToString("HH:mm:ss");
        return o;
    }
}
