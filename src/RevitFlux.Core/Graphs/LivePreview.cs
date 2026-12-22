using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Core.Graphs;

/// <summary>A stable digest of tool arguments: same values in any property order give the same digest.</summary>
public static class ArgsDigest
{
    public static string Of(JToken? args)
    {
        var canonical = Canonical(args)?.ToString(Formatting.None) ?? "null";
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(canonical));
        return string.Concat(bytes.Take(8).Select(b => b.ToString("x2")));
    }

    /// <summary>Same values, whatever the order of the properties and however a whole number is written.</summary>
    public static bool Same(JToken? a, JToken? b) =>
        string.Equals(Canonical(a)?.ToString(Formatting.None), Canonical(b)?.ToString(Formatting.None), StringComparison.Ordinal);

    /// <summary>Reads JSON as written: a text that looks like a date stays a text.</summary>
    public static JObject Parse(string json)
    {
        using var reader = new JsonTextReader(new System.IO.StringReader(json)) { DateParseHandling = DateParseHandling.None };
        return JObject.Load(reader);
    }

    private static JToken? Canonical(JToken? t) => t switch
    {
        JObject o => new JObject(o.Properties().OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => new JProperty(p.Name, Canonical(p.Value)))),
        JArray a => new JArray(a.Select(Canonical)),
        JValue { Type: JTokenType.Float } v when v.Value<double>() == Math.Floor(v.Value<double>()) && Math.Abs(v.Value<double>()) < 1e15
            => new JValue((long)v.Value<double>()),
        _ => t?.DeepClone()
    };
}

/// <summary>One tool call a graph would make: what Apply would run.</summary>
public sealed class ProposedCall
{
    public string NodeId { get; set; } = "";
    public string NodeUid { get; set; } = "";
    public string Tool { get; set; } = "";
    public JObject Args { get; set; } = new JObject();
    public string Digest { get; set; } = "";
    public int Index { get; set; }
    public int Count { get; set; }
    public bool Reads { get; set; }
    public bool Creates { get; set; }
    /// <summary>What the call can do, by the tool catalog and its resolved arguments.</summary>
    public Tools.ToolEffects Effects { get; set; }
    public bool WritesFiles => (Effects & Tools.ToolEffects.WriteFile) != 0;
    public bool Deletes => (Effects & Tools.ToolEffects.Model) == Tools.ToolEffects.Delete;
    public List<long> ElementRefs { get; set; } = new List<long>();
}

/// <summary>
/// What a graph would do, computed without Revit: every tool call with its resolved arguments,
/// the values of the pure nodes, and anything that blocks Apply. Never a model change.
/// </summary>
public sealed class Proposal
{
    public long Generation { get; set; }
    public long ModelRevision { get; set; }
    public GraphRun Run { get; set; } = new GraphRun();
    public List<ProposedCall> Calls { get; } = new List<ProposedCall>();
    /// <summary>Why Apply cannot run as it stands (too many calls, a failing formula), or null.</summary>
    public string? Blocked { get; set; }
    public int ReadsFromCache { get; set; }
    public int ReadsPending { get; set; }
    /// <summary>Nodes that may write, but whose calls only Apply can tell: what feeds them comes
    /// from a read that waits for Apply, or from the elements another change touches.</summary>
    public List<string> Undecided { get; } = new List<string>();
    public double ElapsedMs { get; set; }

    public int Writes => Calls.Count(c => !c.Reads);

    public JObject Summary()
    {
        var o = new JObject
        {
            ["calls"] = Calls.Count,
            ["writes"] = Writes,
            ["creates"] = Calls.Count(c => c.Creates),
            ["byNode"] = new JObject(Calls.GroupBy(c => c.NodeId).Select(g => new JProperty(g.Key, g.Count())))
        };
        if (Calls.Any(c => c.WritesFiles)) o["writesFiles"] = Calls.Count(c => c.WritesFiles);
        if (ReadsPending > 0) o["readsOnApply"] = ReadsPending;
        if (Undecided.Count > 0) o["decidedOnApply"] = new JArray(Undecided);
        if (Blocked != null) o["blocked"] = Blocked;
        return o;
    }
}

/// <summary>
/// Results of reading tools, by node, arguments and model revision. Only reads are cached: a
/// cached write would prove nothing about the model. A different revision is a miss.
/// </summary>
public sealed class ReadCache
{
    private readonly Dictionary<string, JToken> _results = new Dictionary<string, JToken>();
    private readonly object _lock = new object();
    public const int MaxEntries = 500;

    private static string Key(string nodeUid, string digest, long revision) => nodeUid + "|" + digest + "|" + revision;

    public JToken? Get(string nodeUid, string digest, long revision)
    {
        lock (_lock) return _results.TryGetValue(Key(nodeUid, digest, revision), out var r) ? r.DeepClone() : null;
    }

    public void Put(string nodeUid, string digest, long revision, JToken result)
    {
        lock (_lock)
        {
            if (_results.Count >= MaxEntries) _results.Clear();
            _results[Key(nodeUid, digest, revision)] = result.DeepClone();
        }
    }

