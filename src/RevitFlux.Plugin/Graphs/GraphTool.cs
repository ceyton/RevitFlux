using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Core.Widgets;
using RevitFlux.Plugin.Caching;
using RevitFlux.Plugin.Threading;

namespace RevitFlux.Plugin.Graphs;

/// <summary>Opens graphs in the canvas window. Set by the add-in; null in tests.</summary>
public interface IGraphCanvas
{
    void Show(FluxGraph? graph);
}

/// <summary>
/// Node graphs made of recorded tool calls. history: the calls this session recorded, by task.
/// create: a graph from calls (inputs become editable, later calls that used earlier calls' new
/// ids are wired to them) with optional sliders; saved and opened in the canvas. run: in one
/// undo step; by default it replaces what the graph's previous run created.
/// </summary>
[ToolSafety(false, false)]
public sealed class GraphTool : ICortexTool, ICommandTimeoutTool
{
    private readonly CortexRouter _router;
    private readonly GraphStore _store;

    /// <summary>Elements the last run of each graph created, by graph key, so the next run can replace them.</summary>
    /// <summary>What each graph key's last run created, by UniqueId (numeric ids are only
    /// handles for this session). Memory only: Keep (bake) releases them.</summary>
    private readonly Dictionary<string, (string document, List<string> uniqueIds)> _lastRuns =
        new Dictionary<string, (string, List<string>)>(StringComparer.OrdinalIgnoreCase);

    private readonly BindingStore _bindings;

    public GraphTool(CortexRouter router, GraphStore? store = null, BindingStore? bindings = null)
    {
        _router = router;
        _store = store ?? new GraphStore();
        // Bindings live next to the graphs, in their own folder: never inside a graph file.
        _bindings = bindings ?? new BindingStore(System.IO.Path.Combine(_store.Folder, "bindings"));
    }

    public static IGraphCanvas? Canvas { get; set; }

    /// <summary>Known only in this process: run keys from the canvas start with it. The user's own
    /// slider moves replace the last run without asking; a run the assistant starts asks first.</summary>
    public static readonly string CanvasToken = "canvas-" + Guid.NewGuid().ToString("N");

    public string Name => "graph";
    public string Category => "Meta";
    public bool RequiresDocument => false;
    public bool IsDynamic => false;
    public string Description => "Node graphs of recorded tool calls: edit inputs, add sliders, run again.";
    public int CommandTimeoutSeconds => 600;

