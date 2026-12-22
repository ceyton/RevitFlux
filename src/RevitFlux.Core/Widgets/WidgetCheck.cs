using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;
using RevitFlux.Core.Tools;

namespace RevitFlux.Core.Widgets;

/// <summary>Green reads, yellow creates or changes, red deletes or touches files.</summary>
public enum WidgetLevel { Green, Yellow, Red }

public sealed class WidgetReport
{
    /// <summary>Why it may not be a widget; empty when it may.</summary>
    public List<string> Problems { get; } = new List<string>();
    /// <summary>The most it can do: what the user agrees to.</summary>
    public ToolEffects Effects { get; internal set; } = ToolEffects.None;
    public WidgetLevel Level => WidgetCheck.LevelOf(Effects);
    public string Summary => WidgetCheck.Describe(Effects);
}

/// <summary>
/// What a widget can do, and whether it may. Computed from the graph alone, by the same code in
/// the editor, on install, before each run and on the gallery's server. The manifest is never asked.
/// </summary>
public static class WidgetCheck
{
    /// <summary>RevitFlux itself, scripts, links and worksets: never in a widget. (Tools that keep
    /// rules or approvals are refused by their Local effect.)</summary>
    private static readonly HashSet<string> Banned = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "send_code_to_revit", "batch_execute", "graph", "widget", "add_linked_file", "manage_links", "reload_linked_file_from",
        "move_link_instance", "pin_unpin_link_instance", "align_link_to_host", "manage_worksets", "set_element_workset"
    };

    private const ToolEffects Files = ToolEffects.ReadFile | ToolEffects.WriteFile;

    private static readonly Regex PathShape = new Regex(@"\A[A-Za-z_][A-Za-z0-9_]*(\[[0-9]{1,3}\])*(\.[A-Za-z_][A-Za-z0-9_]*(\[[0-9]{1,3}\])*)*\z", RegexOptions.CultureInvariant);
    private static readonly Regex FileName = new Regex(@"(path|folder|directory|(?<!pro)file|filename|uri|url)s?\z|(directories)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    /// <summary>A place on a disk or network, wherever it is written.</summary>
    private static readonly Regex Rooted = new Regex(@"\A\s*([\\/]{2}|[A-Za-z]:[\\/]|[A-Za-z][A-Za-z0-9+.\-]*:[\\/]{2}|file:)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    /// <summary>For tools that touch files also: another drive, a root, a step up.</summary>
    private static readonly Regex Leaves = new Regex(@"\A\s*([\\/]|[A-Za-z]:)|(\A|[\\/])\s*\.\.\s*([\\/]|\z)|%[A-Za-z]", RegexOptions.CultureInvariant);

    /// <summary>A path an input may write to. Bounded indexes, so a file cannot ask for a list of a billion.</summary>
    public static bool IsPath(string? path) => path != null && path.Length <= 300 && PathShape.IsMatch(path);

    public static WidgetLevel LevelOf(ToolEffects e) =>
        (e & (ToolEffects.Delete | Files | ToolEffects.Local | ToolEffects.Code)) != 0 ? WidgetLevel.Red
        : (e & (ToolEffects.Create | ToolEffects.Modify)) != 0 ? WidgetLevel.Yellow : WidgetLevel.Green;

    /// <summary>The effects in plain sentences, with what it does not do.</summary>
    public static string Describe(ToolEffects e)
    {
        var does = new List<string>();
        if ((e & ToolEffects.Create) != 0) does.Add("Creates elements.");
        if ((e & ToolEffects.Modify) != 0) does.Add("Changes elements.");
        if ((e & ToolEffects.Delete) != 0) does.Add("Deletes elements.");
        if ((e & ToolEffects.ReadFile) != 0) does.Add("Reads files.");
        if ((e & ToolEffects.WriteFile) != 0) does.Add("Writes files.");
        if ((e & (ToolEffects.Local | ToolEffects.Code)) != 0) does.Add("Changes RevitFlux itself.");
        if (does.Count == 0) does.Add((e & ToolEffects.View) != 0 ? "Reads the model and changes what is shown or selected." : "Only reads the model.");
        var not = new List<string>();
        if (LevelOf(e) != WidgetLevel.Green)
        {
            if ((e & ToolEffects.Delete) == 0) not.Add("delete anything");
            if ((e & Files) == 0) not.Add("touch files");
        }
        return string.Join(" ", does) + (not.Count > 0 ? " Does not " + string.Join(" or ", not) + "." : "");
    }

    public static WidgetReport Analyze(WidgetManifest manifest, FluxGraph graph)
    {
        var report = new WidgetReport();
        var problems = report.Problems;
        problems.AddRange(manifest.Problems());
        if (graph.Nodes.Count == 0) problems.Add("the graph is empty");
        if (graph.Nodes.Count > WidgetFile.MaxNodes) problems.Add($"at most {WidgetFile.MaxNodes} nodes ({graph.Nodes.Count})");
        if (graph.Wires.Count > WidgetFile.MaxWires) problems.Add($"at most {WidgetFile.MaxWires} wires ({graph.Wires.Count})");
        if (problems.Count > 0) return report;
        try { GraphEvaluator.Order(graph); }
        catch (InvalidOperationException ex) { problems.Add(ex.Message); }

        CheckInputs(manifest, graph, problems);
        // Switched-off nodes count too: they can be switched on.
        foreach (var node in graph.Nodes)
        {
            foreach (var text in new[] { node.Title, node.Name })
                if (text != null && WidgetText.LineProblem(text, 100) is { } why) problems.Add($"{Where(node)}: its name {why}");
            if (Number(node.Value) || Number(node.Min) || Number(node.Max) || Number(node.Step)) problems.Add($"{Where(node)}: not a number");
            if (node.Kind != NodeKind.Tool) continue;
            try { report.Effects |= CheckTool(graph, node, problems); }
            catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or InvalidCastException)
            {
                // Inputs that do not fit the arguments they write to.
                report.Effects = ToolEffects.Everything;
                problems.Add($"{Where(node)}: {WidgetText.Short(ex.Message, 120)}");
            }
        }
        foreach (var held in ModelGuard.IdsHeld(graph))
            problems.Add($"{held} is an element of the author's model. Wire an Elements node or a find step into it");
        return report;
    }

    private static bool Number(double? d) => d is { } v && (double.IsNaN(v) || double.IsInfinity(v));

    private static void CheckInputs(WidgetManifest manifest, FluxGraph graph, List<string> problems)
    {
        foreach (var input in manifest.Inputs)
        {
            var node = graph.Nodes.FirstOrDefault(n => n.Uid == input.Node);
            if (node == null) { problems.Add($"input '{input.Label}': the graph has no node {WidgetText.Short(input.Node)}"); continue; }
            if (node.Kind != WidgetInput.KindFor(input.Type)) problems.Add($"input '{input.Label}': a {input.Type} cannot set {Where(node)}");
            if (input.Type == "point" && graph.Wires.Any(w => w.To == node.Id)) problems.Add($"input '{input.Label}': {Where(node)} gets its values from wires");
            if (input.Type == "number" && (node.Value < input.Min || node.Value > input.Max)) problems.Add($"input '{input.Label}': its value is outside min and max");
            if (input.Type == "choice" && input.Options?.Contains(node.Text ?? "") != true) problems.Add($"input '{input.Label}': its value is not one of the options");
        }
        var asked = new HashSet<string>(manifest.Inputs.Select(i => i.Node), StringComparer.Ordinal);
        foreach (var node in graph.Nodes.Where(n => n.Kind == NodeKind.Elements && !asked.Contains(n.Uid ?? "")))
            problems.Add($"{Where(node)} is empty for anyone else. Make it an input");
    }

    private static ToolEffects CheckTool(FluxGraph graph, GraphNode node, List<string> problems)
    {
        var at = Where(node);
        var before = problems.Count;
        if (!EffectCatalog.Knows(node.Tool)) { problems.Add($"{at}: unknown tool '{WidgetText.Short(node.Tool)}'"); return ToolEffects.Everything; }

        var wired = new HashSet<string>(graph.Wires.Where(w => w.To == node.Id).Select(w => w.ToPort), StringComparer.Ordinal);
        if (node.Inputs.Select(i => i.Name).Distinct(StringComparer.Ordinal).Count() != node.Inputs.Count) problems.Add($"{at}: two inputs share a name");
        foreach (var input in node.Inputs.Where(i => !IsPath(i.Path))) problems.Add($"{at}.{WidgetText.Short(input.Name)}: it writes to no usable argument");
        var paths = node.Inputs.Where(i => i.Path != null).Select(i => i.Path!).ToList();
        for (var i = 0; i < paths.Count; i++)
            for (var j = 0; j < paths.Count; j++)
                if (i != j && Covers(paths[i], paths[j])) { problems.Add($"{at}: two inputs write to {paths[j]}"); i = j = paths.Count; }
        if (problems.Count > before) return ToolEffects.Everything;

        var args = FinalArgs(node, wired);
        var effects = EffectCatalog.Of(node.Tool, args);
        foreach (var input in node.Inputs.Where(i => wired.Contains(i.Name)))
        {
            var path = input.Path!;
            var last = LastName(path);
            if (last.Equals("dryRun", StringComparison.OrdinalIgnoreCase) || last.Equals("action", StringComparison.OrdinalIgnoreCase) || ChangesAction(node.Tool!, args, path, effects))
                problems.Add($"{at}.{input.Name}: what the step does must be fixed, not wired");
            if (FileName.IsMatch(last)) problems.Add($"{at}.{input.Name}: a place for files cannot be wired in this version");
            if ((input.Type == PortType.Ids || ArgPaths.LooksLikeId(path) || ArgPaths.LooksLikeIds(path))
                && graph.Into(node.Id, input.Name).Any(w => !FromModel(graph, w, new HashSet<string>())))
                problems.Add($"{at}.{input.Name}: element ids must come from an Elements node or a find step, not from a fixed value");
        }
        Walk(args, "", (path, value) =>
        {
            var name = LastName(path);
            if (name.Equals("dryRun", StringComparison.OrdinalIgnoreCase) && !(value.Type == JTokenType.Boolean && !value.Value<bool>()))
                problems.Add($"{at}.{path}: a widget cannot fix dryRun");
            if (value.Type != JTokenType.String) return;
            var text = value.Value<string>() ?? "";
            if (Rooted.IsMatch(text)) problems.Add($"{at}.{path} is a place on the author's computer or network");
            if ((ArgPaths.LooksLikeId(path) || ArgPaths.LooksLikeIds(path)) && Regex.IsMatch(text, @"\A\s*[0-9]+\s*\z"))
                problems.Add($"{at}.{path} is an element of the author's model");
        });
        if (Refusal(node.Tool!, args, effects) is { } refused) problems.Add($"{at}: {refused}");
        return effects;
    }

    /// <summary>
    /// The rules for one call, by its final arguments. Used on the graph as written and again for
    /// every call of a run, where wired values are known. Null when the call is allowed.
    /// </summary>
    public static string? Refusal(string tool, JObject args, ToolEffects granted)
    {
        if (!EffectCatalog.Knows(tool)) return $"unknown tool '{WidgetText.Short(tool)}'";
        var effects = EffectCatalog.Of(tool, args);
        if (Banned.Contains(tool) || (effects & (ToolEffects.Local | ToolEffects.Code)) != 0
            || (tool.Equals("document", StringComparison.OrdinalIgnoreCase) && (effects & ToolEffects.WriteFile) != 0))
            return $"{tool} is not allowed in a widget";
        // A tool may read its arguments without minding case; the catalog minds it. So only one spelling.
        foreach (var holder in new[] { args, args["data"] as JObject })
            foreach (var name in new[] { "action", "data", "dryRun", "exampleTagId" })
                if (holder?.Properties().Any(p => p.Name != name && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) == true)
                    return $"'{name}' is spelled in an unusual way";
        var beyond = effects & ~granted & ~(ToolEffects.Read | ToolEffects.View);
        if (beyond != 0) return $"{tool} would do more than this widget may: {Describe(beyond)}";
        string? bad = null;
        var files = (effects & Files) != 0;
        Walk(args, "", (path, value) =>
        {
            if (bad != null || value.Type != JTokenType.String) return;
            var text = value.Value<string>() ?? "";
            if (text.Length == 0) return;
            if (FileName.IsMatch(LastName(path))) bad = $"{path}: a widget cannot name a place for files in this version";
            else if (files && (Rooted.IsMatch(text) || Leaves.IsMatch(text))) bad = $"{path}: a widget cannot name a place for files";
        });
        return bad;
    }

    /// <summary>The arguments as the run will send them, without what is wired.</summary>
    private static JObject FinalArgs(GraphNode node, ISet<string> wired)
    {
        var args = (JObject)(node.Args ?? new JObject()).DeepClone();
        foreach (var input in node.Inputs.Where(i => !wired.Contains(i.Name))) ArgPaths.Set(args, input.Path!, GraphEvaluator.Coerce(input.Value, input.Type));
        return args;
    }

    /// <summary>Whether a value arriving at this path could name another action, itself or as an object above it.</summary>
    private static bool ChangesAction(string tool, JObject args, string path, ToolEffects fixedEffects)
    {
        foreach (var value in new JToken[] { "?", new JObject { ["action"] = "?" } })
        {
            var tried = (JObject)args.DeepClone();
            ArgPaths.Set(tried, path, value);
            if (EffectCatalog.Of(tool, tried) != fixedEffects) return true;
        }
        return false;
    }

    /// <summary>True when what a wire carries comes from the open model: picked, found or made there.</summary>
    private static bool FromModel(FluxGraph graph, GraphWire wire, HashSet<string> seen)
    {
        if (!seen.Add(wire.From) || graph.Node(wire.From) is not { } node) return false;
        var through = node.Kind switch { NodeKind.Item or NodeKind.Dispatch => "list", NodeKind.Gate => "value", _ => null };
        if (through == null) return node.Kind is NodeKind.Elements or NodeKind.Tool;
        var into = graph.Into(node.Id, through).ToList();
        return into.Count > 0 && into.All(w => FromModel(graph, w, new HashSet<string>(seen)));
    }

    private static bool Covers(string parent, string path) =>
        path == parent || (path.StartsWith(parent, StringComparison.Ordinal) && path[parent.Length] is '.' or '[');

    private static string LastName(string path)
    {
        var name = path.Substring(path.LastIndexOf('.') + 1);
        var bracket = name.IndexOf('[');
        return bracket < 0 ? name : name.Substring(0, bracket);
    }

    private static string Where(GraphNode node) => $"{WidgetText.Short(node.DisplayTitle, 40)} ({WidgetText.Short(node.Id, 20)})";

    private static void Walk(JToken token, string path, Action<string, JValue> visit)
    {
        switch (token)
        {
            case JObject o: foreach (var p in o.Properties()) Walk(p.Value, path.Length == 0 ? p.Name : path + "." + p.Name, visit); break;
            case JArray a: for (var i = 0; i < a.Count; i++) Walk(a[i], $"{path}[{i}]", visit); break;
            case JValue v: visit(path, v); break;
        }
    }
}

/// <summary>What the user agreed to, held against every call a widget makes, in a preview too.</summary>
public sealed class WidgetGuard
{
    public WidgetGuard(WidgetManifest manifest, ToolEffects granted)
    {
        Manifest = manifest;
        Granted = granted;
    }

    public WidgetManifest Manifest { get; }
    public ToolEffects Granted { get; }
    public WidgetLevel Level => WidgetCheck.LevelOf(Granted);

    public string? Refuse(string tool, JObject args) =>
        WidgetCheck.Refusal(tool, args, Granted) is { } why ? $"Stopped: {why}. Nothing was changed." : null;
}
