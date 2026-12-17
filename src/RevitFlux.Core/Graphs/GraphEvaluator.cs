using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Core.Graphs;

public enum NodeStatus { Idle, Done, Skipped, Failed }

/// <summary>What one tool call inside a graph run did.</summary>
public sealed class ToolOutcome
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public List<long> Added { get; } = new List<long>();
    public List<long> Modified { get; } = new List<long>();
    public JToken? Result { get; set; }

    public static ToolOutcome Fail(string error) => new ToolOutcome { Success = false, Error = error };
}

/// <summary>
/// Which call of a tool node is running: its index among the items, and the elements this
/// item is about (an element id that came in per item). A run binds what the call made to the
/// node and these elements, so re-ordering the items never swaps outputs.
/// </summary>
public sealed class ItemContext
{
    public GraphNode Node { get; set; } = new GraphNode();
    public int Index { get; set; }
    public int Count { get; set; }
    public List<long> ElementRefs { get; } = new List<long>();
}

/// <summary>The state of one node after a run.</summary>
public sealed class NodeState
{
    public NodeStatus Status { get; set; }
    public string? Message { get; set; }
    /// <summary>How many times a tool node ran (once per list item).</summary>
    public int Runs { get; set; }
    /// <summary>How long the node took, in milliseconds.</summary>
    public long Ms { get; set; }
    public Dictionary<string, JToken> Outputs { get; } = new Dictionary<string, JToken>();
}

/// <summary>The result of a whole run.</summary>
public sealed class GraphRun
{
    public bool Success { get; set; } = true;
    public string? Error { get; set; }
    /// <summary>The node that failed, if any.</summary>
    public string? FailedNode { get; set; }
    public Dictionary<string, NodeState> Nodes { get; } = new Dictionary<string, NodeState>();
    public List<long> Added { get; } = new List<long>();
    /// <summary>Elements that existed before the run and were changed by it, each counted once.</summary>
    public int Modified => ModifiedIds.Count(id => !Added.Contains(id));
    internal HashSet<long> ModifiedIds { get; } = new HashSet<long>();
    public int ToolCalls { get; set; }
    public long ElapsedMs { get; set; }
}

/// <summary>
/// Runs a graph: value nodes compute, tool nodes call <see cref="Runner"/>. Order follows the
/// wires. A list that reaches a single-value input runs the node once per item (the longest list
/// wins; shorter ones repeat their last item). Stops at the first failed tool call.
/// </summary>
public sealed class GraphEvaluator
{
    /// <summary>Most tool calls one run may make.</summary>
    public const int MaxToolCalls = 500;
    /// <summary>Most items a Series or Range may produce.</summary>
    public const int MaxListItems = 1000;

    public delegate ToolOutcome ToolRunner(GraphNode node, JObject args);

    private readonly ToolRunner _runner;

    public GraphEvaluator(ToolRunner runner) => _runner = runner;

    /// <summary>The call being made now (set right before the runner is called).</summary>
    public ItemContext? Current { get; private set; }

    /// <summary>Tool nodes to leave out (the canvas can mute a node). Values still flow through.</summary>
    public ISet<string> Muted { get; set; } = new HashSet<string>();

    public GraphRun Run(FluxGraph graph)
    {
        var clock = Stopwatch.StartNew();
        var run = new GraphRun();
        foreach (var node in graph.Nodes) run.Nodes[node.Id] = new NodeState();

        List<GraphNode> order;
        try { order = Order(graph); }
        catch (InvalidOperationException ex)
        {
            run.Success = false;
            run.Error = ex.Message;
            return run;
        }

        var failed = false;
        foreach (var node in order)
        {
            var state = run.Nodes[node.Id];
            if (failed)
            {
                state.Status = NodeStatus.Skipped;
                continue;
            }
            var started = clock.ElapsedMilliseconds;
            try
            {
                if (node.Kind == NodeKind.Tool)
                {
                    if (Muted.Contains(node.Id))
                    {
                        state.Status = NodeStatus.Skipped;
                        state.Message = "Muted";
                        foreach (var output in node.OutputNames()) state.Outputs[output] = new JArray();
                        continue;
                    }
                    RunTool(graph, node, state, run);
                }
                else
                {
                    Compute(graph, node, state, run);
                }
                if (state.Status != NodeStatus.Failed) state.Status = NodeStatus.Done;
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException or OverflowException)
            {
                state.Status = NodeStatus.Failed;
                state.Message = ex.Message;
            }
            state.Ms = clock.ElapsedMilliseconds - started;

            if (state.Status == NodeStatus.Failed)
            {
                failed = true;
                run.Success = false;
                run.FailedNode = node.Id;
                run.Error = $"{node.DisplayTitle}: {state.Message}";
            }
        }
        run.ElapsedMs = clock.ElapsedMilliseconds;
        return run;
    }