    public GraphStore Store => _store;

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var action = (input["action"]?.Value<string>() ?? "list").Trim().ToLowerInvariant();
        try
        {
            return action switch
            {
                "history" => History(input),
                "create" => Create(input, session),
                "save" => Save(input, session),
                "edit" => Edit(input, session),
                "nodes" => Nodes(input),
                "get" => Get(input),
                "list" => List(),
                "run" => Run(input, session),
                "preview" => Reconcile(input, session, apply: false),
                "apply" => Reconcile(input, session, apply: true),
                "bake" => Bake(input),
                "keep" => Keep(input, session),
                "show" => Show(input),
                "delete" => Delete(input, session),
                _ => Fail($"Unknown action '{action}'. Use history, create, save, edit, nodes, get, list, preview, apply, keep, run, bake, show or delete.")
            };
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or Newtonsoft.Json.JsonException or System.IO.IOException)
        {
            return Fail(ex.Message);
        }
    }

    private static CortexResult<object> Fail(string message, string? suggestion = null) =>
        CortexResult<object>.Fail(CortexErrorCode.InvalidInput, message, suggestion);

    private CortexResult<object> History(JObject input)
    {
        var calls = _router.History.Snapshot();
        var task = input["task"]?.Value<int?>();
        var rows = new JArray();
        var shown = task != null ? calls.Where(c => c.Task == task).ToList()
            : calls.Where(c => c.Task >= (calls.LastOrDefault()?.Task ?? 0) - 4).ToList();
        foreach (var c in shown)
        {
            var row = new JObject { ["id"] = c.Id, ["task"] = c.Task, ["tool"] = c.Tool, ["at"] = c.AtUtc.ToLocalTime().ToString("HH:mm") };
            if (c.Added.Count > 0) row["added"] = c.Added.Count;
            if (c.Modified.Count > 0) row["modified"] = c.Modified.Count;
            rows.Add(row);
        }
        var result = new JObject { ["calls"] = rows, ["total"] = calls.Count };
        if (shown.Count < calls.Count) result["note"] = task != null ? "Only this task." : "The last 5 tasks; pass task for another.";
        return CortexResult<object>.Ok(result);
    }

    private CortexResult<object> Create(JObject input, CortexSession session)
    {
        IReadOnlyList<RecordedCall> calls;
        if (input["calls"] is JArray ids && ids.Count > 0)
        {
            calls = _router.History.Find(ids.Select(t => t.Value<int>()));
            var missing = ids.Select(t => t.Value<int>()).Except(calls.Select(c => c.Id)).ToList();
            if (missing.Count > 0) return Fail($"Calls not in the history: {string.Join(", ", missing)}", "action history lists them.");
        }
        else
        {
            calls = _router.History.Task(input["task"]?.Value<int?>() ?? 0);
        }
        if (calls.Count == 0) return Fail("No recorded calls to convert", "Only successful calls that change the model are recorded, in this Revit session.");

        var graph = GraphBuilder.FromCalls(calls, input["name"]?.Value<string>() ?? $"Task {calls[0].Task}");
        graph.Description = input["description"]?.Value<string>();
        var byCall = calls.OrderBy(c => c.Id).Select((c, i) => (c.Id, graph.Nodes[i].Id)).ToDictionary(p => p.Item1, p => p.Item2);
        var problems = Expose(graph, input["expose"] as JArray, byCall);
        // Recorded calls hold this model's element ids.
        if (ActiveModelKey(session) is string model) ModelGuard.Bind(graph, model);
        return Finish(graph, input, problems);
    }

    /// <summary>expose: [{node | call, input, name?, min?, max?, step?}]: a slider (or toggle, text, point) per input.</summary>
    private static List<string> Expose(FluxGraph graph, JArray? specs, IDictionary<int, string>? byCall)
    {
        var problems = new List<string>();
        if (specs == null) return problems;
        foreach (var spec in specs.OfType<JObject>())
        {
            var nodeId = spec["node"]?.Value<string>();
            if (nodeId == null && spec["call"] != null && byCall != null && byCall.TryGetValue(spec["call"]!.Value<int>(), out var mapped)) nodeId = mapped;
            var inputName = spec["input"]?.Value<string>() ?? "";
            var node = nodeId == null ? null : graph.Node(nodeId);
            var inputMatch = node?.Inputs.FirstOrDefault(i => i.Name == inputName)
                             ?? node?.Inputs.FirstOrDefault(i => string.Equals(i.Path, inputName, StringComparison.Ordinal))
                             ?? node?.Inputs.FirstOrDefault(i => string.Equals(i.Name, inputName, StringComparison.OrdinalIgnoreCase));
            if (node == null || inputMatch == null)
            {
                problems.Add($"expose {nodeId ?? spec["call"]?.ToString() ?? "?"}.{inputName}: no such node input");
                continue;
            }
            var made = GraphBuilder.Expose(graph, node.Id, inputMatch.Name, spec["name"]?.Value<string>(),
                spec["min"]?.Value<double?>(), spec["max"]?.Value<double?>(), spec["step"]?.Value<double?>());
            if (made == null) problems.Add($"expose {node.Id}.{inputMatch.Name}: an id list cannot take a slider");
        }
        return problems;
    }

    private CortexResult<object> Save(JObject input, CortexSession session)
    {
        if (input["graph"] is not JObject json) return Fail("save needs graph: {name, nodes, wires}");
        var graph = FluxGraph.FromJson(json.ToString());
        if (input["name"]?.Value<string>() is string name && name.Trim().Length > 0) graph.Name = name.Trim();
        var problems = graph.Nodes.Where(n => n.Kind == NodeKind.Tool && (string.IsNullOrEmpty(n.Tool) || !_router.HasTool(n.Tool!)))
            .Select(n => $"{n.Id}: unknown tool '{n.Tool}'").ToList();
        problems.AddRange(graph.DroppedWires);
        problems.AddRange(Expose(graph, input["expose"] as JArray, null));
        try { GraphEvaluator.Order(graph); }
        catch (InvalidOperationException ex) { return Fail(ex.Message); }
        // Written now by the assistant, in this model: its ids are this model's.
        if (graph.RecordedIn == null && ActiveModelKey(session) is string here) ModelGuard.Bind(graph, here);
        return Finish(graph, input, problems);
    }

    /// <summary>Small edits (add, wire, unwire, set, remove) to a saved graph, all or nothing.</summary>
    private CortexResult<object> Edit(JObject input, CortexSession session)
    {
        if (input["ops"] is not JArray ops || ops.Count == 0) return Fail("edit needs ops: [{add|wire|unwire|set|remove ...}]");
        var graph = Load(input, out var error);
        if (graph == null)
        {
            // A new graph by that name.
            var name = input["name"]?.Value<string>();
            if (string.IsNullOrWhiteSpace(name)) return Fail(error!);
            graph = new FluxGraph { Name = name!.Trim() };
        }
        else if (input["graph"] == null)
        {
            // A patch is made against what the assistant read: a graph changed since then (on the
            // canvas or by another call) is not patched blind.
            var current = GraphRevision.Of(graph);
            var expected = input["revision"]?.Value<string>();
            if (expected == null)
                return Fail($"edit needs revision: the graph's revision is {current}", "get, create, save and edit replies carry it.");
            if (!string.Equals(expected, current, StringComparison.Ordinal))
                return Fail($"The graph changed since revision {expected} (now {current}): nothing was changed.", "Read it again with action get, then patch.");
        }
        var edited = GraphPatch.Apply(graph, ops, _router.HasTool, out var refs, out var problems);
        if (problems.Count > 0)
            return Fail("Nothing was changed: " + string.Join("; ", problems.Take(8)) + (problems.Count > 8 ? $" (+{problems.Count - 8} more)" : ""),
                "action nodes lists library entries with their ports.");
        BindNew(edited, session);
        var result = Finish(edited, input, new List<string>());
        if (result.Data is JObject o && refs.Count > 0) o["refs"] = JObject.FromObject(refs);
        return result;
    }

    /// <summary>Library entries for a search, with typed ports, so wires can be planned without trial runs.</summary>
    private static CortexResult<object> Nodes(JObject input)
    {
        var query = input["query"]?.Value<string>();
        const int max = 25;
        var found = NodeLibrary.Search(NodeLibrary.Entries, query, int.MaxValue);
        var result = new JObject { ["nodes"] = new JArray(found.Take(max).Select(NodeLibrary.Describe)) };
        if (found.Count > max) result["note"] = $"First {max} of {found.Count}; narrow the query.";
        result["other"] = "Any tool: edit op {add, tool, args}; its inputs come from args.";
        return CortexResult<object>.Ok(result);
    }

    private CortexResult<object> Finish(FluxGraph graph, JObject input, List<string> problems)
    {
        var path = _store.Save(graph);
        var open = input["open"]?.Value<bool?>() ?? true;
        if (open) Canvas?.Show(graph.Clone());
        var result = Describe(graph);
        result["file"] = path;
        if (open && Canvas != null) result["opened"] = true;
        if (problems.Count > 0) result["problems"] = new JArray(problems);
        return CortexResult<object>.Ok(result);
    }

    private FluxGraph? Load(JObject input, out string? error)
    {
        error = null;
        if (input["graph"] is JObject inline) return FluxGraph.FromJson(inline.ToString());
        var name = input["name"]?.Value<string>();
        if (string.IsNullOrWhiteSpace(name)) { error = "name is required"; return null; }
        var graph = _store.Load(name!);
        if (graph == null) error = $"No graph named '{name}'. Saved: {string.Join(", ", _store.List().Take(20).Select(e => e.Name))}";
        return graph;
    }

    private CortexResult<object> Get(JObject input)
    {
        var graph = Load(input, out var error);
        return graph == null ? Fail(error!) : CortexResult<object>.Ok(Describe(graph));
    }

    private CortexResult<object> List()
    {
        var entries = _store.List();
        return CortexResult<object>.Ok(new JObject
        {
            ["graphs"] = new JArray(entries.Select(e => new JObject { ["name"] = e.Name, ["saved"] = e.ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm") })),
            ["folder"] = _store.Folder
        });
    }

    private CortexResult<object> Show(JObject input)
    {
        if (Canvas == null) return Fail("The canvas is not available here");
        FluxGraph? graph = null;
        if (input["name"] != null || input["graph"] != null)
        {
            graph = Load(input, out var error);
            if (graph == null) return Fail(error!);
        }
        Canvas.Show(graph);
        return CortexResult<object>.Ok(new JObject { ["opened"] = graph?.Name ?? "canvas" });
    }

    private CortexResult<object> Delete(JObject input, CortexSession session)
    {
        var name = input["name"]?.Value<string>();
        if (string.IsNullOrWhiteSpace(name) || !_store.Exists(name!)) return Fail($"No graph named '{name}'");
        if (input["dryRun"]?.Value<bool?>() ?? true)
            return CortexResult<object>.Ok(new JObject { ["dryRun"] = true, ["wouldDelete"] = _store.PathFor(name!) });
        if (!session.RequestConfirmation($"delete the graph '{name}'", 1, "Deletes the saved graph file. The model is not changed."))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Cancelled by the user");
        _store.Delete(name!);
        return CortexResult<object>.Ok(new JObject { ["deleted"] = name });
    }

    private CortexResult<object> Bake(JObject input)
    {
        var key = input["key"]?.Value<string>() ?? input["name"]?.Value<string>() ?? "";
        var had = _lastRuns.TryGetValue(key, out var last);
        _lastRuns.Remove(key);
        return CortexResult<object>.Ok(new JObject { ["kept"] = had ? last.uniqueIds.Count : 0 });
    }

    /// <summary>
    /// Runs the graph in one transaction group (one undo step). replace (default true) first
    /// deletes what this graph's previous run created. A failure rolls the whole run back.
    /// </summary>
    private CortexResult<object> Run(JObject input, CortexSession session)
    {
        var graph = Load(input, out var error);
        if (graph == null) return Fail(error!);
        var unknown = GraphBuilder.Apply(graph, input["set"] as JObject);
        if (unknown.Count > 0)
            return Fail($"Unknown parameters: {string.Join(", ", unknown)}. Parameters: {string.Join(", ", graph.Parameters.Select(p => p.Name))}");
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null) return Fail("No document open in Revit");
        if (doc.IsReadOnly) return Fail("The model is read-only");
        if (CheckModel(graph, input, DocumentScope.IdentityOf(doc), session.DocumentToken) is string wrongModel) return Fail(wrongModel);

        var key = input["key"]?.Value<string>() ?? graph.Name;
        var replace = input["replace"]?.Value<bool?>() ?? true;
        var detail = input["detail"]?.Value<bool?>() ?? false;
        var muted = new HashSet<string>((input["muted"] as JArray)?.Select(t => t.ToString()) ?? Enumerable.Empty<string>());
        var docKey = RevitThreadDispatcher.DocumentKey(doc);
        var report = CallReport.Current;

        GraphRun run;
        var replaced = 0;
        using (var group = new TransactionGroup(doc, "RevitFlux: " + graph.Name))
        {
            group.Start();
            session.InBatch = true;
            try
            {
                if (replace && _lastRuns.TryGetValue(key, out var last) && last.document == docKey)
                {
                    var fromCanvas = key.StartsWith(CanvasToken, StringComparison.Ordinal);
                    // Probe what deleting the last outputs would take with it: anything the
                    // graph did not create (a tag or dimension added by hand) is collateral.
                    var plan = ReplacePlan.Make(last.uniqueIds, u => doc.GetElement(u) != null, present =>
                    {
                        var ids = present.Select(u => doc.GetElement(u)!.Id).ToList();
                        var removed = DeleteProbe.Run(doc, ids, keep: false, out _);
                        return removed.Select(id => doc.GetElement(id)?.UniqueId).Where(u => u != null)!;
                    });
                    // The canvas replaces its own outputs without asking; collateral always asks.
                    if (plan.Present.Count > 0 && (!fromCanvas || plan.NeedsReview) && !session.RequestConfirmation(
                            plan.NeedsReview
                                ? $"replace the last run of '{graph.Name}' and delete {plan.Collateral.Count} element(s) it did not create"
                                : $"replace what the last run of '{graph.Name}' created",
                            plan.Present.Count + plan.Collateral.Count,
                            plan.NeedsReview
                                ? $"Deleting the {plan.Present.Count} previous output(s) also removes {plan.Collateral.Count} element(s) that depend on them (for example tags or dimensions added by hand)."
                                : "Deletes the elements the previous run of this graph created, then runs it again."))
                    {
                        group.RollBack();
                        return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Cancelled: nothing changed",
                            "Pass replace:false to keep the last run's elements and add new ones.");
                    }
                    replaced = DeleteExisting(doc, plan.Present, out var deleteError);
                    if (deleteError != null) throw new InvalidOperationException($"Replacing the last run failed: {deleteError}");
                }
                var evaluator = new GraphEvaluator((node, args) => RunCall(node.Tool!, args, session, report, doc)) { Muted = muted };
                run = evaluator.Run(graph);
            }
            catch (Exception ex)
            {
                run = new GraphRun { Success = false, Error = ex.Message };
            }
            finally
            {
                session.InBatch = false;
                session.ApproveAll = false;
                if (report != null) report.Tool = Name;
            }
            if (run.Success) group.Assimilate();
            else group.RollBack();
        }

        if (run.Success && run.Added.Count > 0)
            _lastRuns[key] = (docKey, run.Added.Select(id => doc.GetElement(ToId(id))?.UniqueId).Where(u => u != null).Select(u => u!).ToList());
        else if (run.Success && replaced > 0) _lastRuns.Remove(key);

        var result = new JObject
        {
            ["graph"] = graph.Name,
            ["success"] = run.Success,
            ["toolCalls"] = run.ToolCalls,
            // A failed run was rolled back: it changed nothing.
            ["added"] = run.Success ? run.Added.Count : 0,
            ["modified"] = run.Success ? run.Modified : 0,
            ["elapsedMs"] = run.ElapsedMs
        };
        if (run.Success && run.Added.Count > 0) result["addedIds"] = new JArray(run.Added.Take(detail ? 5000 : 10));
        if (run.Success && replaced > 0) result["replaced"] = replaced;
        // What the Watch nodes show: the only way a value-only graph tells its result.
        var watch = new JObject();
        foreach (var node in graph.Nodes.Where(n => n.Kind == NodeKind.Watch).Take(20))
            if (run.Nodes.TryGetValue(node.Id, out var state) && state.Message != null)
                watch[string.IsNullOrWhiteSpace(node.Name) ? node.Id : node.Name!] = state.Message;
        if (watch.Count > 0) result["watch"] = watch;
        if (!run.Success)
        {
            result["error"] = run.Error;
            if (run.FailedNode != null) result["failedNode"] = run.FailedNode;
            result["rolledBack"] = true;
        }
        if (detail)
        {
            var nodes = new JObject();
            foreach (var pair in run.Nodes)
            {
                var o = new JObject { ["status"] = pair.Value.Status.ToString().ToLowerInvariant() };
                var message = pair.Value.Message;
                // A node that ran before a later one failed: what it did was undone with the run.
                if (!run.Success && pair.Value.Status == NodeStatus.Done && pair.Value.Runs > 0) message = "Undone: a later node failed";
                if (message != null) o["message"] = message;
                if (pair.Value.Runs > 0) o["runs"] = pair.Value.Runs;
                if (pair.Value.Ms > 0) o["ms"] = pair.Value.Ms;
                if (pair.Value.Outputs.Count > 0)
                {
                    var preview = new JObject();
                    var source = graph.Node(pair.Key);
                    foreach (var output in pair.Value.Outputs)
                    {
                        var isIds = source != null && !(source.Kind == NodeKind.Tool && output.Key == "result")
                                    && GraphNode.OutputType(source.Kind, output.Key) == PortType.Ids;
                        preview[output.Key] = GraphEvaluator.Preview(output.Value, isIds);
                    }
                    o["preview"] = preview;
                }
                if (run.Success && pair.Value.Outputs.TryGetValue("added", out var added) && added is JArray a && a.Count > 0) o["added"] = new JArray(a.Take(5000));
                if (pair.Value.Outputs.TryGetValue("ids", out var found) && found is JArray f && f.Count > 0) o["found"] = new JArray(f.Take(5000));
                nodes[pair.Key] = o;
            }
            result["nodes"] = nodes;
        }
        else if (!run.Success)
        {
            // Lean: only what went wrong.
            var failed = run.Nodes.Where(n => n.Value.Status == NodeStatus.Failed)
                .Select(n => new JObject { ["node"] = n.Key, ["message"] = n.Value.Message });
            result["failed"] = new JArray(failed);
        }
        // The canvas reads node states from a failed run too; the assistant gets a failure.
        if (!run.Success && !detail)
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"Graph '{graph.Name}' failed and was rolled back: {run.Error}",
                context: result.Properties().ToDictionary(p => p.Name, p => (object)p.Value));
        return CortexResult<object>.Ok(result);
    }

    // ---------- Model binding ----------

    private static string? ActiveModelKey(CortexSession session) =>
        session.Store.Get<object>("activeDocument") is Document doc ? DocumentScope.IdentityOf(doc) : null;

    /// <summary>A graph the assistant writes now, holding element ids, holds ids of the model it
    /// works in. An older graph is never bound without bindModel.</summary>
    private static void BindNew(FluxGraph graph, CortexSession session)
    {
        if (graph.LoadedFormat == 1 || graph.RecordedIn != null) return;
        if (ActiveModelKey(session) is string model) ModelGuard.Bind(graph, model);
    }

    /// <summary>Why the graph must not run in this model, or null. bindModel:true binds a graph
    /// that does not say where its ids came from (saved, when it is a saved graph).</summary>
    private string? CheckModel(FluxGraph graph, JObject input, string modelKey, string? token)
    {
        // Saved as read from disk: the values of this run (set) do not belong in the file.
        if (ModelGuard.FollowSave(graph, modelKey, token) && input["graph"] == null && _store.Load(graph.Name) is { } stored
            && ModelGuard.FollowSave(stored, modelKey, token)) _store.Save(stored);
        var problem = ModelGuard.Problem(graph, modelKey);
        if (problem == null) return null;
        var unbound = graph.RecordedIn == null && graph.Nodes.All(n => n.Model == null || n.Model == modelKey);
        if (!unbound || input["bindModel"]?.Value<bool?>() != true) return problem;
        ModelGuard.Bind(graph, modelKey);
        if (input["graph"] == null && _store.Exists(graph.Name)) _store.Save(graph);
        return ModelGuard.Problem(graph, modelKey);
    }

    /// <summary>Lets go of what the graph made in this model: the elements stay as ordinary
    /// elements, and the next apply makes new ones. Changes no element.</summary>
    private CortexResult<object> Keep(JObject input, CortexSession session)
    {
        var graph = Load(input, out var error);
        if (graph == null) return Fail(error!);
        if (ActiveModelKey(session) is not string model) return Fail("No document open in Revit");
        var file = _bindings.Load(graph.WorkflowId!);
        var binding = file.For(model, session.DocumentToken);
        if (binding.Outputs.Count == 0)
            return CortexResult<object>.Ok(new JObject { ["kept"] = 0 });
        var kept = binding.Outputs.Sum(o => o.Elements.Count);
        binding.Outputs.Clear();
        binding.Version++;
        _bindings.Save(file);
        return CortexResult<object>.Ok(new JObject { ["kept"] = kept, ["bindingVersion"] = binding.Version });
    }

    private static List<long> IdsOf(Document doc, OutputRecord record) =>
        record.Elements.Select(e => doc.GetElement(e.UniqueId)?.Id).Where(id => id != null).Select(id => IdOf(id!)).ToList();

    private static Reading ReadMine(Document doc, OutputRecord record)
    {
        var reading = new Reading();
        foreach (var e in record.Elements)
            reading.Elements.Add(doc.GetElement(e.UniqueId) is Element element ? ElementFields.Read(element) : null);
        return reading;
    }

    /// <summary>
    /// What a changed call would give each element, from a trial run that is always rolled
    /// back: no undo entry, no revision change, no question to the architect (declined). Null
    /// when it cannot be told (the trial failed, or would need an approval).
    /// </summary>
    private List<Dictionary<string, JToken>>? Predict(Document doc, ProposedCall call, OutputRecord? record, CortexSession session)
    {
        if (doc.IsReadOnly || doc.IsModifiable) return null;
        // A rolled-back trial does not take a written file back, and a widget's file step waits
        // for Apply altogether.
        if ((call.Effects & (_guard == null ? ToolEffects.WriteFile : ToolEffects.WriteFile | ToolEffects.ReadFile)) != 0) return null;
        var wasPreview = session.InPreview;
        var wasDeclining = session.DeclineConfirmations;
        session.InPreview = true;
        session.DeclineConfirmations = true;
        try
        {
            using var scratch = CallReport.Scratch(out var report);
            using var group = new TransactionGroup(doc, "RevitFlux: Predict");
            group.Start();
            try
            {
                var outcome = RunCall(call.Tool, call.Args, session, report, doc);
                if (!outcome.Success) return null;
                var ids = call.Creates ? outcome.Added : record == null ? outcome.Modified : IdsOf(doc, record);
                var fields = new List<Dictionary<string, JToken>>();
                foreach (var id in ids)
                {
                    if (doc.GetElement(ToId(id)) is not Element e) return null;
                    fields.Add(ElementFields.Read(e, forPrediction: true));
                }
                return fields;
            }
            finally
            {
                if (group.HasStarted() && !group.HasEnded()) group.RollBack();
            }
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
        finally
        {
            session.InPreview = wasPreview;
            session.DeclineConfirmations = wasDeclining;
        }
    }

    /// <summary>
    /// preview: what applying the graph would do to this model, field by field, against what the
    /// workflow made here before (its binding). Writes nothing. apply: does it in one undo step:
    /// unchanged outputs are left alone, changed fields are written in place, fields changed by
    /// hand are kept, real conflicts wait for an answer (resolve). Outputs are bound to the
    /// workflow's id and node ids, not to names.
    /// </summary>
    private CortexResult<object> Reconcile(JObject input, CortexSession session, bool apply)
    {
        var graph = Load(input, out var error);
        if (graph == null) return Fail(error!);
        var unknown = GraphBuilder.Apply(graph, input["set"] as JObject);
        if (unknown.Count > 0)
            return Fail($"Unknown parameters: {string.Join(", ", unknown)}. Parameters: {string.Join(", ", graph.Parameters.Select(p => p.Name))}");
        return Reconcile(graph, input, session, apply);
    }

    /// <summary>An installed widget: the same preview and apply, with every call held against what
    /// the user agreed to.</summary>
    internal CortexResult<object> ReconcileWidget(FluxGraph graph, WidgetGuard guard, JObject input, CortexSession session, bool apply)
    {
        _guard = guard;
        try { return Reconcile(graph, input, session, apply); }
        finally { _guard = null; }
    }

    /// <summary>Set while a widget runs (calls run one at a time, on Revit's thread).</summary>
    private WidgetGuard? _guard;

    private CortexResult<object> Reconcile(FluxGraph graph, JObject input, CortexSession session, bool apply)
    {
        var muted = new HashSet<string>((input["muted"] as JArray)?.Select(t => t.ToString()) ?? Enumerable.Empty<string>());
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
        {
            if (apply) return Fail("No document open in Revit");
            var alone = LivePreview.Propose(graph, muted);
            return CortexResult<object>.Ok(new JObject { ["graph"] = graph.Name, ["preview"] = true, ["proposal"] = alone.Summary() });
        }
        if (apply && doc.IsReadOnly) return Fail("The model is read-only");
        var modelKey = DocumentScope.IdentityOf(doc);
        if (CheckModel(graph, input, modelKey, session.DocumentToken) is string wrongModel) return Fail(wrongModel);

        var file = _bindings.Load(graph.WorkflowId!);
        var binding = file.For(modelKey, session.DocumentToken);
        if (input["bindingVersion"]?.Value<int?>() is int seen && seen != binding.Version)
            return Fail($"What this workflow made here changed since version {seen} (now {binding.Version}): nothing was changed.", "Preview again, then apply.");

        // Find steps run now, so the plan holds what is done to the elements they find; Apply uses
        // the same answers, so it does what the plan says.
        var reads = new ReadCache();
        var proposal = Reconciler.ProposeBound(graph, binding, r => IdsOf(doc, r), muted, reads,
            read: call => RunCall(call.Tool, call.Args, session, CallReport.Current, doc));
        if (CallReport.Current is { } current) current.Tool = Name;
        if (proposal.Blocked != null) return Fail(proposal.Blocked);
        var off = new HashSet<string>(graph.Nodes.Where(n => muted.Contains(n.Id)).Select(n => n.Uid ?? n.Id));
        var plan = Reconciler.Plan(proposal, binding, modelKey, r => ReadMine(doc, r), (call, record) => Predict(doc, call, record, session), off);
        plan.Display = (output, field, value) =>
            output.Record?.Elements.ElementAtOrDefault(field.Element) is { } bound && doc.GetElement(bound.UniqueId) is Element e
                ? ElementFields.Display(e, field.Field, value) : value;
        var answers = new List<string>();
        foreach (var answer in (input["resolve"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
        {
            var key = answer["key"]?.Value<string>() ?? "";
            if (!Enum.TryParse<ConflictChoice>(answer["choice"]?.Value<string>() ?? "", true, out var choice))
            {
                answers.Add($"{key}: choice is keepMine, adoptAsRule, applyProposed or detach");
                continue;
            }
            if (!plan.Resolve(key, answer["field"]?.Value<string>(), choice, answer["element"]?.Value<int?>() ?? -1))
                answers.Add($"{key}: no such output or conflict");
        }
        if (answers.Count > 0) return Fail("Nothing was changed: " + string.Join("; ", answers));

        var result = new JObject
        {
            ["graph"] = graph.Name,
            ["bindingVersion"] = binding.Version,
            ["plan"] = plan.Summary()
        };
        if (!apply)
        {
            result["preview"] = true;
            return CortexResult<object>.Ok(result);
        }
        if (plan.Unresolved.Any())
        {
            result["applied"] = false;
            result["note"] = "Outputs edited by hand conflict with the graph: answer each with resolve [{key, field?, choice}], then apply again.";
            return CortexResult<object>.Ok(result);
        }
        var remember = plan.Outputs.Any(o => o.Choice != null || o.Fields.Any(f => f.Choice != null || f.Outcome == FieldOutcome.Converged));
        if (plan.Writes == 0 && !remember && plan.Undecided.Count == 0)
        {
            result["applied"] = true;
            result["writes"] = 0;
            return CortexResult<object>.Ok(result);
        }

        // Deleting what the workflow made: the canvas's own Apply has shown the plan; the
        // assistant asks.
        var fromCanvas = (input["key"]?.Value<string>() ?? "").StartsWith(CanvasToken, StringComparison.Ordinal);
        var deletes = plan.Outputs.Where(o => o.Writes && o.DeletesOld)
            .Sum(o => o.Record?.Elements.Count ?? 0);
        if (_guard is { } widget)
        {
            // One question for the whole run; red widgets ask every time, also in Auto mode.
            if (widget.Level != WidgetLevel.Green && !session.RequestConfirmation($"run the widget '{widget.Manifest.Name}'", Math.Max(1, plan.Writes),
                    WidgetCheck.Describe(widget.Granted) + (deletes > 0 ? $" This run replaces or removes {deletes} element(s) it made before." : "")
                        + (widget.Manifest.Summary is { } about ? $" Its author says: \"{about}\"" : ""),
                    critical: widget.Level == WidgetLevel.Red))
                return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Cancelled: nothing changed");
        }
        else if (deletes > 0 && !fromCanvas && !session.RequestConfirmation($"replace or remove {deletes} element(s) '{graph.Name}' made", deletes,
                "Applying the graph deletes outputs it no longer proposes in this form and makes them again."))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Cancelled: nothing changed");

        var byCall = plan.Outputs.Where(o => o.Call != null).ToDictionary(o => o.Call!.NodeUid + "#" + o.Call.Index);
        var made = new Dictionary<string, List<BoundElement>>(StringComparer.Ordinal);
        var report = CallReport.Current;
        var problems = new List<string>();
        var written = 0;
        GraphRun run;
        using (var group = new TransactionGroup(doc, "RevitFlux: " + graph.Name))
        {
            group.Start();
            session.InBatch = true;
            try
            {
                GraphEvaluator? evaluator = null;
                evaluator = new GraphEvaluator((node, args) =>
                {
                    var item = evaluator!.Current!;
                    if (node.Reads && reads.Get(node.Uid ?? node.Id, ArgsDigest.Of(args), 0) is { } answer)
                        return new ToolOutcome { Success = true, Result = answer };
                    if (!byCall.TryGetValue((node.Uid ?? node.Id) + "#" + item.Index, out var output))
                        return RunCall(node.Tool!, args, session, report, doc);
                    return ApplyOutput(doc, output, args, session, report, made, problems, ref written);
                }) { Muted = muted };
                run = evaluator.Run(graph);
                if (run.Success)
                    foreach (var output in plan.Outputs.Where(o => o.Action == OutputAction.Remove && o.Writes))
                    {
                        DeleteExisting(doc, output.Record!.Elements.Select(e => e.UniqueId).ToList(), out var deleteError);
                        if (deleteError != null) throw new InvalidOperationException("Removing an output failed: " + deleteError);
                    }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Autodesk.Revit.Exceptions.ApplicationException or ArgumentException)
            {
                run = new GraphRun { Success = false, Error = ex.Message };
            }
            finally
            {
                session.InBatch = false;
                session.ApproveAll = false;
                if (report != null) report.Tool = Name;
            }
            if (run.Success && problems.Count == 0) group.Assimilate();
            else group.RollBack();
        }
        if (!run.Success || problems.Count > 0)
        {
            var why = run.Error ?? string.Join("; ", problems.Take(5));
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"Applying '{graph.Name}' failed and was rolled back: {why}");
        }
        Reconciler.Commit(binding, plan, made);
        _bindings.Save(file);
        result["applied"] = true;
        result["writes"] = plan.Writes;
        result["fieldsWritten"] = written;
        result["bindingVersion"] = binding.Version;
        result["toolCalls"] = run.ToolCalls;
        return CortexResult<object>.Ok(result);
    }

    /// <summary>One planned output during apply: left alone, updated in place, or made (again).</summary>
    private ToolOutcome ApplyOutput(Document doc, PlannedOutput output, JObject args, CortexSession session, CallReport? report,
        Dictionary<string, List<BoundElement>> made, List<string> problems, ref int written)
    {
        var call = output.Call!;
        var keep = output.Choice is ConflictChoice.KeepMine or ConflictChoice.Detach
                   || output.Action is OutputAction.Unchanged or OutputAction.Detached
                   || (output.Action == OutputAction.Missing && output.Choice != ConflictChoice.ApplyProposed)
                   || (output.Action == OutputAction.Update && !output.Writes);
        if (keep) return Existing(doc, output);
        if (output.Action == OutputAction.Update)
        {
            var outcome = Existing(doc, output);
            using var t = new Transaction(doc, "RevitFlux: update outputs");
            t.Start();
            foreach (var field in output.Fields.Where(f => f.Writes != null))
            {
                if (doc.GetElement(output.Record!.Elements[field.Element].UniqueId) is not Element e) { problems.Add($"{output.Key}: element gone"); continue; }
                var why = ElementFields.Write(e, field.Field, field.Writes!);
                if (why != null) problems.Add($"{output.Key} {field.Field}: {why}");
                else { written++; outcome.Modified.Add(IdOf(e.Id)); }
            }
            if (t.Commit() != TransactionStatus.Committed) problems.Add($"{output.Key}: Revit did not take the changes");
            return outcome;
        }
        // Create, Recreate, or Missing made again: replace this output only.
        if (output.DeletesOld)
        {
            DeleteExisting(doc, output.Record!.Elements.Select(e => e.UniqueId).ToList(), out var deleteError);
            if (deleteError != null) return ToolOutcome.Fail($"Replacing {output.Key} failed: {deleteError}");
        }
        var result = RunCall(call.Tool, args, session, report, doc);
        if (!result.Success) return result;
        var ids = call.Creates ? result.Added : result.Modified;
        var elements = new List<BoundElement>();
        foreach (var id in ids)
            if (doc.GetElement(ToId(id)) is Element e)
                elements.Add(new BoundElement { UniqueId = e.UniqueId, Fields = ElementFields.Read(e) });
        if (elements.Count > 0) made[output.Key] = elements;
        return result;
    }

    /// <summary>An output left as it is: what is wired after it sees its existing elements.</summary>
    private static ToolOutcome Existing(Document doc, PlannedOutput output)
    {
        var outcome = new ToolOutcome { Success = true };
        if (output.Record != null && output.Call?.Creates == true) outcome.Added.AddRange(IdsOf(doc, output.Record));
        return outcome;
    }

    private static long IdOf(ElementId id) =>
#if REVIT2024_OR_GREATER
        id.Value;
#else
        id.IntegerValue;
#endif

    /// <summary>Deletes the previous outputs (with what depends on them, already approved) and
    /// returns how many of the outputs are actually gone. error is set when Revit refused.</summary>
    private static int DeleteExisting(Document doc, IReadOnlyList<string> uniqueIds, out string? error)
    {
        error = null;
        var ids = uniqueIds.Select(u => doc.GetElement(u)?.Id).Where(id => id != null).Select(id => id!).ToList();
        if (ids.Count == 0) return 0;
        DeleteProbe.Run(doc, ids, keep: true, out error);
        if (error != null) return 0;
        return uniqueIds.Count(u => doc.GetElement(u) == null);
    }

    private static ElementId ToId(long id) =>
#if REVIT2024_OR_GREATER
        new ElementId(id);
#else
        new ElementId((int)id);
#endif

    private ToolOutcome RunCall(string name, JObject args, CortexSession session, CallReport? report, Document doc)
    {
        // Wired values are known only now: the final arguments are what counts.
        if (_guard?.Refuse(name, args) is string refused) return ToolOutcome.Fail(refused);
        if (report != null) report.Tool = name;

        // The shared action path (same as a direct call and a batch call). A graph run applies:
        // a node's recorded dryRun never turns it into a silent preview, and a node that cannot
        // apply here is refused, never run in another mode. Scripts and graphs are refused.
        using var step = report?.BeginStep();
        var r = _router.RunInline(name, args, Core.Execution.ActionOrigin.Graph, CallMode.Apply);
        if (!r.Success) return ToolOutcome.Fail(r.Error?.Message ?? "Failed");
        var data = r.Data == null ? null : r.Data as JToken ?? JToken.FromObject(r.Data);

        var outcome = new ToolOutcome { Success = true, Result = data };
        if (step != null)
        {
            step.Verify(id => DocumentChangeWatcher.Exists(doc, id));
            outcome.Added.AddRange(step.Added);
            outcome.Modified.AddRange(step.Modified);
        }
        if (outcome.Added.Count == 0 && data is JObject reply)
        {
            // No change events (no report): fall back to the ids the tool says it created.
            foreach (var field in new[] { "createdElementIds", "createdIds", "newIds", "elementIds" })
            {
                if (reply[field] is JArray list && field != "elementIds")
                {
                    outcome.Added.AddRange(list.Where(t => t.Type == JTokenType.Integer).Select(t => t.Value<long>()));
                    break;
                }
            }
        }
        return outcome;
    }

    /// <summary>A short description for the assistant: parameters, nodes with inputs, and what feeds them.</summary>
    public static JObject Describe(FluxGraph graph)
    {
        var parameters = new JArray(graph.Parameters.Select(p =>
        {
            var o = new JObject { ["name"] = p.Name, ["kind"] = p.Kind.ToString().ToLowerInvariant() };
            if (p.Kind == NodeKind.Number) { o["value"] = p.Value; o["min"] = p.Min; o["max"] = p.Max; }
            else if (p.Kind == NodeKind.Toggle) o["value"] = p.Value != 0;
            else o["value"] = p.Text;
            return o;
        }));
        var nodes = new JArray(graph.Nodes.Where(n => !n.IsParameter).Select(n =>
        {
            var o = new JObject { ["id"] = n.Id, ["kind"] = n.Kind.ToString().ToLowerInvariant() };
            if (n.Tool != null) o["tool"] = n.Tool;
            if (n.Kind == NodeKind.Expression) o["formula"] = n.Text;
            var inputs = new JArray(n.Inputs.Select(i =>
            {
                var from = graph.Into(n.Id, i.Name).Select(w => w.From + "." + w.FromPort).ToList();
                return from.Count > 0 ? $"{i.Name} <- {string.Join(" + ", from)}" : i.Name;
            }));
            if (inputs.Count > 0) o["inputs"] = inputs;
            return o;
        }));
        var result = new JObject { ["name"] = graph.Name, ["revision"] = GraphRevision.Of(graph) };
        if (parameters.Count > 0) result["parameters"] = parameters;
        result["nodes"] = nodes;
        return result;
    }
}
