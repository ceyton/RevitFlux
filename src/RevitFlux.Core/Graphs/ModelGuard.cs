using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Core.Graphs;

/// <summary>
/// Element ids only mean something in the model they came from. A graph that holds ids
/// (recorded calls, picked elements) runs only in that model; an older graph that never said
/// where its ids came from does not run until it is bound to a model on purpose.
/// </summary>
public static class ModelGuard
{
    /// <summary>Where a graph holds literal element ids, e.g. "n2.elementIds" or "n4 (picked)"; empty when none.</summary>
    public static List<string> IdsHeld(FluxGraph graph)
    {
        var found = new List<string>();
        foreach (var node in graph.Nodes)
        {
            if (node.Kind == NodeKind.Elements && node.Ids is { Count: > 0 }) found.Add($"{node.Id} (picked)");
            if (node.Kind != NodeKind.Tool) continue;
            var wired = new HashSet<string>(graph.Wires.Where(w => w.To == node.Id).Select(w => w.ToPort));
            foreach (var input in node.Inputs)
            {
                if (wired.Contains(input.Name)) continue;
                if ((input.Type == PortType.Ids || IsIdName(input.Path ?? input.Name)) && HasId(input.Value)) found.Add($"{node.Id}.{input.Name}");
            }
            var covered = new HashSet<string>(node.Inputs.Where(i => i.Path != null).Select(i => i.Path!), StringComparer.Ordinal);
            if (node.Args != null) Walk(node.Args, "", (path, value) =>
            {
                if (!covered.Contains(path) && IsIdName(Last(path)) && HasId(value)) found.Add($"{node.Id}.{path}");
            });
        }
        return found.Distinct().ToList();
    }

    /// <summary>
    /// Why this graph must not run in the model <paramref name="modelKey"/>, or null when it may.
    /// </summary>
    public static string? Problem(FluxGraph graph, string modelKey)
    {
        foreach (var node in graph.Nodes.Where(n => n.Kind == NodeKind.Elements && n.Ids is { Count: > 0 } && n.Model != null && n.Model != modelKey))
            return $"{node.DisplayTitle} holds elements picked in another model ({Describe(node.Model!)}). Pick them again in this model.";
        // Picked elements that say they came from this model are fine on their own.
        var held = IdsHeld(graph).Where(h => !(h.EndsWith(" (picked)") && graph.Node(h.Substring(0, h.IndexOf(' ')))?.Model == modelKey)).ToList();
        if (held.Count == 0) return null;
        if (graph.RecordedIn == modelKey) return null;
        if (graph.RecordedIn != null)
            return $"This graph's element ids belong to another model ({Describe(graph.RecordedIn)}): {Head(held)}. Run it there, or pick the elements again here.";
        var older = graph.LoadedFormat == 1 ? "This older graph" : "This graph";
        return $"{older} holds element ids ({Head(held)}) but not the model they came from. If it was made in this model, bind it (bindModel:true); otherwise pick the elements again.";
    }

    /// <summary>Marks the graph and its picked elements as belonging to this model.</summary>
    public static void Bind(FluxGraph graph, string modelKey)
    {
        if (IdsHeld(graph).Count > 0) graph.RecordedIn = modelKey;
        foreach (var node in graph.Nodes.Where(n => n.Kind == NodeKind.Elements && n.Ids is { Count: > 0 } && n.Model == null))
            node.Model = modelKey;
    }

    /// <summary>The model was saved for the first time: ids recorded before that are still its ids.
    /// Returns true when the graph changed.</summary>
    public static bool FollowSave(FluxGraph graph, string modelKey, string? token)
    {
        var changed = false;
        if (graph.RecordedIn != modelKey && ModelKey.IsBeforeSave(graph.RecordedIn, token)) { graph.RecordedIn = modelKey; changed = true; }
        foreach (var node in graph.Nodes.Where(n => n.Model != modelKey && ModelKey.IsBeforeSave(n.Model, token)))
        {
            node.Model = modelKey;
            changed = true;
        }
        return changed;
    }

    /// <summary>A readable name for an identity key: "central:\\srv\a.rvt" -> "a.rvt".</summary>
    public static string Describe(string modelKey)
    {
        modelKey = ModelKey.Readable(modelKey);
        var text = modelKey.Contains(':') ? modelKey.Substring(modelKey.IndexOf(':') + 1) : modelKey;
        var cut = Math.Max(text.LastIndexOf('\\'), text.LastIndexOf('/'));
        return cut >= 0 && cut < text.Length - 1 ? text.Substring(cut + 1) : text;
    }

    private static string Head(List<string> held) => string.Join(", ", held.Take(3)) + (held.Count > 3 ? $" and {held.Count - 3} more" : "");

    private static bool IsIdName(string name) =>
        name.EndsWith("Id", StringComparison.Ordinal) || name.EndsWith("Ids", StringComparison.Ordinal)
        || name.Equals("id", StringComparison.OrdinalIgnoreCase) || name.Equals("ids", StringComparison.OrdinalIgnoreCase);

    private static string Last(string path)
    {
        var name = path;
        var dot = name.LastIndexOf('.');
        if (dot >= 0) name = name.Substring(dot + 1);
        var bracket = name.IndexOf('[');
        return bracket >= 0 ? name.Substring(0, bracket) : name;
    }

    private static bool HasId(JToken? value) => value switch
    {
        JValue { Type: JTokenType.Integer } v => v.Value<long>() > 0,
        JArray a => a.Any(HasId),
        _ => false
    };

    private static void Walk(JToken token, string path, Action<string, JToken> visit)
    {
        switch (token)
        {
            case JObject o:
                foreach (var p in o.Properties()) Walk(p.Value, path.Length == 0 ? p.Name : path + "." + p.Name, visit);
                break;
            case JArray a when a.All(x => x is JValue):
                visit(path, a);
                break;
            case JArray a:
                for (var i = 0; i < a.Count; i++) Walk(a[i], path + "[" + i + "]", visit);
                break;
            default:
                visit(path, token);
                break;
        }
    }
}

/// <summary>
/// The revision of a graph's definition: what it computes, not where its cards sit. An
/// assistant edits against the revision it read; a graph changed since then is not patched.
/// </summary>
public static class GraphRevision
{
    public static string Of(FluxGraph graph)
    {
        var o = JObject.FromObject(graph);
        if (o["nodes"] is JArray nodes)
            foreach (var n in nodes.OfType<JObject>()) { n.Remove("x"); n.Remove("y"); }
        o.Remove("description");
        return ArgsDigest.Of(o).Substring(0, 10);
    }
}
