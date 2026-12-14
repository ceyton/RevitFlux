using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Core.Graphs;

/// <summary>
/// Reads and writes tool arguments by a short path ("data[0].locationLine.p0") and turns the
/// arguments of a recorded call into node inputs.
/// </summary>
public static class ArgPaths
{
    /// <summary>Most inputs one tool node shows; the rest stay in its arguments as recorded.</summary>
    public const int MaxInputs = 40;

    private static readonly HashSet<string> Hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "waitSeconds", "dryRun", "key"
    };

    public static JToken? Get(JToken root, string path)
    {
        JToken? current = root;
        foreach (var step in Steps(path))
        {
            if (current == null) return null;
            current = step.Index >= 0
                ? current is JArray a && step.Index < a.Count ? a[step.Index] : null
                : current is JObject o ? o[step.Name!] : null;
        }
        return current;
    }

    /// <summary>Writes <paramref name="value"/> at the path, creating objects and growing arrays on the way.</summary>
    public static void Set(JObject root, string path, JToken? value)
    {
        var steps = Steps(path);
        if (steps.Count == 0) throw new ArgumentException("Empty path");
        JToken current = root;
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var last = i == steps.Count - 1;
            var next = last ? null : steps[i + 1];
            JToken Make() => next!.Index >= 0 ? new JArray() : new JObject();
            if (step.Index >= 0)
            {
                if (current is not JArray array) throw new ArgumentException($"'{path}': not a list at [{step.Index}]");
                while (array.Count <= step.Index) array.Add(JValue.CreateNull());
                if (last) { array[step.Index] = value ?? JValue.CreateNull(); return; }
                if (array[step.Index] is not JContainer) array[step.Index] = Make();
                current = array[step.Index];
            }
            else
            {
                if (current is not JObject obj) throw new ArgumentException($"'{path}': not an object at '{step.Name}'");
                if (last) { obj[step.Name!] = value ?? JValue.CreateNull(); return; }
                if (obj[step.Name!] is not JContainer) obj[step.Name!] = Make();
                current = obj[step.Name!]!;
            }
        }
    }

    private sealed class Step
    {
        public string? Name;
        public int Index = -1;
    }

    private static List<Step> Steps(string path)
    {
        var steps = new List<Step>();
        var i = 0;
        while (i < path.Length)
        {
            if (path[i] == '.') { i++; continue; }
            if (path[i] == '[')
            {
                var end = path.IndexOf(']', i);
                if (end < 0) throw new ArgumentException($"'{path}': missing ]");
                steps.Add(new Step { Index = int.Parse(path.Substring(i + 1, end - i - 1), CultureInfo.InvariantCulture) });
                i = end + 1;
                continue;
            }
            var start = i;
            while (i < path.Length && path[i] != '.' && path[i] != '[') i++;
            steps.Add(new Step { Name = path.Substring(start, i - start) });
        }
        return steps;
    }

    /// <summary>
    /// One input per editable value in recorded arguments: numbers, texts, toggles, points
    /// ({x,y[,z]}) and id lists. Objects and lists of objects are opened up. Returns at most
    /// <see cref="MaxInputs"/>; <paramref name="more"/> counts the rest.
    /// </summary>
    public static List<GraphInput> Inputs(JObject args, out int more)
    {
        var list = new List<GraphInput>();
        Walk(args, "", list);
        more = Math.Max(0, list.Count - MaxInputs);
        var kept = list.Take(MaxInputs).ToList();
        // Short, unique names: the last path part, made unique with its parent where needed.
        foreach (var group in kept.GroupBy(p => p.Name).Where(g => g.Count() > 1))
            foreach (var p in group) p.Name = Label(p.Path!);
        foreach (var group in kept.GroupBy(p => p.Name).Where(g => g.Count() > 1))
            foreach (var p in group) p.Name = p.Path!;
        return kept;
    }

    private static void Walk(JToken token, string path, List<GraphInput> list)
    {
        switch (token)
        {
            case JObject obj when path.Length > 0 && IsPoint(obj):
                list.Add(Input(path, PortType.Point, obj.DeepClone()));
                return;
            case JObject obj:
                foreach (var prop in obj.Properties())
                {
                    if (path.Length == 0 && Hidden.Contains(prop.Name)) continue;
                    Walk(prop.Value, path.Length == 0 ? prop.Name : path + "." + prop.Name, list);
                }
                return;
            case JArray array when array.Count > 0 && array.All(t => t.Type == JTokenType.Integer) && LooksLikeIds(path):
                list.Add(Input(path, PortType.Ids, array.DeepClone()));
                return;
            case JArray array when array.Count == 0:
                if (LooksLikeIds(path)) list.Add(Input(path, PortType.Ids, array.DeepClone()));
                return;
            case JArray array when array.All(t => t is JValue):
                list.Add(Input(path, PortType.Any, array.DeepClone()));
                return;
            case JArray array:
                for (var i = 0; i < array.Count; i++) Walk(array[i], path + "[" + i + "]", list);
                return;
            case JValue value:
                switch (value.Type)
                {
                    case JTokenType.Integer:
                        list.Add(Input(path, PortType.Integer, value.DeepClone()));
                        return;
                    case JTokenType.Float:
                        list.Add(Input(path, PortType.Number, value.DeepClone()));
                        return;
                    case JTokenType.Boolean:
                        list.Add(Input(path, PortType.Bool, value.DeepClone()));
                        return;
                    case JTokenType.String:
                        list.Add(Input(path, PortType.Text, value.DeepClone()));
                        return;
                }
                return;
        }
    }

    private static GraphInput Input(string path, PortType type, JToken value) =>
        new GraphInput { Name = LastName(path), Path = path, Type = type, Value = value };

    public static bool IsPoint(JObject obj)
    {
        var names = obj.Properties().Select(p => p.Name.ToLowerInvariant()).ToList();
        if (!names.Contains("x") || !names.Contains("y")) return false;
        return names.All(n => n is "x" or "y" or "z") && obj.Properties().All(p => p.Value.Type is JTokenType.Integer or JTokenType.Float);
    }

    /// <summary>elementIds, ids, viewIds, ... : lists of element ids.</summary>
    public static bool LooksLikeIds(string path)
    {
        var name = LastName(path);
        return name.EndsWith("Ids", StringComparison.Ordinal) || name.Equals("ids", StringComparison.OrdinalIgnoreCase)
               || name.Equals("elements", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>typeId, levelId, elementId, ...: one element id.</summary>
    public static bool LooksLikeId(string path)
    {
        var name = LastName(path);
        return name.EndsWith("Id", StringComparison.Ordinal) || name.Equals("id", StringComparison.OrdinalIgnoreCase);
    }

    private static string LastName(string path)
    {
        var dot = path.LastIndexOf('.');
        var name = dot >= 0 ? path.Substring(dot + 1) : path;
        var bracket = name.IndexOf('[');
        return bracket > 0 ? name.Substring(0, bracket) : name;
    }

    /// <summary>"data[1].locationLine.p0" becomes "p0 [1]".</summary>
    private static string Label(string path)
    {
        var index = new StringBuilder();
        foreach (var part in path.Split('.'))
        {
            var b = part.IndexOf('[');
            if (b >= 0) index.Append(part.Substring(b));
        }
        var name = LastName(path);
        return index.Length > 0 ? name + " " + index : name;
    }
}
