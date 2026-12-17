using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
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

    public GraphTool(CortexRouter router, GraphStore? store = null)
    {
        _router = router;
        _store = store ?? new GraphStore();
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
                "create" => Create(input),
                "save" => Save(input),
                "edit" => Edit(input),
                "nodes" => Nodes(input),
                "get" => Get(input),
                "list" => List(),
                "run" => Run(input, session),
                "bake" => Bake(input),
                "show" => Show(input),
                "delete" => Delete(input, session),
                _ => Fail($"Unknown action '{action}'. Use history, create, save, edit, nodes, get, list, run, bake, show or delete.")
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

    private CortexResult<object> Create(JObject input)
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

    private CortexResult<object> Save(JObject input)
    {
        if (input["graph"] is not JObject json) return Fail("save needs graph: {name, nodes, wires}");
        var graph = FluxGraph.FromJson(json.ToString());
        if (input["name"]?.Value<string>() is string name && name.Trim().Length > 0) graph.Name = name.Trim();
        // Tool nodes written by hand get their inputs from their arguments.
        foreach (var node in graph.Nodes.Where(n => n.Kind == NodeKind.Tool && n.Inputs.Count == 0 && n.Args != null))
            node.Inputs = ArgPaths.Inputs(node.Args!, out _);
        var problems = graph.Nodes.Where(n => n.Kind == NodeKind.Tool && (string.IsNullOrEmpty(n.Tool) || !_router.HasTool(n.Tool!)))
            .Select(n => $"{n.Id}: unknown tool '{n.Tool}'").ToList();
        problems.AddRange(graph.DroppedWires);
        problems.AddRange(Expose(graph, input["expose"] as JArray, null));
        try { GraphEvaluator.Order(graph); }
        catch (InvalidOperationException ex) { return Fail(ex.Message); }
        return Finish(graph, input, problems);
    }

    /// <summary>Small edits (add, wire, unwire, set, remove) to a saved graph, all or nothing.</summary>
    private CortexResult<object> Edit(JObject input)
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
        var edited = GraphPatch.Apply(graph, ops, _router.HasTool, out var refs, out var problems);
        if (problems.Count > 0)
            return Fail("Nothing was changed: " + string.Join("; ", problems.Take(8)) + (problems.Count > 8 ? $" (+{problems.Count - 8} more)" : ""),
                "action nodes lists library entries with their ports.");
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
                var evaluator = new GraphEvaluator((node, args) => RunNode(node, args, session, report, doc)) { Muted = muted };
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

    private ToolOutcome RunNode(GraphNode node, JObject args, CortexSession session, CallReport? report, Document doc)
    {
        var name = node.Tool!;
        if (name is "graph" or "send_code_to_revit")
            return ToolOutcome.Fail(name == "graph" ? "A graph cannot run another graph" : "Scripts cannot run inside a graph: call send_code_to_revit directly");
        // A graph run applies: a node's recorded dryRun never turns it into a silent preview,
        // and a node that cannot apply here is refused, never run in another mode.
        args = PreviewPolicy.ForMode(name, args, _router.IsToolReadOnly(name), CallMode.Apply, out var modeError);
        if (modeError != null) return ToolOutcome.Fail($"{name}: {modeError}");
        var problem = _router.BatchProblem(name, args, out var tool);
        if (problem != null) return ToolOutcome.Fail($"{name}: {problem}");
        if (report != null) report.Tool = name;

        using var step = report?.BeginStep();
        CortexResult<object> r;
        try { r = tool!.Execute(args, session); }
        catch (Exception ex) { r = CortexResult<object>.Fail(CortexErrorCode.Unknown, $"{name} failed: {ex.Message}"); }
        if (!r.Success) return ToolOutcome.Fail(r.Error?.Message ?? "Failed");

        var data = r.Data == null ? null : r.Data as JToken ?? JToken.FromObject(r.Data);
        // A tool can report success while every item failed: its data says so.
        if (data is JObject o && o["success"]?.Type == JTokenType.Boolean && !o["success"]!.Value<bool>())
            return ToolOutcome.Fail(o["error"]?.ToString() ?? o["message"]?.ToString() ?? "Failed");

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
        var result = new JObject { ["name"] = graph.Name };
        if (parameters.Count > 0) result["parameters"] = parameters;
        result["nodes"] = nodes;
        return result;
    }
}
