using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Core.Graphs;

/// <summary>What a node is. Tool nodes run a RevitFlux tool; the others compute values.</summary>
[JsonConverter(typeof(StringEnumConverter), true)]
public enum NodeKind { Tool, Number, Toggle, Text, Point, Series, Range, Expression, Watch, Item, Elements, Gate, Dispatch }

/// <summary>The kind of value a port carries. A list arriving at a single-value port runs the node once per item.</summary>
[JsonConverter(typeof(StringEnumConverter), true)]
public enum PortType { Number, Integer, Text, Bool, Point, Ids, Any }

/// <summary>
/// A node graph: recorded or hand-built tool calls whose inputs can be edited, wired to sliders
/// and run again. Saved as JSON in ~/.revitflux/graphs.
/// </summary>
public sealed class FluxGraph
{
    /// <summary>2: stable workflow and node ids, and the model element ids were recorded in.</summary>
    public const int Version = 2;

    [JsonProperty("format")] public int Format { get; set; } = Version;
    /// <summary>Stable identity of this workflow: survives renames, moves and re-ordering. What a
    /// run made in a model is bound to it (see <see cref="WorkflowBinding"/>), never to the name.</summary>
    [JsonProperty("workflowId", NullValueHandling = NullValueHandling.Ignore)] public string? WorkflowId { get; set; }
    /// <summary>The model the graph's element ids belong to (its identity key), when it holds
    /// any: recorded calls and picked elements. Null for a graph without element ids.</summary>
    [JsonProperty("recordedIn", NullValueHandling = NullValueHandling.Ignore)] public string? RecordedIn { get; set; }
    [JsonProperty("name")] public string Name { get; set; } = "Untitled";
    [JsonProperty("description", NullValueHandling = NullValueHandling.Ignore)] public string? Description { get; set; }
    [JsonProperty("nodes")] public List<GraphNode> Nodes { get; set; } = new List<GraphNode>();
    [JsonProperty("wires")] public List<GraphWire> Wires { get; set; } = new List<GraphWire>();

    public GraphNode? Node(string id) => Nodes.FirstOrDefault(n => n.Id == id);

    /// <summary>A new node id: n1, n2, ...</summary>
    public string NextId()
    {
        var max = 0;
        foreach (var n in Nodes)
            if (n.Id.Length > 1 && n.Id[0] == 'n' && int.TryParse(n.Id.Substring(1), out var i) && i > max) max = i;
        return "n" + (max + 1);
    }

    public GraphNode Add(GraphNode node)
    {
        if (string.IsNullOrEmpty(node.Id) || Node(node.Id) != null) node.Id = NextId();
        if (string.IsNullOrEmpty(node.Uid) || Nodes.Any(n => n.Uid == node.Uid)) node.Uid = NewId("u-");
        Nodes.Add(node);
        return node;
    }

    /// <summary>Removes a node and every wire touching it.</summary>
    public void Remove(string nodeId)
    {
        Nodes.RemoveAll(n => n.Id == nodeId);
        Wires.RemoveAll(w => w.From == nodeId || w.To == nodeId);
    }

    /// <summary>Connects an output to an input. Replaces what fed that input unless <paramref name="add"/>.</summary>
    public GraphWire? Connect(string from, string fromPort, string to, string toPort, bool add = false)
    {
        if (from == to) return null;
        var source = Node(from);
        var target = Node(to);
        if (source == null || target == null) return null;
        if (!source.OutputNames().Contains(fromPort) || target.FindInput(toPort) == null) return null;
        if (CreatesCycle(from, to)) return null;
        if (!add) Wires.RemoveAll(w => w.To == to && w.ToPort == toPort);
        if (Wires.Any(w => w.From == from && w.FromPort == fromPort && w.To == to && w.ToPort == toPort)) return null;
        var wire = new GraphWire { From = from, FromPort = fromPort, To = to, ToPort = toPort };
        Wires.Add(wire);
        return wire;
    }