    /// <summary>A short look at a value for a tooltip: "12 ids: 345, 346, 347, …", a number, a point, a text.</summary>
    public static string Preview(JToken? value, bool ids = false)
    {
        switch (value)
        {
            case null:
                return "nothing";
            case JArray list when list.Count == 0:
                return ids ? "no elements" : "empty list";
            case JArray list:
            {
                var head = string.Join(", ", list.Take(4).Select(t => Preview(t)));
                var noun = ids ? (list.Count == 1 ? "id" : "ids") : (list.Count == 1 ? "item" : "items");
                return $"{list.Count} {noun}: {head}{(list.Count > 4 ? ", …" : "")}";
            }
            case JObject o when o["x"] != null && o["y"] != null:
                return $"({Number(o["x"])}, {Number(o["y"])}{(o["z"] != null ? ", " + Number(o["z"]) : "")})";
            case JObject o:
                var text = o.ToString(Newtonsoft.Json.Formatting.None);
                return text.Length > 80 ? text.Substring(0, 77) + "…" : text;
            case JValue v when v.Type is JTokenType.Float or JTokenType.Integer:
                return Number(v);
            default:
                var s = value.ToString();
                return s.Length > 80 ? s.Substring(0, 77) + "…" : s;
        }
    }

    private static string Number(JToken? t) =>
        t == null ? "?" : Math.Round(ToDouble(t), 3).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Nodes in an order where every node comes after what feeds it; position breaks ties (left to right, top to bottom).</summary>
    public static List<GraphNode> Order(FluxGraph graph)
    {
        var pending = graph.Nodes.ToDictionary(n => n.Id, n => graph.Wires.Where(w => w.To == n.Id).Select(w => w.From).Distinct().Count());
        var ready = new List<GraphNode>(graph.Nodes.Where(n => pending[n.Id] == 0));
        var order = new List<GraphNode>();
        while (ready.Count > 0)
        {
            var next = ready.OrderBy(n => n.X).ThenBy(n => n.Y).First();
            ready.Remove(next);
            order.Add(next);
            foreach (var target in graph.Wires.Where(w => w.From == next.Id).Select(w => w.To).Distinct())
            {
                if (--pending[target] == 0) ready.Add(graph.Node(target)!);
            }
        }
        if (order.Count != graph.Nodes.Count) throw new InvalidOperationException("The wires form a loop");
        return order;
    }

    /// <summary>The value of an input: what is wired in (several wires join into one list), else its own value.</summary>
    private static JToken? InputValue(FluxGraph graph, GraphNode node, GraphInput input, GraphRun run)
    {
        var wires = graph.Into(node.Id, input.Name).ToList();
        if (wires.Count == 0) return input.Value;
        var values = new List<JToken>();
        foreach (var w in wires)
        {
            if (!run.Nodes.TryGetValue(w.From, out var source) || !source.Outputs.TryGetValue(w.FromPort, out var v)) continue;
            values.Add(v);
        }
        if (values.Count == 1) return values[0];
        var joined = new JArray();
        foreach (var v in values)
        {
            if (v is JArray a) foreach (var item in a) joined.Add(item.DeepClone());
            else joined.Add(v.DeepClone());
        }
        return joined;
    }

