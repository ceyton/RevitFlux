using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;

namespace RevitFlux.Core.Widgets;

/// <summary>
/// A copy of a graph without what belongs to its author: the model it came from, picked
/// elements, the workflow id, and values nobody sees (an argument under a wire, a field its kind
/// of node does not use). Cleaning a clean graph changes nothing: a reader uses that to refuse a
/// file that still holds any of it.
/// </summary>
public static class WidgetClean
{
    /// <summary>Arguments about the author's own call, not about what the tool does.</summary>
    private static readonly string[] CallOnly = { "dryRun", "waitSeconds", "key" };

    public static FluxGraph Clean(FluxGraph graph, string name)
    {
        var g = graph.Clone();
        g.WorkflowId = null;
        g.RecordedIn = null;
        g.Description = null;
        g.Name = name;
        foreach (var node in g.Nodes)
        {
            if (string.IsNullOrWhiteSpace(node.Title)) node.Title = null;
            if (node.Kind != NodeKind.Tool) { node.Tool = null; node.Args = null; node.Reads = false; }
            if (node.Kind is not (NodeKind.Number or NodeKind.Toggle)) node.Value = 0;
            if (node.Kind != NodeKind.Number) node.Min = node.Max = node.Step = null;
            if (node.Kind is not (NodeKind.Text or NodeKind.Expression)) node.Text = null;
            node.Ids = node.Kind == NodeKind.Elements ? new List<long>() : null;
            node.Model = null;
            var wired = new HashSet<string>(g.Wires.Where(w => w.To == node.Id).Select(w => w.ToPort), StringComparer.Ordinal);
            if (node.Kind != NodeKind.Tool)
            {
                foreach (var input in node.Inputs)
                {
                    input.Path = null;
                    if (!wired.Contains(input.Name)) continue;
                    input.Value = input.Type is PortType.Number or PortType.Integer ? 0 : input.Type == PortType.Bool ? false : (JToken?)null;
                }
                continue;
            }
            node.Args ??= new JObject();
            foreach (var field in CallOnly)
            {
                node.Args.Remove(field);
                node.Inputs.RemoveAll(i => i.Path == field && !wired.Contains(i.Name));
            }
            foreach (var input in node.Inputs.Where(i => !wired.Contains(i.Name) && WidgetCheck.IsPath(i.Path)))
                ArgPaths.Set(node.Args, input.Path!, input.Value?.DeepClone());
            foreach (var input in node.Inputs.Where(i => wired.Contains(i.Name)))
            {
                input.Value = null;
                if (WidgetCheck.IsPath(input.Path)) Forget(node.Args, input.Path!);
            }
        }
        return g;
    }

    /// <summary>Takes the recorded value out from under a wire.</summary>
    private static void Forget(JObject args, string path)
    {
        switch (ArgPaths.Get(args, path)?.Parent)
        {
            case JProperty p: p.Remove(); break;
            case JArray a: ArgPaths.Set(args, path, null); break;
        }
    }

    /// <summary>
    /// Everything a reader of the file can see that a person wrote or recorded: names, texts,
    /// numbers and coordinates. Software cannot know which of them is a client's name.
    /// </summary>
    public static List<(string where, string value)> Visible(WidgetManifest manifest, FluxGraph cleaned)
    {
        var list = new List<(string, string)> { ("name", manifest.Name) };
        if (manifest.Summary != null) list.Add(("summary", manifest.Summary));
        foreach (var i in manifest.Inputs)
        {
            list.Add(("input", i.Label));
            foreach (var o in i.Options ?? new List<string>()) list.Add(($"input {i.Label}", o));
        }
        foreach (var node in cleaned.Nodes)
        {
            if (node.Title != null) list.Add(($"{node.Id} title", node.Title));
            if (node.Name != null) list.Add(($"{node.Id} name", node.Name));
            if (node.Text != null) list.Add(($"{node.Id} text", node.Text));
            if (node.Kind == NodeKind.Number) list.Add(($"{node.Id} value", node.Value.ToString("0.######", CultureInfo.InvariantCulture)));
            if (node.Kind == NodeKind.Tool) Walk(node.Args!, "");
            else foreach (var input in node.Inputs) if (input.Value != null) Walk(input.Value, input.Name);

            void Walk(JToken t, string path)
            {
                switch (t)
                {
                    case JObject o: foreach (var p in o.Properties()) Walk(p.Value, path.Length == 0 ? p.Name : path + "." + p.Name); break;
                    case JArray a: for (var i = 0; i < a.Count; i++) Walk(a[i], $"{path}[{i}]"); break;
                    case JValue { Value: not (null or bool) } v: list.Add(($"{node.Id}.{path}", Convert.ToString(v.Value, CultureInfo.InvariantCulture) ?? "")); break;
                }
            }
        }
        return list;
    }
}