    /// <summary>True when <paramref name="to"/> already feeds <paramref name="from"/>.</summary>
    public bool CreatesCycle(string from, string to)
    {
        var seen = new HashSet<string>();
        var stack = new Stack<string>();
        stack.Push(from);
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (id == to) return true;
            if (!seen.Add(id)) continue;
            foreach (var w in Wires.Where(w => w.To == id)) stack.Push(w.From);
        }
        return false;
    }

    public IEnumerable<GraphWire> Into(string nodeId, string port) => Wires.Where(w => w.To == nodeId && w.ToPort == port);

    /// <summary>Numbers, toggles and texts with a name: what a caller can set by name on a run.</summary>
    public IEnumerable<GraphNode> Parameters => Nodes.Where(n => n.IsParameter && !string.IsNullOrEmpty(n.Name));

    public string ToJson() => JsonConvert.SerializeObject(this, Formatting.Indented);

    public static FluxGraph FromJson(string json)
    {
        var graph = JsonConvert.DeserializeObject<FluxGraph>(json) ?? new FluxGraph();
        // A file without "format" is the first version.
        graph.LoadedFormat = JObject.Parse(json)["format"]?.Value<int?>() ?? 1;
        graph.Repair();
        return graph;
    }

    public FluxGraph Clone() => FromJson(JsonConvert.SerializeObject(this));

    /// <summary>Fixes what a hand-written graph may get wrong: missing ids, fixed ports, dangling wires.</summary>
    public void Repair()
    {
        Nodes ??= new List<GraphNode>();
        Wires ??= new List<GraphWire>();
        EnsureIdentity();
        var ids = new HashSet<string>();
        foreach (var node in Nodes)
        {
            if (string.IsNullOrEmpty(node.Id) || !ids.Add(node.Id))
            {
                node.Id = NextId();
                ids.Add(node.Id);
            }
            node.EnsurePorts();
            // A tool node written by hand gets its inputs from its arguments, before its wires are checked.
            if (node.Kind == NodeKind.Tool && node.Inputs.Count == 0 && node.Args != null) node.Inputs = ArgPaths.Inputs(node.Args, out _);
        }
        DroppedWires.Clear();
        Wires.RemoveAll(w =>
        {
            var why = WireProblem(w);
            if (why != null) DroppedWires.Add($"wire {w.From}.{w.FromPort} -> {w.To}.{w.ToPort} dropped: {why}");
            return why != null;
        });
    }

    /// <summary>Gives the workflow and each node a stable id if they have none (format 1 had
    /// none); ids already given are kept for good. Two nodes sharing one (a copied file) split.</summary>
    public void EnsureIdentity()
    {
        WorkflowId ??= NewId("wf-");
        Format = Version;
        var uids = new HashSet<string>();
        foreach (var node in Nodes)
            if (string.IsNullOrEmpty(node.Uid) || !uids.Add(node.Uid!)) { node.Uid = NewId("u-"); uids.Add(node.Uid); }
    }

    /// <summary>Wires the last load left out, with the reason, so a caller can say so.</summary>
    [JsonIgnore] public List<string> DroppedWires { get; } = new List<string>();

    /// <summary>The format the file had when it was read (1 = before stable ids); 0 when made here.</summary>
    [JsonIgnore] public int LoadedFormat { get; private set; }

    /// <summary>A new short random id with a prefix: "wf-1a2b3c4d5e6f".</summary>
    public static string NewId(string prefix) => prefix + Guid.NewGuid().ToString("N").Substring(0, 12);

    private string? WireProblem(GraphWire w)
    {
        if (Node(w.From) is not GraphNode a) return $"no node '{w.From}'";
        if (Node(w.To) is not GraphNode b) return $"no node '{w.To}'";
        if (!a.OutputNames().Contains(w.FromPort))
            return a.OutputNames().Count == 0 ? $"{a.Kind.ToString().ToLowerInvariant()} has no outputs" : $"outputs are {string.Join(", ", a.OutputNames())}";
        if (b.FindInput(w.ToPort) == null) return $"inputs are {string.Join(", ", b.Inputs.Select(i => i.Name))}";
        return null;
    }
}

/// <summary>One node. Which members apply depends on <see cref="Kind"/>.</summary>
public sealed class GraphNode
{
    [JsonProperty("id")] public string Id { get; set; } = "";
    /// <summary>Stable identity: never changes with the title, position, wiring or input order.
    /// What the node made in a model is bound to it.</summary>
    [JsonProperty("uid", NullValueHandling = NullValueHandling.Ignore)] public string? Uid { get; set; }
    [JsonProperty("kind")] public NodeKind Kind { get; set; }
    [JsonProperty("title", NullValueHandling = NullValueHandling.Ignore)] public string? Title { get; set; }
    /// <summary>Parameters: the name a caller sets it by (graph run set:{name:value}).</summary>
    [JsonProperty("name", NullValueHandling = NullValueHandling.Ignore)] public string? Name { get; set; }
    [JsonProperty("x")] public double X { get; set; }
    [JsonProperty("y")] public double Y { get; set; }

    /// <summary>Tool nodes: the tool and its arguments. Inputs write into these by path.</summary>
    [JsonProperty("tool", NullValueHandling = NullValueHandling.Ignore)] public string? Tool { get; set; }
    [JsonProperty("args", NullValueHandling = NullValueHandling.Ignore)] public JObject? Args { get; set; }

