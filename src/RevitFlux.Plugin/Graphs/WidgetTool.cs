using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Core.Widgets;
using RevitFlux.Plugin.Threading;

namespace RevitFlux.Plugin.Graphs;

/// <summary>
/// Widgets: saved graphs as .fluxwidget files others can use. export makes a clean file from a
/// graph; import checks a file, says what it can do and installs it on the user's yes; preview
/// and apply run it like a graph, with every call held against what the user agreed to.
/// </summary>
[ToolSafety(false, false)]
public sealed class WidgetTool : ICortexTool, ICommandTimeoutTool
{
    private const int MaxVisible = 60;
    private readonly GraphTool _graphs;
    private readonly WidgetStore _store;

    public WidgetTool(GraphTool graphs, WidgetStore? store = null)
    {
        _graphs = graphs;
        _store = store ?? new WidgetStore();
    }

    public string Name => "widget";
    public string Category => "Meta";
    public bool RequiresDocument => false;
    public bool IsDynamic => false;
    public string Description => "Share saved graphs as .fluxwidget files: export, import with computed permissions, preview, apply.";
    public int CommandTimeoutSeconds => 600;

    private static string RevitFluxVersion => typeof(WidgetStore).Assembly.GetName().Version!.ToString(3);

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var action = (input["action"]?.Value<string>() ?? "list").Trim().ToLowerInvariant();
        try
        {
            return action switch
            {
                "list" => List(),
                "get" => Get(input),
                "export" => Export(input),
                "import" => Import(input, session),
                "preview" => Run(input, session, apply: false),
                "apply" => Run(input, session, apply: true),
                "remove" => Remove(input, session),
                _ => Fail($"Unknown action '{action}'. Use list, get, export, import, preview, apply or remove.")
            };
        }
        catch (Exception ex) when (ex is WidgetException or FormatException or ArgumentException or Newtonsoft.Json.JsonException
                                       or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Fail(ex.Message);
        }
    }

    private static CortexResult<object> Fail(string message, string? suggestion = null) =>
        CortexResult<object>.Fail(CortexErrorCode.InvalidInput, message, suggestion);

    private CortexResult<object> List() => CortexResult<object>.Ok(new JObject
    {
        ["widgets"] = new JArray(_store.List().Select(w => new JObject
        {
            ["name"] = w.Name, ["id"] = w.Id, ["version"] = w.Version, ["level"] = Text(WidgetCheck.LevelOf(w.Granted))
        }))
    });

    private CortexResult<object> Get(JObject input)
    {
        var installed = Installed(input);
        var package = _store.Load(installed);
        var result = Describe(package.Manifest, installed.Granted);
        result["steps"] = Steps(package.Graph);
        return CortexResult<object>.Ok(result);
    }

    private InstalledWidget Installed(JObject input)
    {
        var name = input["name"]?.Value<string>();
        if (string.IsNullOrWhiteSpace(name)) throw new WidgetException("name is required: an installed widget's name or id");
        return _store.Find(name!) ?? throw new WidgetException($"No widget '{WidgetText.Short(name)}'. Installed: {string.Join(", ", _store.List().Take(20).Select(w => w.Name))}");
    }

    private static string Text(WidgetLevel level) => level.ToString().ToLowerInvariant();

    private static JArray Steps(FluxGraph graph) =>
        new JArray(graph.Nodes.Where(n => n.Kind == NodeKind.Tool).Select(n => n.Tool + (n.Args?["action"] is { } a ? " " + a : "")).Distinct());

    /// <summary>The computed permissions stand apart from what the author wrote.</summary>
    private static JObject Describe(WidgetManifest m, ToolEffects effects)
    {
        var author = new JObject { ["name"] = m.Name };
        if (m.Summary != null) author["summary"] = m.Summary;
        author["license"] = m.License;
        var o = new JObject { ["id"] = m.Id, ["version"] = m.Version, ["level"] = Text(WidgetCheck.LevelOf(effects)), ["does"] = WidgetCheck.Describe(effects), ["byAuthor"] = author };
        if (m.Inputs.Count > 0)
        {
            var inputs = JArray.FromObject(m.Inputs);
            foreach (var i in inputs.OfType<JObject>()) i.Remove("node");
            o["inputs"] = inputs;
        }
        return o;
    }

    // ---------- Export ----------

    private CortexResult<object> Export(JObject input)
    {
        var name = input["graph"]?.Value<string>();
        if (string.IsNullOrWhiteSpace(name)) return Fail("graph is required: the name of a saved graph");
        var graph = _graphs.Store.Load(name!);
        if (graph == null) return Fail($"No graph named '{name}'");

        var before = _store.MadeFrom(graph.WorkflowId!);
        var manifest = new WidgetManifest
        {
            Id = before?.Id ?? FluxGraph.NewId("w-"),
            Version = input["version"]?.Value<string>() ?? Next(before?.Version),
            Name = input["name"]?.Value<string>()?.Trim() ?? graph.Name,
            Summary = input["summary"]?.Value<string>()?.Trim(),
            License = input["license"]?.Value<string>()?.Trim() ?? "MIT",
            Requires = new WidgetRequires { RevitFlux = RevitFluxVersion },
            Inputs = input["inputs"] is JArray asked ? asked.OfType<JObject>().Select(o => ToInput(graph, o)).ToList() : WidgetInputs.Suggest(graph)
        };
        var clean = WidgetClean.Clean(graph, manifest.Name);
        var report = WidgetCheck.Analyze(manifest, clean);
        if (report.Problems.Count > 0)
            return Fail("Not exported: " + string.Join("; ", report.Problems.Take(8)) + (report.Problems.Count > 8 ? $" (+{report.Problems.Count - 8} more)" : ""));

        var file = input["file"]?.Value<string>() is { Length: > 0 } given ? given
            : Path.Combine(_store.Folder, "exported", GraphStore.Clean(manifest.Name) + "-" + manifest.Version + WidgetFile.Extension);
        if (!Path.IsPathRooted(file) || !file.EndsWith(WidgetFile.Extension, StringComparison.OrdinalIgnoreCase))
            return Fail($"file must be a full path that ends with {WidgetFile.Extension}");
        if (File.Exists(file) && input["overwrite"]?.Value<bool?>() != true) return Fail($"{file} exists", "Pass overwrite:true, or another version or file.");
        var bytes = WidgetFile.Write(manifest, clean);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, bytes);
        _store.RememberMade(graph.WorkflowId!, manifest);

        var result = Describe(manifest, report.Effects);
        result["file"] = file;
        var visible = WidgetClean.Visible(manifest, clean);
        result["visible"] = new JObject(visible.Take(MaxVisible).GroupBy(v => v.where).Select(g => new JProperty(g.Key, WidgetText.Short(string.Join(" | ", g.Select(v => v.value)), 200))));
        if (visible.Count > MaxVisible) result["visibleOmitted"] = visible.Count - MaxVisible;
        result["note"] = "Anyone with the file can read everything under visible. Have the user check it for client or project names before sharing.";
        return CortexResult<object>.Ok(result);
    }

    private static string Next(string? version) =>
        version != null && Version.TryParse(version, out var v) ? $"{v.Major}.{v.Minor}.{v.Build + 1}" : "1.0.0";

    /// <summary>{node: id or parameter name, label?, type?, unit?, min?, max?, category?, options?}</summary>
    private static WidgetInput ToInput(FluxGraph graph, JObject o)
    {
        var known = new[] { "node", "label", "type", "unit", "min", "max", "category", "options" };
        if (o.Properties().FirstOrDefault(p => !known.Contains(p.Name)) is { } odd) throw new WidgetException($"inputs: unknown field '{odd.Name}' ({string.Join(", ", known)})");
        var name = o["node"]?.Value<string>() ?? "";
        var node = graph.Node(name) ?? graph.Nodes.FirstOrDefault(n => string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase))
                   ?? throw new WidgetException($"inputs: the graph has no node '{name}'");
        var input = WidgetInputs.For(node);
        if (o["label"] != null) input.Label = o["label"]!.Value<string>() ?? "";
        if (o["type"] != null) input.Type = o["type"]!.Value<string>() ?? "";
        input.Unit = o["unit"]?.Value<string>();
        if (o["min"] != null) input.Min = o["min"]!.Value<double?>();
        if (o["max"] != null) input.Max = o["max"]!.Value<double?>();
        input.Category = o["category"]?.Value<string>();
        input.Options = o["options"]?.ToObject<List<string>>();
        return input;
    }

    // ---------- Import ----------

    private CortexResult<object> Import(JObject input, CortexSession session)
    {
        var file = input["file"]?.Value<string>();
        if (string.IsNullOrWhiteSpace(file) || !Path.IsPathRooted(file) || !File.Exists(file)) return Fail("file is required: the full path of a .fluxwidget file");
        if (!file!.EndsWith(WidgetFile.Extension, StringComparison.OrdinalIgnoreCase)) return Fail($"Not a {WidgetFile.Extension} file");
        var bytes = WidgetFile.ReadBytes(file);
        var package = WidgetFile.Read(bytes);
        var m = package.Manifest;
        var report = WidgetCheck.Analyze(m, package.Graph);
        if (report.Problems.Count > 0)
            return Fail("Refused: " + string.Join("; ", report.Problems.Take(8)) + (report.Problems.Count > 8 ? $" (+{report.Problems.Count - 8} more)" : ""));
        if (m.Unsupported(RevitFluxVersion, null) is { } unsupported) return Fail($"This widget {unsupported}");
        var installed = _store.List().FirstOrDefault(w => w.Id == m.Id);
        if (WidgetStore.Conflict(installed, m, bytes) is { } conflict) return Fail("Not installed: " + conflict);

        var result = Describe(m, report.Effects);
        result["steps"] = Steps(package.Graph);
        var more = installed == null ? ToolEffects.None : report.Effects & ~installed.Granted;
        if (installed != null)
        {
            result["updates"] = $"{installed.Name} {installed.Version}";
            if (more != 0) result["newlyDoes"] = WidgetCheck.Describe(more);
        }
        if (input["dryRun"]?.Value<bool?>() ?? true)
        {
            result["dryRun"] = true;
            return CortexResult<object>.Ok(result);
        }
        var what = installed == null ? $"install the widget '{m.Name}' {m.Version}" : $"update the widget '{installed.Name}' {installed.Version} to '{m.Name}' {m.Version}";
        var about = WidgetCheck.Describe(report.Effects) + (more != 0 ? " New in this version: " + WidgetCheck.Describe(more) : "")
                    + " The file does not prove who made it." + (m.Summary != null ? $" Its author says: \"{m.Summary}\"" : "");
        // Asks in Auto mode too: this yes is what every later run is held against.
        if (!session.RequestConfirmation(what, 1, about, critical: true))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Cancelled: nothing was installed");
        _store.Install(bytes, report.Effects);
        result["installed"] = true;
        return CortexResult<object>.Ok(result);
    }

    private CortexResult<object> Remove(JObject input, CortexSession session)
    {
        // By the list alone: a widget whose file is damaged can still be removed.
        var installed = Installed(input);
        var result = new JObject { ["name"] = installed.Name, ["version"] = installed.Version };
        if (input["dryRun"]?.Value<bool?>() ?? true)
        {
            result["dryRun"] = true;
            result["note"] = "What it made in models stays, as ordinary elements.";
            return CortexResult<object>.Ok(result);
        }
        if (!session.RequestConfirmation($"remove the widget '{installed.Name}'", 1, "Deletes the installed widget file. Models are not changed."))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Cancelled by the user");
        _store.Remove(installed.Id);
        result["removed"] = true;
        return CortexResult<object>.Ok(result);
    }

    // ---------- Run ----------

    private CortexResult<object> Run(JObject input, CortexSession session, bool apply)
    {
        var installed = Installed(input);
        var package = _store.Load(installed);
        if (session.Store.Get<object>("activeDocument") is not Document doc) return Fail("No document open in Revit");
        int? year = int.TryParse(doc.Application.VersionNumber, out var y) ? y : null;
        if (package.Manifest.Unsupported(RevitFluxVersion, year) is { } unsupported) return Fail($"This widget {unsupported}");

        var set = input["set"] as JObject;
        if (set != null) set = Selection(package.Manifest, set, doc);
        var problems = WidgetInputs.Apply(package.Manifest, package.Graph, set, DocumentScope.IdentityOf(doc));
        problems.AddRange(WrongCategory(package.Manifest, package.Graph, doc));
        if (problems.Count > 0) return Fail(string.Join("; ", problems.Take(8)));

        // Only what a widget run may say: no canvas key, muted nodes or bindModel.
        var run = new JObject();
        foreach (var field in new[] { "resolve", "bindingVersion" })
            if (input[field] != null) run[field] = input[field]!.DeepClone();
        return _graphs.ReconcileWidget(package.Graph, new WidgetGuard(package.Manifest, installed.Granted), run, session, apply);
    }

    /// <summary>"selection" for an elements input is what is selected in Revit now.</summary>
    private static JObject Selection(WidgetManifest manifest, JObject set, Document doc)
    {
        var copy = (JObject)set.DeepClone();
        foreach (var p in copy.Properties().Where(p => p.Value.Type == JTokenType.String && p.Value.Value<string>() == "selection").ToList())
            if (manifest.Inputs.Any(i => i.Type == "elements" && i.Label.Equals(p.Name, StringComparison.OrdinalIgnoreCase)))
                p.Value = new JArray(new Autodesk.Revit.UI.UIDocument(doc).Selection.GetElementIds().Select(IdOf));
        return copy;
    }

    private static IEnumerable<string> WrongCategory(WidgetManifest manifest, FluxGraph graph, Document doc)
    {
        foreach (var input in manifest.Inputs.Where(i => i.Type == "elements"))
        {
            var ids = graph.Nodes.First(n => n.Uid == input.Node).Ids ?? new List<long>();
            var elements = ids.Select(id => (id, element: doc.GetElement(ToId(id)))).ToList();
            var gone = elements.Where(e => e.element == null).Select(e => e.id).ToList();
            if (gone.Count > 0) { yield return $"{input.Label}: not in this model: {string.Join(", ", gone.Take(5))}"; continue; }
            if (input.Category == null) continue;
            if (!Enum.TryParse<BuiltInCategory>(input.Category, out var category)) { yield return $"{input.Label}: this Revit does not know {input.Category}"; continue; }
            var other = elements.Count(e => e.element!.Category == null || IdOf(e.element.Category.Id) != (long)category);
            if (other > 0) yield return $"{input.Label}: {other} of {elements.Count} are not {input.Category}";
        }
    }

    private static long IdOf(ElementId id) =>
#if REVIT2024_OR_GREATER
        id.Value;
#else
        id.IntegerValue;
#endif

    private static ElementId ToId(long id) =>
#if REVIT2024_OR_GREATER
        new ElementId(id);
#else
        new ElementId((int)id);
#endif
}