    public int Count { get { lock (_lock) return _results.Count; } }
}

/// <summary>
/// Live Preview: evaluates a graph snapshot to a <see cref="Proposal"/>. Tool nodes are not run;
/// their calls are recorded with resolved arguments. A creating call gives placeholder ids
/// (negative) so what is wired after it still resolves; reading calls use the read cache or
/// are marked to read on Apply. There is no way for a preview to change the model: no tool
/// runner is given to it.
/// </summary>
public static class LivePreview
{
    /// <summary>Placeholder ids for elements a call would create: -1, -2, ...</summary>
    public static bool IsPlaceholder(long id) => id < 0;

    private static readonly string[] CreatePrefixes = { "create_", "place_", "tag_", "duplicate_", "copy_", "load_family" };

    /// <summary>Whether a tool makes new elements (its outputs are new ids).</summary>
    public static bool Creates(string tool) => CreatePrefixes.Any(p => tool.StartsWith(p, StringComparison.Ordinal));

    /// <param name="existing">For a creating call: the ids of the elements a binding says it
    /// already made (they stand in for placeholders), or null.</param>
    /// <param name="read">Runs a call that only reads the model and changes nothing, or null to
    /// leave reads for Apply. Never given a call with any other effect.</param>
    public static Proposal Propose(FluxGraph graph, ISet<string>? muted = null, ReadCache? reads = null, long modelRevision = 0, long generation = 0,
        Func<ProposedCall, IReadOnlyList<long>?>? existing = null, Func<ProposedCall, ToolOutcome>? read = null)
    {
        var clock = Stopwatch.StartNew();
        var proposal = new Proposal { Generation = generation, ModelRevision = modelRevision };
        long next = 0;
        // Nodes whose outputs are not what Apply will give, and everything wired after them.
        var unsettled = new HashSet<string>();
        bool Unsettled(GraphNode node) => Upstream(graph, node.Id).Any(unsettled.Contains);
        GraphEvaluator? evaluator = null;
        evaluator = new GraphEvaluator((node, args) =>
        {
            var item = evaluator!.Current;
            var call = new ProposedCall
            {
                NodeId = node.Id, NodeUid = node.Uid ?? node.Id, Tool = node.Tool ?? "", Args = (JObject)args.DeepClone(),
                Digest = ArgsDigest.Of(args), Index = item?.Index ?? 0, Count = item?.Count ?? 1, Reads = node.Reads,
                Creates = !node.Reads && Creates(node.Tool ?? ""),
                Effects = Tools.EffectCatalog.Of(node.Tool, args),
            };
            if (item != null) call.ElementRefs.AddRange(item.ElementRefs);
            proposal.Calls.Add(call);
            var outcome = new ToolOutcome { Success = true };
            if (node.Reads)
            {
                var cached = reads?.Get(call.NodeUid, call.Digest, modelRevision);
                if (cached != null) { proposal.ReadsFromCache++; outcome.Result = cached; }
                else if (read != null && call.Effects == Tools.ToolEffects.Read && !Unsettled(node))
                {
                    var answer = read(call);
                    if (!answer.Success) return answer;
                    outcome.Result = answer.Result;
                    if (answer.Result != null) reads?.Put(call.NodeUid, call.Digest, modelRevision, answer.Result);
                    proposal.ReadsFromCache++;
                }
                else { proposal.ReadsPending++; unsettled.Add(node.Id); }
            }
            else if (call.Creates)
            {
                var bound = existing?.Invoke(call);
                if (bound is { Count: > 0 }) outcome.Added.AddRange(bound);
                else { outcome.Added.Add(--next); unsettled.Add(node.Id); }
            }
            else unsettled.Add(node.Id);
            return outcome;
        }) { Muted = muted ?? new HashSet<string>() };
        proposal.Run = evaluator.Run(graph);
        if (!proposal.Run.Success) proposal.Blocked = proposal.Run.Error;
        // A write after a placeholder is in the plan already; one that got no call is not.
        var called = new HashSet<string>(proposal.Calls.Select(c => c.NodeId));
        proposal.Undecided.AddRange(graph.Nodes
            .Where(n => n.Kind == NodeKind.Tool && !n.Reads && !evaluator.Muted.Contains(n.Id) && !called.Contains(n.Id) && Unsettled(n))
            .Select(n => n.Id));
        Describe(graph, proposal);
        proposal.ElapsedMs = clock.Elapsed.TotalMilliseconds;
        return proposal;
    }

