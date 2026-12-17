using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Core.Graphs;

/// <summary>Turns recorded calls into a graph and adds sliders to its inputs.</summary>
public static class GraphBuilder
{
    public const double ColumnWidth = 380;
    public const double ParameterOffset = 300;

    /// <summary>
    /// One tool node per call, left to right. A later call that used ids an earlier call created
    /// is wired to that call's "added" output, so a new run acts on the new elements.
    /// </summary>
    public static FluxGraph FromCalls(IEnumerable<RecordedCall> calls, string? name = null)
    {
        var graph = new FluxGraph { Name = string.IsNullOrWhiteSpace(name) ? "Recorded task" : name!.Trim() };
        AddCalls(graph, calls, 0, 0);
        return graph;
    }

    /// <summary>Adds calls to a graph, starting at (x, y); returns the new nodes.</summary>
    /// <summary>The model key of a graph holding ids recorded in more than one model.</summary>
    public const string MixedModels = "mixed:several models";

    public static List<GraphNode> AddCalls(FluxGraph graph, IEnumerable<RecordedCall> calls, double x, double y)
    {
        var made = new List<(GraphNode node, RecordedCall call)>();
        var column = 0;
        foreach (var call in calls.OrderBy(c => c.Id))
        {
            var args = (JObject)call.Args.DeepClone();
            var node = graph.Add(new GraphNode
            {
                Kind = NodeKind.Tool,
                Tool = call.Tool,
                Args = args,
                Inputs = ArgPaths.Inputs(args, out _),
                X = x + ParameterOffset + column * ColumnWidth,
                Y = y
            });
            column++;
            Wire(graph, node, made);
            made.Add((node, call));
        }
        PlaceItems(graph, made.Select(m => m.node));
        // Recorded ids belong to the model the calls ran in; calls from two models mixed in one
        // graph hold ids that are right in neither, so such a graph runs nowhere.
        foreach (var model in made.Select(m => m.call.Model).Where(m => m != null).Distinct())
        {
            if (graph.RecordedIn == null) graph.RecordedIn = model;
            else if (graph.RecordedIn != model) graph.RecordedIn = MixedModels;
        }
        return made.Select(m => m.node).ToList();
    }

    /// <summary>
    /// List item nodes go in a column right after the call whose new ids they pick, and later calls
    /// move right to make room, so their wires run left to right.
    /// </summary>
    private static void PlaceItems(FluxGraph graph, IEnumerable<GraphNode> tools)
    {
        double shift = 0;
        foreach (var tool in tools.OrderBy(n => n.X).ToList())
        {
            tool.X += shift;
            var items = graph.Nodes.Where(n => n.Kind == NodeKind.Item && graph.Into(n.Id, "list").Any(w => w.From == tool.Id)).ToList();
            for (var i = 0; i < items.Count; i++)
            {
                items[i].X = tool.X + 350;
                items[i].Y = tool.Y + i * 130;
            }
            if (items.Count > 0) shift += 300;
        }
    }

    private static void Wire(FluxGraph graph, GraphNode node, List<(GraphNode node, RecordedCall call)> earlier)
    {
        foreach (var input in node.Inputs)
        {
            if (input.Type == PortType.Ids && input.Value is JArray list && list.Count > 0)
            {
                var wanted = new HashSet<long>(list.Select(t => t.Value<long>()));
                var sources = earlier.Where(e => e.call.Added.Count > 0 && e.call.Added.All(wanted.Contains)).ToList();
                var covered = new HashSet<long>(sources.SelectMany(s => s.call.Added));
                if (sources.Count > 0 && covered.SetEquals(wanted))
                    foreach (var s in sources) graph.Connect(s.node.Id, "added", node.Id, input.Name, add: true);
            }
            else if (input.Type == PortType.Integer && input.Path != null && ArgPaths.LooksLikeId(input.Path)
                     && input.Value?.Type == JTokenType.Integer)
            {
                var id = input.Value.Value<long>();
                var source = earlier.LastOrDefault(e => e.call.Added.Contains(id));
                if (source.node == null) continue;
                if (source.call.Added.Count == 1)
                {
                    graph.Connect(source.node.Id, "added", node.Id, input.Name);
                    continue;
                }
                // One of several new elements: pick it by its place in the list.
                var index = source.call.Added.ToList().IndexOf(id);
                var item = graph.Nodes.FirstOrDefault(n => n.Kind == NodeKind.Item
                    && graph.Into(n.Id, "list").Any(w => w.From == source.node.Id)
                    && GraphEvaluator.ToDouble(n.FindInput("index")!.Value) == index);
                if (item == null)
                {
                    var below = graph.Nodes.Count(n => n.Kind == NodeKind.Item);
                    item = graph.Add(new GraphNode { Kind = NodeKind.Item, X = source.node.X + 20 + below % 2 * 270, Y = source.node.Y + 520 + below / 2 * 150 });
                    item.EnsurePorts();
                    item.FindInput("index")!.Value = index;
                    graph.Connect(source.node.Id, "added", item.Id, "list");
                }
                graph.Connect(item.Id, "item", node.Id, input.Name);
            }
        }
    }