    [JsonProperty("inputs")] public List<GraphInput> Inputs { get; set; } = new List<GraphInput>();

    /// <summary>Number: value and slider range. Toggle: value 0/1.</summary>
    [JsonProperty("value", DefaultValueHandling = DefaultValueHandling.Include)] public double Value { get; set; }
    [JsonProperty("min", NullValueHandling = NullValueHandling.Ignore)] public double? Min { get; set; }
    [JsonProperty("max", NullValueHandling = NullValueHandling.Ignore)] public double? Max { get; set; }
    [JsonProperty("step", NullValueHandling = NullValueHandling.Ignore)] public double? Step { get; set; }
    /// <summary>Text: the text. Expression: the formula.</summary>
    [JsonProperty("text", NullValueHandling = NullValueHandling.Ignore)] public string? Text { get; set; }

    /// <summary>Elements: the ids picked in Revit (Text holds a short summary such as "3 Walls").</summary>
    [JsonProperty("ids", NullValueHandling = NullValueHandling.Ignore)] public List<long>? Ids { get; set; }
    /// <summary>Elements: the model they were picked in (its identity key). Numeric ids mean
    /// nothing in another model; a graph never runs them there.</summary>
    [JsonProperty("model", NullValueHandling = NullValueHandling.Ignore)] public string? Model { get; set; }

    /// <summary>Tool nodes that only read the model: their outputs are the ids they found and the
    /// reply. A graph file can ask for this but not decide it: it holds only for tools the catalog
    /// knows as reading, so a file cannot pass a change or an export off as a read.</summary>
    [JsonProperty("reads", DefaultValueHandling = DefaultValueHandling.Ignore)]
    public bool Reads { get => _reads && Tools.EffectCatalog.OnlyReads(Tool); set => _reads = value; }
    private bool _reads;

    [JsonIgnore] public bool IsParameter => Kind is NodeKind.Number or NodeKind.Toggle or NodeKind.Text;

    [JsonIgnore]
    public string DisplayTitle => !string.IsNullOrEmpty(Title) ? Title!
        : Kind == NodeKind.Tool ? Friendly(Tool ?? "Tool")
        : !string.IsNullOrEmpty(Name) ? Name! : Kind.ToString();

    public GraphInput? FindInput(string name) => Inputs.FirstOrDefault(i => i.Name == name);

    public IReadOnlyList<string> OutputNames() => Kind switch
    {
        NodeKind.Tool => Reads ? ReadOutputs : ToolOutputs,
        NodeKind.Watch => Array.Empty<string>(),
        NodeKind.Elements => new[] { "elements" },
        NodeKind.Point => new[] { "point" },
        NodeKind.Series or NodeKind.Range => new[] { "list" },
        NodeKind.Expression => new[] { "result" },
        NodeKind.Item => new[] { "item" },
        NodeKind.Dispatch => new[] { "yes", "no" },
        _ => new[] { "value" }
    };

    /// <summary>added: elements the call created. modified: existing elements it changed. result: its reply.</summary>
    public static readonly string[] ToolOutputs = { "added", "modified", "result" };

    /// <summary>ids: elements a reading tool matched. related: elements nested in those records
    /// (a door's level or host), never mixed into ids. result: its reply.</summary>
    public static readonly string[] ReadOutputs = { "ids", "related", "result" };

    public static PortType OutputType(NodeKind kind, string port) => kind switch
    {
        NodeKind.Tool => port == "result" ? PortType.Any : PortType.Ids,
        NodeKind.Elements => PortType.Ids,
        NodeKind.Number or NodeKind.Series or NodeKind.Range or NodeKind.Expression => PortType.Number,
        NodeKind.Toggle => PortType.Bool,
        NodeKind.Text => PortType.Text,
        NodeKind.Point => PortType.Point,
        _ => PortType.Any
    };