    /// <summary>
    /// Node states for the canvas ({id: {status, message, preview:{port: text}}}), as a run's
    /// detail gives them. No element ids: a preview's ids are placeholders, nothing to select.
    /// </summary>
    public static Newtonsoft.Json.Linq.JObject NodeStates(FluxGraph graph, GraphRun run)
    {
        var nodes = new JObject();
        foreach (var pair in run.Nodes)
        {
            var o = new JObject { ["status"] = pair.Value.Status.ToString().ToLowerInvariant() };
            if (pair.Value.Message != null) o["message"] = pair.Value.Message;
            var source = graph.Node(pair.Key);
            if (pair.Value.Outputs.Count > 0 && source != null)
            {
                var preview = new JObject();
                foreach (var output in pair.Value.Outputs)
                {
                    var isIds = !(source.Kind == NodeKind.Tool && output.Key == "result") && GraphNode.OutputType(source.Kind, output.Key) == PortType.Ids;
                    preview[output.Key] = isIds && output.Value is JArray ids && ids.Any(t => t.Type == JTokenType.Integer && t.Value<long>() < 0)
                        ? $"{ids.Count} new on Apply"
                        : GraphEvaluator.Preview(output.Value, isIds);
                }
                o["preview"] = preview;
            }
            nodes[pair.Key] = o;
        }
        return nodes;
    }

    /// <summary>The nodes a node gets its values from, directly or through others.</summary>
    private static HashSet<string> Upstream(FluxGraph graph, string id)
    {
        var seen = new HashSet<string>();
        var open = new Stack<string>();
        open.Push(id);
        while (open.Count > 0)
        {
            var at = open.Pop();
            foreach (var w in graph.Wires) if (w.To == at && seen.Add(w.From)) open.Push(w.From);
        }
        return seen;
    }

    /// <summary>Node messages say what Apply would do, never what was done.</summary>
    private static void Describe(FluxGraph graph, Proposal proposal)
    {
        foreach (var group in proposal.Calls.GroupBy(c => c.NodeId))
        {
            if (!proposal.Run.Nodes.TryGetValue(group.Key, out var state) || state.Status == NodeStatus.Failed) continue;
            var n = group.Count();
            var first = group.First();
            state.Message = first.Reads
                ? (group.Any(c => proposal.ReadsFromCache > 0) && state.Outputs.TryGetValue("ids", out var ids) && ids is JArray { Count: > 0 } found
                    ? $"Reads: {found.Count} found (this model revision)" : "Reads the model on Apply")
                : first.Creates ? $"Would add: {n} call{(n == 1 ? "" : "s")}"
                : $"{(group.Any(c => c.WritesFiles) ? "Would write files" : group.All(c => c.Deletes) ? "Would delete" : "Would change")}: {n} call{(n == 1 ? "" : "s")}";
        }
    }
}

/// <summary>
/// Keeps Live Preview responsive: a burst of edits (a slider drag) computes the first and the
/// latest snapshot only, off the UI thread; a result for a snapshot that was superseded is
/// dropped; the last good proposal stays available, marked stale while a newer one computes.
/// </summary>
public sealed class LivePreviewScheduler
{
    private readonly Func<FluxGraph, long, Proposal> _compute;
    private readonly Action<Proposal> _deliver;
    private readonly Func<Action, Task> _start;
    private readonly object _lock = new object();
    private (FluxGraph graph, long generation)? _pending;
    private bool _busy;
    private long _generation;

    /// <param name="start">Runs work off the caller's thread; tests pass a synchronous runner.</param>
    public LivePreviewScheduler(Func<FluxGraph, long, Proposal> compute, Action<Proposal> deliver, Func<Action, Task>? start = null)
    {
        _compute = compute;
        _deliver = deliver;
        _start = start ?? (a => Task.Run(a));
    }

    public Proposal? Latest { get; private set; }
    public int Computed { get; private set; }
    public int Superseded { get; private set; }
    public int Requested { get; private set; }

    /// <summary>The proposal shown is older than the graph (a newer one is computing).</summary>
    public bool IsStale { get { lock (_lock) return Latest == null || Latest.Generation != _generation; } }

    /// <summary>Asks for a preview of this snapshot (the caller passes a copy it will not change).</summary>
    public void Request(FluxGraph snapshot)
    {
        lock (_lock)
        {
            Requested++;
            _pending = (snapshot, ++_generation);
            if (_busy) return;
            _busy = true;
        }
        StartNext();
    }

    /// <summary>Drops whatever is waiting (graph closed, Live off). A running one is discarded when it ends.</summary>
    public void Cancel()
    {
        lock (_lock)
        {
            _pending = null;
            _generation++;
        }
    }

    private void StartNext()
    {
        (FluxGraph graph, long generation) work;
        lock (_lock)
        {
            if (_pending == null) { _busy = false; return; }
            work = _pending.Value;
            _pending = null;
        }
        _start(() =>
        {
            Proposal? result = null;
            try { result = _compute(work.graph, work.generation); }
            catch (Exception ex) { result = new Proposal { Generation = work.generation, Blocked = "Preview failed: " + ex.Message }; }
            var deliver = false;
            lock (_lock)
            {
                Computed++;
                if (work.generation == _generation) { Latest = result; deliver = true; }
                else Superseded++;
            }
            if (deliver) _deliver(result!);
            StartNext();
        });
    }
}