    private void RunTool(FluxGraph graph, GraphNode node, NodeState state, GraphRun run)
    {
        if (string.IsNullOrEmpty(node.Tool)) throw new ArgumentException("No tool chosen");
        var template = node.Args ?? new JObject();

        // Ids inputs take a whole list; other inputs run the node once per item.
        var values = new List<(GraphInput input, JToken? value, bool perItem)>();
        var count = 1;
        string? emptyIds = null;
        foreach (var input in node.Inputs)
        {
            var value = InputValue(graph, node, input, run);
            var wired = graph.Into(node.Id, input.Name).Any();
            if (input.Type == PortType.Ids)
            {
                var ids = Ids(value);
                // Wired elements that came out empty (nothing found, a muted node): nothing to act on.
                if (wired && ids is JArray { Count: 0 }) emptyIds ??= input.Name;
                values.Add((input, ids, false));
                continue;
            }
            // A recorded list value (e.g. a color [r,g,b]) is one value; only wired lists iterate.
            var perItem = wired && value is JArray;
            if (perItem)
            {
                var n = ((JArray)value!).Count;
                if (n == 0) count = 0;
                else if (count != 0) count = Math.Max(count, n);
            }
            values.Add((input, value, perItem));
        }

        state.Outputs["added"] = new JArray();
        state.Outputs["modified"] = new JArray();
        var results = new JArray();
        state.Outputs["result"] = results;
        if (count == 0)
        {
            state.Message = "No items: an empty list came in";
            return;
        }
        if (emptyIds != null)
        {
            state.Message = $"No elements came into {emptyIds}: not run";
            return;
        }
        if (run.ToolCalls + count > MaxToolCalls)
            throw new InvalidOperationException($"This run would make more than {MaxToolCalls} tool calls");

        var added = (JArray)state.Outputs["added"];
        var modified = (JArray)state.Outputs["modified"];
        for (var i = 0; i < count; i++)
        {
            var args = (JObject)template.DeepClone();
            foreach (var (input, value, perItem) in values)
            {
                if (string.IsNullOrEmpty(input.Path)) continue;
                var v = perItem ? Item((JArray)value!, i) : value;
                ArgPaths.Set(args, input.Path!, Coerce(v, input.Type));
            }
            run.ToolCalls++;
            var context = new ItemContext { Node = node, Index = i, Count = count };
            foreach (var (input, value, perItem) in values)
            {
                if (!perItem || input.Type is not (PortType.Integer or PortType.Ids)) continue;
                if (Item((JArray)value!, i) is JValue { Type: JTokenType.Integer } v) context.ElementRefs.Add(v.Value<long>());
            }
            Current = context;
            var outcome = _runner(node, args);
            Current = null;
            state.Runs++;
            if (!outcome.Success)
            {
                state.Status = NodeStatus.Failed;
                state.Message = count > 1 ? $"Item {i + 1} of {count}: {outcome.Error}" : outcome.Error;
                return;
            }
            foreach (var id in outcome.Added) { added.Add(id); run.Added.Add(id); }
            foreach (var id in outcome.Modified) modified.Add(id);
            foreach (var id in outcome.Modified) run.ModifiedIds.Add(id);
            results.Add(outcome.Result ?? JValue.CreateNull());
        }
        if (node.Reads)
        {
            var found = FoundIds(results);
            state.Outputs["ids"] = found;
            state.Outputs["related"] = RelatedIds(results);
            state.Message = found.Count == 0 ? "Found nothing" : $"Found {found.Count}" + (count > 1 ? $" · {count} runs" : "");
        }
        else state.Message = Describe(added.Count, modified.Count, count);
        if (count == 1) state.Outputs["result"] = results[0];
    }

