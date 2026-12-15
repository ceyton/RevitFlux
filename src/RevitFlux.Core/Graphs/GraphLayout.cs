using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitFlux.Core.Graphs;

/// <summary>
/// Places nodes left to right by how deep they sit in the graph: sources in the first column,
/// each node one column right of what feeds it. Inside a column nodes follow the height of
/// what feeds them, so wires stay short and do not cross more than needed.
/// </summary>
public static class GraphLayout
{
    public const double ColumnGap = 90;
    public const double RowGap = 36;

    /// <summary>A size guess for a node that has no view yet.</summary>
    public static (double width, double height) Estimate(GraphNode node) => node.Kind switch
    {
        NodeKind.Tool => (320, 96 + 30 * Math.Max(1, node.Inputs.Count) + 22 * node.OutputNames().Count),
        NodeKind.Elements => (240, 140),
        NodeKind.Point or NodeKind.Series or NodeKind.Range or NodeKind.Item or NodeKind.Gate or NodeKind.Dispatch => (240, 70 + 30 * node.Inputs.Count + 24),
        NodeKind.Expression => (240, 110 + 30 * node.Inputs.Count),
        NodeKind.Watch => (240, 120),
        _ => (240, 100)
    };

    /// <summary>
    /// Arranges <paramref name="ids"/> (all nodes when null) in columns, starting at the top
    /// left corner the arranged nodes had before.
    /// </summary>
    public static void Arrange(FluxGraph graph, IEnumerable<string>? ids = null, Func<GraphNode, (double width, double height)>? size = null)
    {
        size ??= Estimate;
        var set = new HashSet<string>(ids ?? graph.Nodes.Select(n => n.Id));
        var nodes = graph.Nodes.Where(n => set.Contains(n.Id)).ToList();
        if (nodes.Count == 0) return;
        var left = nodes.Min(n => n.X);
        var top = nodes.Min(n => n.Y);

        var depth = Depths(graph, set);
        var columns = nodes.GroupBy(n => depth[n.Id]).OrderBy(g => g.Key).ToList();
        var x = left;
        foreach (var column in columns)
        {
            // Order by the average height of what feeds a node; sources keep their own order.
            var ordered = column
                .Select(n => (node: n, key: FeedY(graph, n, set) ?? n.Y))
                .OrderBy(p => p.key).ThenBy(p => p.node.Y).Select(p => p.node).ToList();
            var y = top;
            var width = 0.0;
            foreach (var node in ordered)
            {
                var (w, h) = size(node);
                // Close to what feeds it, but never above the node before it.
                var wanted = FeedY(graph, node, set);
                if (wanted != null && wanted.Value > y) y = wanted.Value;
                node.X = Math.Round(x);
                node.Y = Math.Round(y);
                y += h + RowGap;
                width = Math.Max(width, w);
            }
            x += width + ColumnGap;
        }
    }

    /// <summary>
    /// Places new nodes next to the nodes they connect to, without moving anything else:
    /// right of what feeds them, else left of what they feed, else right of everything.
    /// </summary>
    public static void PlaceNew(FluxGraph graph, IEnumerable<string> newIds, Func<GraphNode, (double width, double height)>? size = null)
    {
        size ??= Estimate;
        var fresh = new HashSet<string>(newIds);
        var placed = graph.Nodes.Where(n => !fresh.Contains(n.Id)).Select(n => Rect(n, size)).ToList();
        List<string> order;
        try { order = GraphEvaluator.Order(graph).Select(n => n.Id).Where(fresh.Contains).ToList(); }
        catch (InvalidOperationException) { order = fresh.ToList(); }
        // Nodes fed by nothing go left of what they feed: place those after the rest.
        order = order.OrderBy(id => graph.Wires.Any(w => w.To == id) ? 0 : 1).ToList();
        foreach (var id in order)
        {
            var node = graph.Node(id)!;
            var (w, h) = size(node);
            var feeders = graph.Wires.Where(x => x.To == id).Select(x => graph.Node(x.From)).Where(n => n != null && !IsPending(n, fresh, placed)).ToList();
            var feeds = graph.Wires.Where(x => x.From == id).Select(x => graph.Node(x.To)).Where(n => n != null && !IsPending(n, fresh, placed)).ToList();
            double px, py;
            if (feeders.Count > 0)
            {
                px = feeders.Max(n => n!.X + size(n).width) + ColumnGap;
                py = feeders.Average(n => n!.Y);
            }
            else if (feeds.Count > 0)
            {
                px = feeds.Min(n => n!.X) - w - ColumnGap;
                py = feeds.Average(n => n!.Y);
            }
            else if (placed.Count > 0)
            {
                px = placed.Max(r => r.x + r.w) + ColumnGap;
                py = placed.Min(r => r.y);
            }
            else
            {
                px = 0;
                py = 0;
            }
            // Move down until it overlaps nothing.
            for (var guard = 0; guard < 200 && placed.Any(r => Overlaps(r, px, py, w, h)); guard++)
                py = placed.Where(r => Overlaps(r, px, py, w, h)).Max(r => r.y + r.h) + RowGap;
            node.X = Math.Round(px);
            node.Y = Math.Round(py);
            placed.Add((node.Id, node.X, node.Y, w, h));
        }
    }

    private static bool IsPending(GraphNode? n, HashSet<string> fresh, List<(string id, double x, double y, double w, double h)> placed) =>
        n != null && fresh.Contains(n.Id) && placed.All(r => r.id != n.Id);

    private static (string id, double x, double y, double w, double h) Rect(GraphNode n, Func<GraphNode, (double width, double height)> size)
    {
        var (w, h) = size(n);
        return (n.Id, n.X, n.Y, w, h);
    }

    private static bool Overlaps((string id, double x, double y, double w, double h) r, double x, double y, double w, double h) =>
        x < r.x + r.w + 16 && r.x < x + w + 16 && y < r.y + r.h + 12 && r.y < y + h + 12;

    /// <summary>Longest path from a source, counted only through the arranged nodes.</summary>
    private static Dictionary<string, int> Depths(FluxGraph graph, HashSet<string> set)
    {
        var depth = set.ToDictionary(id => id, _ => 0);
        List<GraphNode> order;
        try { order = GraphEvaluator.Order(graph); }
        catch (InvalidOperationException) { return depth; }
        foreach (var node in order.Where(n => set.Contains(n.Id)))
            foreach (var w in graph.Wires.Where(w => w.From == node.Id && set.Contains(w.To)))
                depth[w.To] = Math.Max(depth[w.To], depth[node.Id] + 1);
        return depth;
    }

    private static double? FeedY(FluxGraph graph, GraphNode node, HashSet<string> set)
    {
        var ys = graph.Wires.Where(w => w.To == node.Id && set.Contains(w.From)).Select(w => graph.Node(w.From)?.Y).Where(y => y != null).Select(y => y!.Value).ToList();
        return ys.Count == 0 ? (double?)null : ys.Average();
    }
}
