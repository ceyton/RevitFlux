using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;

namespace RevitFlux.Core.Widgets;

/// <summary>The answers of a user or caller, put into a widget's graph. Only what the manifest
/// asks can be set, and only within its limits.</summary>
public static class WidgetInputs
{
    /// <summary>The questions of a graph when its author names none: its named numbers, toggles
    /// and texts, and its Elements nodes.</summary>
    public static List<WidgetInput> Suggest(FluxGraph graph)
    {
        var list = new List<WidgetInput>();
        foreach (var node in graph.Nodes)
        {
            if (!(node.IsParameter && !string.IsNullOrWhiteSpace(node.Name)) && node.Kind != NodeKind.Elements) continue;
            list.Add(For(node));
        }
        return list;
    }

    public static WidgetInput For(GraphNode node) => new WidgetInput
    {
        Node = node.Uid ?? "",
        Label = !string.IsNullOrWhiteSpace(node.Name) ? node.Name! : node.DisplayTitle,
        Type = node.Kind.ToString().ToLowerInvariant(),
        Min = node.Kind == NodeKind.Number ? node.Min : null,
        Max = node.Kind == NodeKind.Number ? node.Max : null
    };

    /// <summary>Sets the answers by label. Returns what is wrong; the graph must not run then.</summary>
    /// <param name="modelKey">The open model: chosen elements belong to it.</param>
    public static List<string> Apply(WidgetManifest manifest, FluxGraph graph, JObject? set, string? modelKey)
    {
        var problems = new List<string>();
        foreach (var p in set?.Properties() ?? Enumerable.Empty<JProperty>())
            if (!manifest.Inputs.Any(i => i.Label.Equals(p.Name, StringComparison.OrdinalIgnoreCase)))
                problems.Add($"no input '{WidgetText.Short(p.Name)}' (inputs: {string.Join(", ", manifest.Inputs.Select(i => i.Label))})");
        foreach (var input in manifest.Inputs)
        {
            var node = graph.Nodes.First(n => n.Uid == input.Node);
            var value = set?.GetValue(input.Label, StringComparison.OrdinalIgnoreCase);
            if (value == null)
            {
                // Every other input has the author's value to fall back on.
                if (input.Type == "elements") problems.Add($"{input.Label}: choose elements");
                continue;
            }
            switch (input.Type)
            {
                case "number" when ToNumber(value) is { } n:
                    if (n < input.Min || n > input.Max) { problems.Add($"{input.Label}: {Text(n)} is outside {Text(input.Min)} to {Text(input.Max)}"); break; }
                    node.Value = n;
                    node.Min = Math.Min(node.Min ?? n, n);
                    node.Max = Math.Max(node.Max ?? n, n);
                    break;
                case "toggle" when value.Type == JTokenType.Boolean:
                    node.Value = value.Value<bool>() ? 1 : 0;
                    break;
                case "text" when value.Type == JTokenType.String && value.Value<string>()!.Length <= 2000:
                    node.Text = value.Value<string>();
                    break;
                case "choice" when value.Type == JTokenType.String:
                    if (!input.Options!.Contains(value.Value<string>()!)) { problems.Add($"{input.Label}: choose one of {string.Join(", ", input.Options)}"); break; }
                    node.Text = value.Value<string>();
                    break;
                case "elements" when value is JArray { Count: > 0 } ids && ids.All(t => t.Type == JTokenType.Integer && t.Value<long>() > 0):
                    node.Ids = ids.Select(t => t.Value<long>()).Distinct().ToList();
                    node.Model = modelKey;
                    break;
                case "point" when value is JObject o && ArgPaths.IsPoint(o):
                    foreach (var axis in new[] { "x", "y", "z" })
                        if (o[axis] != null) node.FindInput(axis)!.Value = o[axis]!.DeepClone();
                    break;
                default:
                    problems.Add($"{input.Label}: not a {input.Type}" + input.Type switch { "elements" => " (a list of element ids)", "point" => " ({x, y, z})", _ => "" });
                    break;
            }
        }
        return problems;
    }

    private static double? ToNumber(JToken t) =>
        t.Type is JTokenType.Integer or JTokenType.Float && t.Value<double>() is var d && !double.IsNaN(d) && !double.IsInfinity(d) ? d : null;

    private static string Text(double? d) => d?.ToString("0.######", CultureInfo.InvariantCulture) ?? "any";
}