    /// <summary>Gives value nodes their fixed inputs and expressions one input per variable; keeps values already set.</summary>
    public void EnsurePorts()
    {
        Inputs ??= new List<GraphInput>();
        switch (Kind)
        {
            case NodeKind.Point:
                Fixed(("x", PortType.Number, 0), ("y", PortType.Number, 0), ("z", PortType.Number, 0));
                break;
            case NodeKind.Series:
                Fixed(("start", PortType.Number, 0), ("step", PortType.Number, 1000), ("count", PortType.Integer, 5));
                break;
            case NodeKind.Range:
                Fixed(("from", PortType.Number, 0), ("to", PortType.Number, 10000), ("count", PortType.Integer, 5));
                break;
            case NodeKind.Item:
                Fixed(("list", PortType.Any, 0), ("index", PortType.Integer, 0));
                if (FindInput("list")!.Value?.Type == JTokenType.Integer && FindInput("list")!.Value!.Value<long>() == 0)
                    FindInput("list")!.Value = new JArray();
                break;
            case NodeKind.Gate:
                Fixed(("value", PortType.Any, 0), ("when", PortType.Bool, 1));
                break;
            case NodeKind.Dispatch:
                Fixed(("list", PortType.Any, 0), ("pattern", PortType.Any, 1));
                // Defaults read as an empty list and true, not as the numbers 0.0 and 1.0.
                if (FindInput("list")!.Value is JValue { Type: JTokenType.Integer or JTokenType.Float } list && list.Value<double>() == 0)
                    FindInput("list")!.Value = new JArray();
                if (FindInput("pattern")!.Value is JValue { Type: JTokenType.Integer or JTokenType.Float } pattern && pattern.Value<double>() == 1)
                    FindInput("pattern")!.Value = true;
                break;
            case NodeKind.Watch:
                Fixed(("value", PortType.Any, 0));
                Inputs[0].Value = null;
                break;
            case NodeKind.Expression:
                Text ??= "a";
                var vars = FluxExpression.TryVariables(Text) ?? Inputs.Select(i => i.Name).ToList();
                Inputs = vars.Select(v => FindInput(v) ?? new GraphInput { Name = v, Type = PortType.Number, Value = 0 }).ToList();
                break;
            case NodeKind.Number:
                Min ??= Math.Min(0, Value);
                Max ??= Math.Max(Value == 0 ? 10 : Math.Abs(Value) * 2, Min.Value + 1);
                Step ??= NiceStep(Max.Value - Min.Value);
                Inputs.Clear();
                break;
            case NodeKind.Toggle:
            case NodeKind.Text:
                Inputs.Clear();
                break;
            case NodeKind.Elements:
                Inputs.Clear();
                Ids ??= new List<long>();
                break;
        }
    }

    /// <summary>
    /// Whether an output of one type can feed an input of another. Numbers and integers mix;
    /// numbers can be ids, and id lists can feed one id; anything but ids can go into text.
    /// </summary>
    public static bool Fits(PortType from, PortType to)
    {
        if (from == to || to == PortType.Any || from == PortType.Any) return true;
        var numeric = from is PortType.Number or PortType.Integer;
        return to switch
        {
            // A list of ids into one id (elementId) runs the node once per id.
            PortType.Integer => numeric || from == PortType.Bool || from == PortType.Ids,
            PortType.Number => numeric || from == PortType.Bool,
            PortType.Ids => numeric,
            PortType.Text => from != PortType.Ids,
            PortType.Bool => numeric,
            _ => false
        };
    }

    private void Fixed(params (string name, PortType type, double value)[] ports)
    {
        Inputs = ports.Select(p =>
        {
            var existing = FindInput(p.name);
            if (existing != null) { existing.Type = p.type; return existing; }
            return new GraphInput { Name = p.name, Type = p.type, Value = p.value };
        }).ToList();
    }

    /// <summary>A round slider step for a range: 1, 2, 5 times a power of ten, about 1/100 of it.</summary>
    public static double NiceStep(double span)
    {
        if (span <= 0 || double.IsNaN(span) || double.IsInfinity(span)) return 1;
        var raw = span / 100;
        var power = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var unit = raw / power;
        var nice = unit < 1.5 ? 1 : unit < 3.5 ? 2 : unit < 7.5 ? 5 : 10;
        return nice * power;
    }

    public static string Friendly(string tool)
    {
        if (string.IsNullOrEmpty(tool)) return tool;
        var text = tool.Replace('_', ' ');
        return char.ToUpperInvariant(text[0]) + text.Substring(1);
    }
}

/// <summary>An input. On tool nodes <see cref="Path"/> says where in the arguments the value goes.</summary>
public sealed class GraphInput
{
    [JsonProperty("name")] public string Name { get; set; } = "";
    [JsonProperty("type")] public PortType Type { get; set; } = PortType.Any;
    /// <summary>Tool nodes: where the value goes, e.g. data[0].locationLine.p0 or elementIds.</summary>
    [JsonProperty("path", NullValueHandling = NullValueHandling.Ignore)] public string? Path { get; set; }
    /// <summary>Used when nothing is wired in.</summary>
    [JsonProperty("value", NullValueHandling = NullValueHandling.Ignore)] public JToken? Value { get; set; }
}

public sealed class GraphWire
{
    [JsonProperty("from")] public string From { get; set; } = "";
    [JsonProperty("fromPort")] public string FromPort { get; set; } = "";
    [JsonProperty("to")] public string To { get; set; } = "";
    [JsonProperty("toPort")] public string ToPort { get; set; } = "";
}
