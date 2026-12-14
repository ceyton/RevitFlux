using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Core.Graphs;

/// <summary>
/// Small edits to a graph in one go, all or nothing, so the assistant does not resend the whole
/// graph. A node is named by its id or by a ref an earlier add in the same patch gave it.
/// <code>
/// {"add":"w","entry":"Pick elements"}                      a library entry by title
/// {"add":"m","tool":"modify_element","args":{...}}           any tool (reads?:true for a lookup)
/// {"add":"h","kind":"number","name":"height","value":3000,"min":2500,"max":6000}
/// {"wire":"w.elements","to":"m.elementIds"}                  add?:true keeps other wires on that input
/// {"unwire":"m.elementIds"}
/// {"set":"m.translation","value":{"x":1000,"y":0,"z":0}}     an input's value; "h" alone sets a parameter
/// {"remove":"n3"}
/// </code>
/// </summary>
public static class GraphPatch
{
    public static FluxGraph Apply(FluxGraph graph, JArray ops, Func<string, bool>? knownTool,
        out Dictionary<string, string> refs, out List<string> problems)
    {
        var result = graph.Clone();
        refs = new Dictionary<string, string>(StringComparer.Ordinal);
        problems = new List<string>();
        var added = new List<string>();
        var i = 0;
        foreach (var token in ops)
        {
            i++;
            if (token is not JObject op)
            {
                problems.Add($"op {i}: not an object");
                continue;
            }
            try
            {
                var problem = One(result, op, knownTool, refs, added);
                if (problem != null) problems.Add($"op {i}: {problem}");
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidCastException or Newtonsoft.Json.JsonException)
            {
                problems.Add($"op {i}: {ex.Message}");
            }
        }
        if (problems.Count > 0) return graph;
        try { GraphEvaluator.Order(result); }
        catch (InvalidOperationException ex)
        {
            problems.Add(ex.Message);
            return graph;
        }
        GraphLayout.PlaceNew(result, added.Where(id => result.Node(id) != null));
        return result;
    }

    private static string? One(FluxGraph graph, JObject op, Func<string, bool>? knownTool, Dictionary<string, string> refs, List<string> added)
    {
        if (op["add"] != null) return Add(graph, op, knownTool, refs, added);
        if (op["wire"] != null)
        {
            if (!Port(graph, refs, op["wire"]!.ToString(), out var from, out var fromPort, out var e1)) return e1;
            if (!Port(graph, refs, op["to"]?.ToString() ?? "", out var to, out var toPort, out var e2)) return e2;
            var source = graph.Node(from)!;
            var target = graph.Node(to)!;
            if (!source.OutputNames().Contains(fromPort))
                return $"{from} has no output '{fromPort}'. Outputs: {string.Join(", ", source.OutputNames())}";
            var input = target.FindInput(toPort);
            if (input == null) return $"{to} has no input '{toPort}'. Inputs: {string.Join(", ", target.Inputs.Select(x => x.Name))}";
            var type = source.Kind == NodeKind.Tool && fromPort == "result" ? PortType.Any : GraphNode.OutputType(source.Kind, fromPort);
            if (!GraphNode.Fits(type, input.Type)) return $"{from}.{fromPort} ({type}) cannot go into {to}.{toPort} ({input.Type})";
            if (graph.CreatesCycle(from, to)) return $"{from} -> {to} would make a loop";
            graph.Connect(from, fromPort, to, toPort, op["add"]?.Value<bool?>() ?? false);
            return null;
        }
        if (op["unwire"] != null)
        {
            if (!Port(graph, refs, op["unwire"]!.ToString(), out var to, out var toPort, out var e)) return e;
            var removed = graph.Wires.RemoveAll(w => w.To == to && w.ToPort == toPort);
            return removed == 0 ? $"nothing is wired into {to}.{toPort}" : null;
        }
        if (op["set"] != null) return Set(graph, op, refs);
        if (op["remove"] != null)
        {
            var id = Resolve(graph, refs, op["remove"]!.ToString());
            if (id == null) return $"no node '{op["remove"]}'";
            graph.Remove(id);
            return null;
        }
        return "use add, wire, unwire, set or remove";
    }