    /// <summary>
    /// Feeds an input from a new slider (number), toggle, text or point node that starts at the
    /// input's current value. Returns the new node, or null when the input cannot take one.
    /// </summary>
    public static GraphNode? Expose(FluxGraph graph, string nodeId, string inputName, string? name = null,
        double? min = null, double? max = null, double? step = null)
    {
        var target = graph.Node(nodeId);
        var input = target?.FindInput(inputName);
        if (target == null || input == null) return null;

        var index = graph.Wires.Count(w => w.To == nodeId);
        var node = new GraphNode
        {
            Title = name ?? input.Name,
            X = target.X - ParameterOffset,
            Y = target.Y + index * 96
        };
        string port;
        switch (input.Type)
        {
            case PortType.Number:
            case PortType.Integer:
            {
                var value = input.Value == null ? 0 : GraphEvaluator.ToDouble(input.Value);
                node.Kind = NodeKind.Number;
                node.Value = value;
                node.Min = min ?? (value >= 0 ? 0 : value * 2);
                node.Max = max ?? (value > 0 ? value * 2 : value < 0 ? 0 : 10);
                if (node.Max <= node.Min) node.Max = node.Min + 1;
                node.Step = step ?? (input.Type == PortType.Integer ? Math.Max(1, Math.Round(GraphNode.NiceStep(node.Max.Value - node.Min.Value))) : GraphNode.NiceStep(node.Max.Value - node.Min.Value));
                port = "value";
                break;
            }
            case PortType.Bool:
                node.Kind = NodeKind.Toggle;
                node.Value = input.Value?.Type == JTokenType.Boolean && input.Value.Value<bool>() ? 1 : 0;
                port = "value";
                break;
            case PortType.Text:
                node.Kind = NodeKind.Text;
                node.Text = input.Value?.Type == JTokenType.String ? input.Value.Value<string>() : input.Value?.ToString();
                port = "value";
                break;
            case PortType.Point:
            {
                node.Kind = NodeKind.Point;
                node.EnsurePorts();
                if (input.Value is JObject p)
                    foreach (var axis in new[] { "x", "y", "z" })
                        node.FindInput(axis)!.Value = p[axis] ?? p[axis.ToUpperInvariant()] ?? new JValue(0);
                port = "point";
                break;
            }
            default:
                return null;
        }
        if (node.Kind != NodeKind.Point) node.Name = UniqueName(graph, name ?? BaseName(input.Name));
        node.EnsurePorts();
        graph.Add(node);
        graph.Connect(node.Id, port, nodeId, inputName);
        // "height [0]" with "height [1]" recorded at the same value: one slider for both walls.
        if (input.Type != PortType.Point)
            foreach (var twin in target.Inputs.Where(i => i != input && i.Type == input.Type && BaseName(i.Name) == BaseName(input.Name)
                                                          && JToken.DeepEquals(i.Value, input.Value) && !graph.Into(nodeId, i.Name).Any()))
                graph.Connect(node.Id, port, nodeId, twin.Name);
        return node;
    }

    /// <summary>"height [1]" becomes "height".</summary>
    public static string BaseName(string inputName)
    {
        var at = inputName.IndexOf(" [", StringComparison.Ordinal);
        return at > 0 ? inputName.Substring(0, at) : inputName;
    }

    public static string UniqueName(FluxGraph graph, string name)
    {
        var taken = new HashSet<string>(graph.Nodes.Where(n => !string.IsNullOrEmpty(n.Name)).Select(n => n.Name!), StringComparer.OrdinalIgnoreCase);
        if (!taken.Contains(name)) return name;
        for (var i = 2; ; i++)
            if (!taken.Contains(name + " " + i)) return name + " " + i;
    }

    /// <summary>Sets parameters by name before a run. Returns the names that matched nothing.</summary>
    public static List<string> Apply(FluxGraph graph, JObject? values)
    {
        var unknown = new List<string>();
        if (values == null) return unknown;
        foreach (var prop in values.Properties())
        {
            var node = graph.Parameters.FirstOrDefault(n => string.Equals(n.Name, prop.Name, StringComparison.OrdinalIgnoreCase))
                       ?? graph.Node(prop.Name);
            if (node == null || !node.IsParameter) { unknown.Add(prop.Name); continue; }
            switch (node.Kind)
            {
                case NodeKind.Number:
                    node.Value = GraphEvaluator.ToDouble(prop.Value);
                    // A value set by name may go past the slider: widen it rather than clamp.
                    if (node.Value < node.Min) node.Min = node.Value;
                    if (node.Value > node.Max) node.Max = node.Value;
                    break;
                case NodeKind.Toggle:
                    node.Value = GraphEvaluator.Coerce(prop.Value, PortType.Bool).Value<bool>() ? 1 : 0;
                    break;
                case NodeKind.Text:
                    node.Text = prop.Value.Type == JTokenType.String ? prop.Value.Value<string>() : prop.Value.ToString();
                    break;
            }
        }
        return unknown;
    }
}