    private static readonly HashSet<string> IdFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "id", "elementId", "elementIds", "ids", "createdElementIds", "createdIds", "newIds" };

    /// <summary>
    /// The matched element ids in a reply: the id fields (id, elementId, elementIds, ...) of the
    /// records a reply lists, and the id column of a table {columns, rows}. A record is an object
    /// with an id field; objects nested inside a record (its level, host, room) are related
    /// elements, not matches: see <see cref="RelatedIds"/>. Each id once, in order, exact (no
    /// floating-point round trip).
    /// </summary>
    public static JArray FoundIds(JToken? reply) => Collect(reply, related: false);

    /// <summary>Ids of records nested inside matched records (a door's level or host), each once.</summary>
    public static JArray RelatedIds(JToken? reply) => Collect(reply, related: true);

    private static JArray Collect(JToken? reply, bool related)
    {
        var seen = new HashSet<long>();
        var matched = new HashSet<long>();
        var ids = new JArray();
        var nested = new List<long>();
        void Add(JToken? t, bool inside)
        {
            switch (t)
            {
                case JArray a: foreach (var x in a) Add(x, inside); break;
                case JValue v when v.Type == JTokenType.Integer:
                    var n = v.Value<long>();
                    if (n <= 0) break;
                    if (inside) nested.Add(n);
                    else if (seen.Add(n)) { ids.Add(n); matched.Add(n); }
                    break;
            }
        }
        // One element's record carries a single id; plural id lists describe a collection.
        bool IsRecord(JObject o) => o["id"] is JValue || o["elementId"] is JValue;
        void Walk(JToken? t, bool inside)
        {
            switch (t)
            {
                case JArray a:
                    foreach (var x in a) Walk(x, inside);
                    break;
                case JObject o:
                    if (o["columns"] is JArray columns && o["rows"] is JArray rows)
                    {
                        var at = columns.Select(c => c.ToString()).ToList().FindIndex(c => IdFields.Contains(c));
                        if (at >= 0) foreach (var row in rows.OfType<JArray>()) if (row.Count > at) Add(row[at], inside);
                    }
                    // Everything below a record belongs to that record: it is related, not matched.
                    var below = inside || IsRecord(o);
                    foreach (var p in o.Properties())
                    {
                        if (IdFields.Contains(p.Name)) Add(p.Value, inside);
                        else if (p.Value is JObject or JArray) Walk(p.Value, below);
                    }
                    break;
            }
        }
        Walk(reply, false);
        if (!related) return ids;
        var result = new JArray();
        var once = new HashSet<long>();
        foreach (var n in nested) if (!matched.Contains(n) && once.Add(n)) result.Add(n);
        return result;
    }

    private static string Describe(int added, int modified, int runs)
    {
        var parts = new List<string>();
        if (added > 0) parts.Add($"{added} added");
        if (modified > 0) parts.Add($"{modified} modified");
        if (runs > 1) parts.Add($"{runs} runs");
        return parts.Count == 0 ? "No changes" : string.Join(" · ", parts);
    }

    private static JToken Item(JArray list, int i) => list[Math.Min(i, list.Count - 1)];

    /// <summary>Any value as a flat list of element ids.</summary>
    private static JArray Ids(JToken? value)
    {
        var ids = new JArray();
        void Add(JToken? t)
        {
            switch (t)
            {
                case JArray a: foreach (var x in a) Add(x); break;
                // Integers stay exact; a double cannot hold every 64-bit id.
                case JValue v when v.Type == JTokenType.Integer: ids.Add(v.Value<long>()); break;
                case JValue v when v.Type == JTokenType.Float:
                    var d = v.Value<double>();
                    if (d != Math.Floor(d)) throw new ArgumentException($"{d} is not an element id");
                    ids.Add((long)d);
                    break;
                case JValue v when v.Type == JTokenType.String && long.TryParse(v.Value<string>(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n): ids.Add(n); break;
            }
        }
        Add(value);
        return ids;
    }

    /// <summary>Makes a value fit its input: 1500.0 into an integer, "1" into a toggle, a number into a point's x.</summary>
    public static JToken Coerce(JToken? value, PortType type)
    {
        if (value == null || value.Type == JTokenType.Null) return JValue.CreateNull();
        switch (type)
        {
            case PortType.Number:
                return new JValue(ToDouble(value));
            case PortType.Integer:
                return new JValue((long)Math.Round(ToDouble(value)));
            case PortType.Bool:
                return value.Type == JTokenType.Boolean ? value.DeepClone()
                    : value.Type == JTokenType.String ? new JValue(string.Equals(value.Value<string>(), "true", StringComparison.OrdinalIgnoreCase) || value.Value<string>() == "1")
                    : new JValue(ToDouble(value) != 0);
            case PortType.Text:
                return value.Type == JTokenType.String ? value.DeepClone()
                    : value is JValue v ? new JValue(Convert.ToString(v.Value, CultureInfo.InvariantCulture)) : new JValue(value.ToString(Newtonsoft.Json.Formatting.None));
            case PortType.Point:
                if (value is JObject p) return p.DeepClone();
                throw new ArgumentException("A point input needs a point {x, y, z}");
            default:
                return value.DeepClone();
        }
    }

    public static double ToDouble(JToken? value)
    {
        if (value == null) return 0;
        switch (value.Type)
        {
            case JTokenType.Integer:
            case JTokenType.Float:
                return value.Value<double>();
            case JTokenType.Boolean:
                return value.Value<bool>() ? 1 : 0;
            case JTokenType.String:
                if (double.TryParse(value.Value<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
                throw new FormatException($"'{value}' is not a number");
            case JTokenType.Array:
                var a = (JArray)value;
                if (a.Count == 1) return ToDouble(a[0]);
                throw new FormatException("A list came in where one number was expected");
            case JTokenType.Null:
                return 0;
            default:
                throw new FormatException("Not a number");
        }
    }

    private static void Compute(FluxGraph graph, GraphNode node, NodeState state, GraphRun run)
    {
        JToken Value(string name) => InputValue(graph, node, node.FindInput(name)!, run) ?? new JValue(0);

        switch (node.Kind)
        {
            case NodeKind.Number:
                state.Outputs["value"] = new JValue(node.Value);
                state.Message = Format(node.Value);
                break;
            case NodeKind.Toggle:
                state.Outputs["value"] = new JValue(node.Value != 0);
                break;
            case NodeKind.Text:
                state.Outputs["value"] = new JValue(node.Text ?? "");
                break;
            case NodeKind.Point:
            {
                var result = Zip(new[] { Value("x"), Value("y"), Value("z") },
                    v => new JObject { ["x"] = v[0], ["y"] = v[1], ["z"] = v[2] });
                state.Outputs["point"] = result;
                state.Message = result is JArray pts ? $"{pts.Count} points" : null;
                break;
            }
            case NodeKind.Series:
            {
                var start = ToDouble(Value("start"));
                var step = ToDouble(Value("step"));
                var n = Count(ToDouble(Value("count")));
                var list = new JArray();
                for (var i = 0; i < n; i++) list.Add(Round(start + step * i));
                state.Outputs["list"] = list;
                state.Message = Preview(list);
                break;
            }
            case NodeKind.Range:
            {
                var from = ToDouble(Value("from"));
                var to = ToDouble(Value("to"));
                var n = Count(ToDouble(Value("count")));
                var list = new JArray();
                for (var i = 0; i < n; i++) list.Add(Round(n == 1 ? from : from + (to - from) * i / (n - 1)));
                state.Outputs["list"] = list;
                state.Message = Preview(list);
                break;
            }
            case NodeKind.Expression:
            {
                var formula = FluxExpression.Parse(node.Text ?? "");
                var names = node.Inputs.Select(i => i.Name).ToList();
                var inputs = names.Select(n => Value(n)).ToArray();
                var result = Zip(inputs, v =>
                {
                    var map = new Dictionary<string, double>();
                    for (var i = 0; i < names.Count; i++) map[names[i]] = ToDouble(v[i]);
                    var x = formula.Evaluate(map);
                    if (double.IsNaN(x) || double.IsInfinity(x)) throw new FormatException("The result is not a number (division by zero?)");
                    return new JValue(Round(x));
                });
                state.Outputs["result"] = result;
                state.Message = result is JArray list ? Preview(list) : Format(ToDouble(result));
                break;
            }
            case NodeKind.Item:
            {
                var list = Value("list") as JArray ?? new JArray(Value("list"));
                var index = Value("index");
                JToken Pick(JToken i)
                {
                    var k = (int)Math.Round(ToDouble(i));
                    // Negative counts from the end, like -1 for the last item.
                    var at = k < 0 ? list.Count + k : k;
                    if (at < 0 || at >= list.Count)
                        throw new ArgumentException(list.Count == 0 ? "The list is empty" : $"Item {k} is outside a list of {list.Count}");
                    return list[at].DeepClone();
                }
                var picked = index is JArray many ? new JArray(many.Select(Pick)) : Pick(index);
                state.Outputs["item"] = picked;
                state.Message = Preview(picked);
                break;
            }
            case NodeKind.Elements:
            {
                var ids = new JArray((node.Ids ?? new List<long>()).Select(id => (object)id).ToArray());
                state.Outputs["elements"] = ids;
                state.Message = ids.Count == 0 ? "Nothing picked" : null;
                break;
            }
            case NodeKind.Gate:
            {
                // An if: the value passes when the condition holds, else an empty list goes on,
                // and a tool fed only an empty list does not run.
                var when = Value("when");
                if (when is JArray { Count: > 1 }) throw new ArgumentException("when needs one condition; use Dispatch to split a list");
                var open = Truthy(when is JArray one ? one.FirstOrDefault() : when);
                state.Outputs["value"] = open ? Value("value").DeepClone() : new JArray();
                state.Message = open ? "Open: passes " + Preview(Value("value")) : "Closed: nothing passes";
                break;
            }
            case NodeKind.Dispatch:
            {
                // Splits a list by a true/false pattern (repeated when shorter than the list).
                var list = Value("list") as JArray ?? new JArray(Value("list"));
                var pattern = Value("pattern") as JArray ?? new JArray(Value("pattern"));
                if (pattern.Count == 0) throw new ArgumentException("The pattern is empty");
                var yes = new JArray();
                var no = new JArray();
                for (var i = 0; i < list.Count; i++) (Truthy(pattern[i % pattern.Count]) ? yes : no).Add(list[i].DeepClone());
                state.Outputs["yes"] = yes;
                state.Outputs["no"] = no;
                state.Message = $"{yes.Count} yes · {no.Count} no";
                break;
            }
            case NodeKind.Watch:
            {
                var value = Value("value");
                state.Outputs["value"] = value;
                state.Message = Preview(value);
                break;
            }
        }
    }

    /// <summary>True, 1, "true", "yes", any non-zero number, a non-empty text or list.</summary>
    public static bool Truthy(JToken? value) => value switch
    {
        null => false,
        JArray a => a.Count > 0,
        JObject => true,
        _ when value.Type == JTokenType.Null => false,
        _ when value.Type == JTokenType.Boolean => value.Value<bool>(),
        _ when value.Type is JTokenType.Integer or JTokenType.Float => value.Value<double>() != 0,
        _ when value.Type == JTokenType.String => value.Value<string>()!.Trim().ToLowerInvariant() is var s && s.Length > 0 && s is not ("false" or "0" or "no" or "off"),
        _ => true
    };

    private static int Count(double value)
    {
        var n = (int)Math.Round(value);
        if (n < 0) throw new ArgumentException("count cannot be negative");
        if (n > MaxListItems) throw new ArgumentException($"count is capped at {MaxListItems}");
        return n;
    }

    /// <summary>Applies <paramref name="make"/> item by item when any input is a list (longest list), else once.</summary>
    private static JToken Zip(JToken[] inputs, Func<JToken[], JToken> make)
    {
        var lists = inputs.Select(i => i as JArray).ToArray();
        if (lists.All(l => l == null)) return make(inputs);
        if (lists.Any(l => l != null && l.Count == 0)) return new JArray();
        var n = lists.Where(l => l != null).Max(l => l!.Count);
        if (n > MaxListItems) throw new ArgumentException($"Lists are capped at {MaxListItems} items");
        var result = new JArray();
        for (var i = 0; i < n; i++)
            result.Add(make(inputs.Select((v, k) => lists[k] != null ? Item(lists[k]!, i) : v).ToArray()));
        return result;
    }

    private static double Round(double x) => Math.Round(x, 9);

    public static string Format(double x) => Math.Round(x, 6).ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>A short view of a value: "3 items: 0, 1000, 2000" or the value itself.</summary>
    public static string Preview(JToken? value)
    {
        if (value == null || value.Type == JTokenType.Null) return "Nothing";
        if (value is JArray list)
        {
            var head = string.Join(", ", list.Take(4).Select(Short));
            return list.Count == 0 ? "Empty list" : $"{list.Count} item{(list.Count == 1 ? "" : "s")}: {head}{(list.Count > 4 ? ", …" : "")}";
        }
        return Short(value);
    }

    private static string Short(JToken t)
    {
        if (t.Type is JTokenType.Float or JTokenType.Integer) return Format(t.Value<double>());
        if (t is JObject o && ArgPaths.IsPoint(o))
            return "(" + string.Join(", ", o.Properties().Select(p => Format(p.Value.Value<double>()))) + ")";
        var s = t.Type == JTokenType.String ? t.Value<string>() ?? "" : t.ToString(Newtonsoft.Json.Formatting.None);
        return s.Length <= 60 ? s : s.Substring(0, 59) + "…";
    }
}