    private static string? Add(FluxGraph graph, JObject op, Func<string, bool>? knownTool, Dictionary<string, string> refs, List<string> added)
    {
        var name = op["add"]!.ToString();
        if (name.Length == 0) return "add needs a ref name";
        if (refs.ContainsKey(name) || graph.Node(name) != null) return $"'{name}' is already used";
        GraphNode node;
        if (op["entry"] != null)
        {
            var title = op["entry"]!.ToString();
            var entry = NodeLibrary.Entries.FirstOrDefault(e => string.Equals(e.Title, title, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
            {
                var close = NodeLibrary.Entries.Where(e => NodeLibrary.Score(e, Words(title)) >= 0).Take(5).Select(e => e.Title).ToList();
                return $"no library entry '{title}'" + (close.Count > 0 ? $". Did you mean: {string.Join(", ", close)}" : "");
            }
            node = entry.Make();
        }
        else if (op["tool"] != null)
        {
            var tool = op["tool"]!.ToString();
            if (tool is "graph" or "send_code_to_revit") return $"{tool} cannot run inside a graph";
            if (knownTool != null && !knownTool(tool)) return $"unknown tool '{tool}'";
            var args = op["args"] as JObject ?? new JObject();
            node = new GraphNode
            {
                Kind = NodeKind.Tool,
                Tool = tool,
                Args = args,
                Inputs = ArgPaths.Inputs(args, out _),
                Reads = op["reads"]?.Value<bool?>() ?? NodeLibrary.ReadTools.Contains(tool)
            };
        }
        else if (op["kind"] != null)
        {
            if (!Enum.TryParse<NodeKind>(op["kind"]!.ToString(), true, out var kind) || kind == NodeKind.Tool)
                return $"unknown kind '{op["kind"]}'. Use number, toggle, text, point, series, range, expression, item, elements or watch (tool: give tool)";
            node = NodeLibrary.Value(kind);
            if (op["value"] != null) node.Value = op["value"]!.Type == JTokenType.Boolean ? (op["value"]!.Value<bool>() ? 1 : 0) : op["value"]!.Value<double>();
            if (op["min"] != null) node.Min = op["min"]!.Value<double>();
            if (op["max"] != null) node.Max = op["max"]!.Value<double>();
            if (op["step"] != null) node.Step = op["step"]!.Value<double>();
            if (op["text"] != null) node.Text = op["text"]!.ToString();
            if (op["ids"] is JArray ids) node.Ids = ids.Select(t => t.Value<long>()).ToList();
            if (kind == NodeKind.Number) { node.Min = Math.Min(node.Min ?? 0, node.Value); node.Max = Math.Max(node.Max ?? 0, node.Value); }
        }
        else return "add needs entry, tool or kind";

        if (op["title"] != null) node.Title = op["title"]!.ToString();
        if (node.IsParameter)
            node.Name = GraphBuilder.UniqueName(graph, op["name"]?.ToString() ?? (node.Name is { Length: > 0 } n ? n : name));
        node.EnsurePorts();
        node.Id = "";
        graph.Add(node);
        refs[name] = node.Id;
        added.Add(node.Id);
        return null;
    }

    private static string? Set(FluxGraph graph, JObject op, Dictionary<string, string> refs)
    {
        var target = op["set"]!.ToString();
        var value = op["value"];
        if (value == null) return "set needs value";
        var dot = target.IndexOf('.');
        if (dot < 0)
        {
            var id = Resolve(graph, refs, target);
            var node = id == null ? null : graph.Node(id);
            if (node == null) return $"no node '{target}'";
            switch (node.Kind)
            {
                case NodeKind.Number:
                    node.Value = value.Value<double>();
                    node.Min = Math.Min(node.Min ?? node.Value, node.Value);
                    node.Max = Math.Max(node.Max ?? node.Value, node.Value);
                    return null;
                case NodeKind.Toggle:
                    node.Value = value.Type == JTokenType.Boolean ? (value.Value<bool>() ? 1 : 0) : value.Value<double>();
                    return null;
                case NodeKind.Text:
                case NodeKind.Expression:
                    node.Text = value.ToString();
                    node.EnsurePorts();
                    return null;
                case NodeKind.Elements when value is JArray ids:
                    node.Ids = ids.Select(t => t.Value<long>()).ToList();
                    return null;
                default:
                    return $"{target} is a {node.Kind.ToString().ToLowerInvariant()} node: set one of its inputs ({target}.<input>)";
            }
        }
        if (!Port(graph, refs, target, out var nodeId, out var inputName, out var error)) return error;
        var owner = graph.Node(nodeId)!;
        if (inputName == "args" && owner.Kind == NodeKind.Tool && value is JObject args)
        {
            owner.Args = args;
            owner.Inputs = ArgPaths.Inputs(args, out _);
            graph.Repair();
            return null;
        }
        var input = owner.FindInput(inputName);
        if (input == null) return $"{nodeId} has no input '{inputName}'. Inputs: {string.Join(", ", owner.Inputs.Select(x => x.Name))}";
        input.Value = value.DeepClone();
        return null;
    }

    private static string? Resolve(FluxGraph graph, Dictionary<string, string> refs, string name) =>
        refs.TryGetValue(name, out var id) ? id : graph.Node(name) != null ? name : null;

    /// <summary>"node.port" with the node a ref or an id. Port names may contain dots and spaces.</summary>
    private static bool Port(FluxGraph graph, Dictionary<string, string> refs, string text, out string node, out string port, out string error)
    {
        node = port = error = "";
        var dot = text.IndexOf('.');
        if (dot <= 0 || dot == text.Length - 1)
        {
            error = $"'{text}' should be node.port";
            return false;
        }
        var id = Resolve(graph, refs, text.Substring(0, dot));
        if (id == null)
        {
            error = $"no node '{text.Substring(0, dot)}'";
            return false;
        }
        node = id;
        port = text.Substring(dot + 1);
        return true;
    }

    private static string[] Words(string text) =>
        text.ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
}
