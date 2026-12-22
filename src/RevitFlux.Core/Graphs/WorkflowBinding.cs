using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Security;

namespace RevitFlux.Core.Graphs;

/// <summary>What one element of an output looked like right after the workflow applied it.</summary>
public sealed class BoundElement
{
    [JsonProperty("uniqueId")] public string UniqueId { get; set; } = "";
    /// <summary>Field name -> value the workflow last applied (the common base of the three-way compare).</summary>
    [JsonProperty("fields")] public Dictionary<string, JToken> Fields { get; set; } = new Dictionary<string, JToken>(StringComparer.Ordinal);
}

/// <summary>
/// One output of a workflow in one model: what a tool node's call made or changed. Identified by
/// the node's stable uid and the elements the call was about (or, for calls about no element,
/// its arguments, then its position), never by a name.
/// </summary>
public sealed class OutputRecord
{
    [JsonProperty("node")] public string NodeUid { get; set; } = "";
    [JsonProperty("tool")] public string Tool { get; set; } = "";
    /// <summary>The elements the call was about ("" when none), e.g. the host a tag is for.</summary>
    [JsonProperty("refs", NullValueHandling = NullValueHandling.Ignore)] public string? Refs { get; set; }
    [JsonProperty("digest")] public string Digest { get; set; } = "";
    [JsonProperty("index")] public int Index { get; set; }
    [JsonProperty("creates")] public bool Creates { get; set; }
    [JsonProperty("elements")] public List<BoundElement> Elements { get; set; } = new List<BoundElement>();
    /// <summary>Fields the architect kept by hand: field -> the proposed value they declined.
    /// Asked again only when the graph proposes something else.</summary>
    [JsonProperty("kept", NullValueHandling = NullValueHandling.Ignore)] public Dictionary<string, JToken>? Kept { get; set; }
    /// <summary>Fields the architect made a rule for this output: always this value, whatever the graph says.</summary>
    [JsonProperty("rules", NullValueHandling = NullValueHandling.Ignore)] public Dictionary<string, JToken>? Rules { get; set; }

    [JsonIgnore] public string Key => NodeUid + "|" + (string.IsNullOrEmpty(Refs) ? "#" + Index : "r:" + Refs);
}

/// <summary>What a workflow made in one model.</summary>
public sealed class ModelBinding
{
    /// <summary>Goes up by one with every apply: the binding's own version.</summary>
    [JsonProperty("version")] public int Version { get; set; }
    [JsonProperty("appliedUtc", NullValueHandling = NullValueHandling.Ignore)] public DateTime? AppliedUtc { get; set; }
    [JsonProperty("outputs")] public List<OutputRecord> Outputs { get; set; } = new List<OutputRecord>();
    /// <summary>Outputs the architect took out of the workflow: never touched or made again.</summary>
    [JsonProperty("detached")] public List<string> Detached { get; set; } = new List<string>();
}

/// <summary>
/// The bindings of one workflow, by model identity key. Stored apart from the graph
/// (graphs/bindings/&lt;workflowId&gt;.binding.json), so renaming, copying or sharing a graph
/// never carries or loses what it made in a model.
/// </summary>
public sealed class WorkflowBinding
{
    public const int Format = 1;
    [JsonProperty("format")] public int FileFormat { get; set; } = Format;
    [JsonProperty("workflowId")] public string WorkflowId { get; set; } = "";
    [JsonProperty("models")] public Dictionary<string, ModelBinding> Models { get; set; } = new Dictionary<string, ModelBinding>(StringComparer.Ordinal);

    /// <param name="token">The open document's token: what was made before the first save moves to
    /// the saved model's key, so the next apply does not make it all again.</param>
    public ModelBinding For(string modelKey, string? token = null)
    {
        if (Models.TryGetValue(modelKey, out var m)) return m;
        var before = Models.Keys.FirstOrDefault(k => ModelKey.IsBeforeSave(k, token));
        if (before != null)
        {
            m = Models[before];
            Models.Remove(before);
        }
        // A closed unsaved model never comes back: its record only takes space.
        var old = DateTime.UtcNow.AddDays(-30);
        foreach (var k in Models.Where(x => ModelKey.IsUnsaved(x.Key) && x.Value.AppliedUtc < old).Select(x => x.Key).ToList()) Models.Remove(k);
        return Models[modelKey] = m ?? new ModelBinding();
    }
}

public sealed class BindingStore
{
    public BindingStore(string? folder = null) => Folder = folder ?? Path.Combine(CortexSettings.HomeFolder, "graphs", "bindings");

    public string Folder { get; }

    public string PathFor(string workflowId) => Path.Combine(Folder, GraphStore.Clean(workflowId) + ".binding.json");

    public WorkflowBinding Load(string workflowId)
    {
        var binding = Storage.AtomicFile.Read<WorkflowBinding>(PathFor(workflowId)) ?? new WorkflowBinding();
        binding.WorkflowId = workflowId;
        return binding;
    }

    public void Save(WorkflowBinding binding)
    {
        Directory.CreateDirectory(Folder);
        Storage.AtomicFile.Write(PathFor(binding.WorkflowId), binding);
    }
}

[JsonConverter(typeof(StringEnumConverter), true)]
public enum OutputAction
{
    /// <summary>New: no record yet. Apply makes it.</summary>
    Create,
    /// <summary>Some fields change; the element stays the same element.</summary>
    Update,
    /// <summary>Nothing to write.</summary>
    Unchanged,
    /// <summary>The fields cannot be changed in place (the call makes a different number of
    /// elements, or its fields cannot be predicted): Apply replaces this output only.</summary>
    Recreate,
    /// <summary>Its elements were deleted by hand: not made again unless the architect says so.</summary>
    Missing,
    /// <summary>The graph no longer proposes it: Apply deletes what it made.</summary>
    Remove,
    /// <summary>Detached by the architect: left alone.</summary>
    Detached
}

[JsonConverter(typeof(StringEnumConverter), true)]
public enum FieldOutcome { Write, KeepManual, Converged, Conflict, Ruled }

[JsonConverter(typeof(StringEnumConverter), true)]
public enum ConflictChoice { KeepMine, AdoptAsRule, ApplyProposed, Detach }

public sealed class FieldChange
{
    public int Element { get; set; }
    public string Field { get; set; } = "";
    public JToken? Base { get; set; }
    public JToken? Mine { get; set; }
    public JToken? Proposed { get; set; }
    public FieldOutcome Outcome { get; set; }
    public ConflictChoice? Choice { get; set; }

    /// <summary>What Apply writes to this field, or null for nothing.</summary>
    public JToken? Writes => Outcome switch
    {
        FieldOutcome.Write => Proposed,
        FieldOutcome.Ruled => Proposed,
        FieldOutcome.Conflict when Choice == ConflictChoice.ApplyProposed => Proposed,
        _ => null
    };
}

public sealed class PlannedOutput
{
    public string Key { get; set; } = "";
    public OutputAction Action { get; set; }
    public ProposedCall? Call { get; set; }
    public OutputRecord? Record { get; set; }
    public List<FieldChange> Fields { get; } = new List<FieldChange>();
    /// <summary>Recreate/Remove of an output edited by hand: deleting it would lose those edits.</summary>
    public bool HasManualEdits { get; set; }
    /// <summary>Apply deletes the elements of the record first. Only ever what the workflow made:
    /// an element it merely changed belongs to the model.</summary>
    public bool DeletesOld => Record?.Creates == true && Action is OutputAction.Remove or OutputAction.Recreate or OutputAction.Missing;
    /// <summary>Set by <see cref="ReconcilePlan.Resolve"/> for a whole-output conflict.</summary>
    public ConflictChoice? Choice { get; set; }

    public IEnumerable<FieldChange> Conflicts => Fields.Where(f => f.Outcome == FieldOutcome.Conflict);
    public bool Unresolved => Conflicts.Any(f => f.Choice == null)
                              || (HasManualEdits && Action is OutputAction.Recreate or OutputAction.Remove && Choice == null);

    /// <summary>Whether Apply writes anything for this output.</summary>
    public bool Writes => Choice == ConflictChoice.Detach || Choice == ConflictChoice.KeepMine ? false : Action switch
    {
        OutputAction.Create or OutputAction.Recreate or OutputAction.Remove => true,
        OutputAction.Missing => Choice == ConflictChoice.ApplyProposed,
        OutputAction.Update => Fields.Any(f => f.Writes != null),
        _ => false
    };
}

/// <summary>Field values Revit reported for an output's elements; null entries = element gone.</summary>
public sealed class Reading
{
    public List<Dictionary<string, JToken>?> Elements { get; } = new List<Dictionary<string, JToken>?>();
}

/// <summary>What Apply would do to the model for one workflow, after the three-way compare.</summary>
public sealed class ReconcilePlan
{
    public string ModelKey { get; set; } = "";
    public int BindingVersion { get; set; }
    public List<PlannedOutput> Outputs { get; } = new List<PlannedOutput>();
    /// <summary>Nodes that may write, but only Apply can tell what (see <see cref="Proposal.Undecided"/>).</summary>
    public List<string> Undecided { get; } = new List<string>();

    /// <summary>Turns a stored value into one to read (Revit keeps lengths in feet); null = as stored.</summary>
    public Func<PlannedOutput, FieldChange, JToken?, JToken?>? Display { get; set; }

    public int Writes => Outputs.Count(o => o.Writes);
    public IEnumerable<PlannedOutput> Unresolved => Outputs.Where(o => o.Unresolved);

    /// <summary>
    /// Answers a conflict. field null answers every conflict of the output and a whole-output
    /// question (Recreate/Remove of hand-edited elements, Missing elements). Returns false when
    /// there is no such output or field.
    /// </summary>
    public bool Resolve(string key, string? field, ConflictChoice choice, int element = -1)
    {
        var output = Outputs.FirstOrDefault(o => o.Key == key);
        if (output == null) return false;
        if (field == null || choice == ConflictChoice.Detach)
        {
            output.Choice = choice;
            foreach (var f in output.Conflicts) f.Choice = choice;
            return true;
        }
        var hits = output.Fields.Where(f => f.Field == field && f.Outcome == FieldOutcome.Conflict && (element < 0 || f.Element == element)).ToList();
        foreach (var f in hits) f.Choice = choice;
        return hits.Count > 0;
    }

    private JToken? Shown(PlannedOutput output, FieldChange field, JToken? value) =>
        Display == null ? value : Display(output, field, value);

    public JObject Summary(int take = 20)
    {
        // First-time outputs by what their call does: a delete or a change is not a "create".
        int First(Func<Tools.ToolEffects, bool> model) =>
            Outputs.Count(x => (x.Action == OutputAction.Create || (x.Action == OutputAction.Recreate && !x.DeletesOld)) && x.Call != null && model(x.Call.Effects & Tools.ToolEffects.Model));
        var o = new JObject
        {
            ["writes"] = Writes,
            ["create"] = First(e => (e & Tools.ToolEffects.Create) != 0),
            ["update"] = Outputs.Count(x => x.Action == OutputAction.Update && x.Writes),
            ["unchanged"] = Outputs.Count(x => x.Action == OutputAction.Unchanged || (x.Action == OutputAction.Update && !x.Writes)),
            ["recreate"] = Outputs.Count(x => x.Action == OutputAction.Recreate && x.DeletesOld),
            ["remove"] = Outputs.Count(x => x.Action == OutputAction.Remove),
            ["missing"] = Outputs.Count(x => x.Action == OutputAction.Missing),
            ["keptByHand"] = Outputs.Sum(x => x.Fields.Count(f => f.Outcome == FieldOutcome.KeepManual))
        };
        var changes = First(e => e == Tools.ToolEffects.Modify);
        if (changes > 0) o["change"] = changes;
        var deletes = First(e => (e & Tools.ToolEffects.Delete) != 0 && (e & Tools.ToolEffects.Create) == 0);
        if (deletes > 0) o["delete"] = deletes;
        var files = Outputs.Count(x => x.Writes && x.Call?.WritesFiles == true);
        if (files > 0) o["writesFiles"] = files;
        if (Undecided.Count > 0) o["decidedOnApply"] = new JArray(Undecided);
        var unresolved = Unresolved.ToList();
        if (unresolved.Count > 0)
        {
            var list = new JArray();
            foreach (var u in unresolved.Take(take))
            {
                var item = new JObject { ["key"] = u.Key, ["action"] = u.Action.ToString().ToLowerInvariant() };
                var fields = u.Conflicts.Where(f => f.Choice == null).Select(f => new JObject
                {
                    ["field"] = f.Field, ["base"] = Shown(u, f, f.Base), ["mine"] = Shown(u, f, f.Mine), ["proposed"] = Shown(u, f, f.Proposed)
                }).ToList();
                if (fields.Count > 0) item["fields"] = new JArray(fields);
                else if (u.HasManualEdits) item["why"] = "edited by hand; " + (u.Action == OutputAction.Remove ? "removing it loses" : u.DeletesOld ? "replacing it loses" : "changing it again may lose") + " the edits";
                list.Add(item);
            }
            o["conflicts"] = list;
            if (unresolved.Count > take) o["conflictsOmitted"] = unresolved.Count - take;
            o["choices"] = "keepMine | adoptAsRule | applyProposed | detach";
        }
        return o;
    }
}

/// <summary>
/// The three-way compare between what the workflow last applied (base), what the model holds
/// now (mine) and what the graph proposes now (proposed). A field changed only by hand stays;
/// a field changed only by the graph is written; a field both changed differently is a conflict
/// the architect answers. Nothing is matched by name.
/// </summary>
public static class Reconciler
{
    public delegate Reading? ReadMine(OutputRecord record);

    /// <summary>The fields a proposed call would give each element it makes or changes, or null
    /// when they cannot be predicted (Apply then replaces the output).</summary>
    public delegate List<Dictionary<string, JToken>>? Predict(ProposedCall call, OutputRecord? record);

    /// <param name="leaveAlone">Uids of nodes switched off: what they made before is neither
    /// compared nor removed.</param>
    public static ReconcilePlan Plan(Proposal proposal, ModelBinding binding, string modelKey, ReadMine readMine, Predict predict,
        ISet<string>? leaveAlone = null)
    {
        var plan = new ReconcilePlan { ModelKey = modelKey, BindingVersion = binding.Version };
        plan.Undecided.AddRange(proposal.Undecided);
        var calls = proposal.Calls.Where(c => !c.Reads).ToList();
        var matches = Match(calls, binding.Outputs);
        var detached = new HashSet<string>(binding.Detached, StringComparer.Ordinal);

        foreach (var call in calls)
        {
            matches.TryGetValue(call, out var record);
            var key = record?.Key ?? KeyOf(call);
            var output = new PlannedOutput { Key = key, Call = call, Record = record };
            plan.Outputs.Add(output);
            if (detached.Contains(key)) { output.Action = OutputAction.Detached; continue; }
            if (record == null) { output.Action = OutputAction.Create; continue; }

            var mine = readMine(record);
            if (mine == null || mine.Elements.Count == 0 || mine.Elements.All(e => e == null))
            {
                output.Action = OutputAction.Missing;
                continue;
            }
            var edited = Edited(record, mine);
            List<Dictionary<string, JToken>>? proposed;
            if (call.Digest == record.Digest) proposed = record.Elements.Select(e => e.Fields).ToList();
            else proposed = predict(call, record);
            if (proposed == null || proposed.Count != record.Elements.Count || mine.Elements.Any(e => e == null))
            {
                output.Action = OutputAction.Recreate;
                output.HasManualEdits = edited;
                continue;
            }
            Compare(output, record, mine, proposed);
            output.Action = output.Fields.Count == 0 ? OutputAction.Unchanged : OutputAction.Update;
        }

        var used = new HashSet<OutputRecord>(matches.Values);
        foreach (var record in binding.Outputs.Where(r => !used.Contains(r)))
        {
            if (detached.Contains(record.Key)) continue;
            if (leaveAlone != null && leaveAlone.Contains(record.NodeUid))
            {
                plan.Outputs.Add(new PlannedOutput { Key = record.Key, Record = record, Action = OutputAction.Unchanged });
                continue;
            }
            // Elements it only changed (a wall the find step no longer finds) are not its to delete.
            if (!record.Creates) continue;
            var mine = readMine(record);
            if (mine == null || mine.Elements.All(e => e == null)) continue; // already gone: nothing to remove
            plan.Outputs.Add(new PlannedOutput
            {
                Key = record.Key, Record = record, Action = OutputAction.Remove,
                HasManualEdits = Edited(record, mine)
            });
        }
        return plan;
    }

    /// <summary>
    /// The proposal with outputs the binding already holds standing in for placeholders, so what
    /// is wired after a kept output sees its real elements (and keeps matching its own records).
    /// A chain of creating nodes settles one link per pass.
    /// </summary>
    /// <param name="read">Runs a call that only reads: with <paramref name="reads"/>, once per call.</param>
    public static Proposal ProposeBound(FluxGraph graph, ModelBinding binding, Func<OutputRecord, IReadOnlyList<long>?> idsOf,
        ISet<string>? muted = null, ReadCache? reads = null, long modelRevision = 0, Func<ProposedCall, ToolOutcome>? read = null)
    {
        var known = new Dictionary<string, IReadOnlyList<long>>(StringComparer.Ordinal);
        Proposal proposal = null!;
        for (var pass = 0; pass < 8; pass++)
        {
            proposal = LivePreview.Propose(graph, muted, reads, modelRevision,
                existing: c => known.TryGetValue(c.NodeUid + "#" + c.Index, out var ids) ? ids : null, read: read);
            var next = new Dictionary<string, IReadOnlyList<long>>(StringComparer.Ordinal);
            foreach (var pair in Match(proposal.Calls.Where(c => !c.Reads && c.Creates).ToList(), binding.Outputs))
                if (idsOf(pair.Value) is { Count: > 0 } ids) next[pair.Key.NodeUid + "#" + pair.Key.Index] = ids;
            var settled = next.Count == known.Count && next.All(p => known.TryGetValue(p.Key, out var k) && k.SequenceEqual(p.Value));
            known = next;
            if (settled) break;
        }
        return proposal;
    }

    /// <summary>A record's key for a call that has none yet.</summary>
    public static string KeyOf(ProposedCall call)
    {
        var refs = Refs(call);
        return call.NodeUid + "|" + (string.IsNullOrEmpty(refs) ? "#" + call.Index : "r:" + refs);
    }

    public static string Refs(ProposedCall call) => string.Join(",", call.ElementRefs.OrderBy(x => x));

    /// <summary>
    /// Pairs proposed calls with records of the same node: by the elements they are about; else
    /// by identical arguments (so re-ordered items keep their outputs); else by position.
    /// </summary>
    public static Dictionary<ProposedCall, OutputRecord> Match(IReadOnlyList<ProposedCall> calls, IReadOnlyList<OutputRecord> records)
    {
        var result = new Dictionary<ProposedCall, OutputRecord>();
        var free = new List<OutputRecord>(records);
        void Pass(Func<ProposedCall, OutputRecord, bool> same)
        {
            foreach (var call in calls)
            {
                if (result.ContainsKey(call)) continue;
                var hit = free.FirstOrDefault(r => r.NodeUid == call.NodeUid && same(call, r));
                if (hit == null) continue;
                result[call] = hit;
                free.Remove(hit);
            }
        }
        Pass((c, r) => !string.IsNullOrEmpty(r.Refs) && Refs(c) == r.Refs);
        Pass((c, r) => string.IsNullOrEmpty(r.Refs) && Refs(c).Length == 0 && c.Digest == r.Digest);
        Pass((c, r) => string.IsNullOrEmpty(r.Refs) && Refs(c).Length == 0 && c.Index == r.Index);
        return result;
    }

    private static bool Edited(OutputRecord record, Reading mine)
    {
        for (var i = 0; i < record.Elements.Count && i < mine.Elements.Count; i++)
        {
            var now = mine.Elements[i];
            if (now == null) return true;
            foreach (var pair in record.Elements[i].Fields)
                if (now.TryGetValue(pair.Key, out var v) && !Same(v, pair.Value)) return true;
        }
        return mine.Elements.Count != record.Elements.Count;
    }

    private static void Compare(PlannedOutput output, OutputRecord record, Reading mine, List<Dictionary<string, JToken>> proposed)
    {
        for (var i = 0; i < record.Elements.Count; i++)
        {
            var baseFields = record.Elements[i].Fields;
            var now = mine.Elements[i]!;
            var next = proposed[i];
            foreach (var field in baseFields.Keys.Union(next.Keys).OrderBy(f => f, StringComparer.Ordinal))
            {
                baseFields.TryGetValue(field, out var b);
                // A field Revit no longer reports cannot be compared: leave it alone.
                if (!now.TryGetValue(field, out var m)) continue;
                next.TryGetValue(field, out var p);
                if (record.Rules != null && record.Rules.TryGetValue(field, out var rule)) p = rule;
                if (p == null) continue;
                var mineChanged = !Same(m, b);
                var graphChanged = !Same(p, b);
                FieldOutcome? outcome = null;
                if (record.Rules != null && record.Rules.ContainsKey(field)) outcome = Same(m, p) ? null : mineChanged ? FieldOutcome.Conflict : FieldOutcome.Ruled;
                else if (!mineChanged && graphChanged) outcome = FieldOutcome.Write;
                else if (mineChanged && !graphChanged) outcome = FieldOutcome.KeepManual;
                else if (mineChanged && graphChanged)
                {
                    if (Same(m, p)) outcome = FieldOutcome.Converged;
                    // Declined before for this very proposal: still the architect's value.
                    else if (record.Kept != null && record.Kept.TryGetValue(field, out var declined) && Same(declined, p)) outcome = FieldOutcome.KeepManual;
                    else outcome = FieldOutcome.Conflict;
                }
                if (outcome == null) continue;
                output.Fields.Add(new FieldChange { Element = i, Field = field, Base = b, Mine = m, Proposed = p, Outcome = outcome.Value });
            }
        }
    }

    /// <summary>
    /// Records what Apply did. made: for each output that was created or recreated, the
    /// UniqueIds and fields of its elements as read after the apply. Updated outputs take the
    /// written fields into their base; answers are remembered (kept, rules, detached).
    /// </summary>
    public static void Commit(ModelBinding binding, ReconcilePlan plan, IReadOnlyDictionary<string, List<BoundElement>> made, DateTime? now = null)
    {
        var next = new List<OutputRecord>();
        var detached = new HashSet<string>(binding.Detached, StringComparer.Ordinal);
        foreach (var output in plan.Outputs)
        {
            if (output.Choice == ConflictChoice.Detach || output.Action == OutputAction.Detached)
            {
                detached.Add(output.Key);
                continue;
            }
            var call = output.Call;
            var record = output.Record;
            switch (output.Action)
            {
                case OutputAction.Remove when output.Choice == ConflictChoice.KeepMine:
                    next.Add(record!);
                    continue;
                case OutputAction.Remove:
                    continue;
                case OutputAction.Missing when output.Choice != ConflictChoice.ApplyProposed:
                    next.Add(record!);
                    continue;
                case OutputAction.Recreate when output.HasManualEdits && output.Choice == ConflictChoice.KeepMine:
                    next.Add(record!);
                    continue;
            }
            if (made.TryGetValue(output.Key, out var elements))
            {
                next.Add(new OutputRecord
                {
                    NodeUid = call!.NodeUid, Tool = call.Tool, Refs = NullIfEmpty(Refs(call)), Digest = call.Digest,
                    Index = call.Index, Creates = call.Creates, Elements = elements,
                    Rules = record?.Rules
                });
                continue;
            }
            if (record == null) continue; // a Create that made nothing (failed or skipped)
            record.Digest = call?.Digest ?? record.Digest;
            record.Index = call?.Index ?? record.Index;
            foreach (var f in output.Fields)
            {
                var fields = record.Elements[f.Element].Fields;
                switch (f.Outcome == FieldOutcome.Conflict ? f.Choice : null)
                {
                    case ConflictChoice.KeepMine:
                        (record.Kept ??= new Dictionary<string, JToken>(StringComparer.Ordinal))[f.Field] = f.Proposed!.DeepClone();
                        continue;
                    case ConflictChoice.AdoptAsRule:
                        (record.Rules ??= new Dictionary<string, JToken>(StringComparer.Ordinal))[f.Field] = f.Mine!.DeepClone();
                        fields[f.Field] = f.Mine!.DeepClone();
                        continue;
                }
                if (f.Writes != null || f.Outcome == FieldOutcome.Converged) fields[f.Field] = f.Proposed!.DeepClone();
                // A hand edit stays the architect's: the base keeps the workflow's own value, so
                // the field is still seen as edited by hand on the next run.
            }
            next.Add(record);
        }
        binding.Outputs = next;
        binding.Detached = detached.OrderBy(k => k, StringComparer.Ordinal).ToList();
        binding.Version++;
        binding.AppliedUtc = now ?? DateTime.UtcNow;
    }

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;

    /// <summary>Equal values; numbers within 1e-6 relative (Revit rounds what it stores).</summary>
    public static bool Same(JToken? a, JToken? b)
    {
        if (a == null || a.Type == JTokenType.Null) return b == null || b.Type == JTokenType.Null;
        if (b == null || b.Type == JTokenType.Null) return false;
        if (a.Type is JTokenType.Float or JTokenType.Integer && b.Type is JTokenType.Float or JTokenType.Integer)
        {
            var x = a.Value<double>();
            var y = b.Value<double>();
            return Math.Abs(x - y) <= 1e-6 * Math.Max(1, Math.Max(Math.Abs(x), Math.Abs(y)));
        }
        if (a is JArray aa && b is JArray bb) return aa.Count == bb.Count && aa.Zip(bb, Same).All(s => s);
        if (a is JObject ao && b is JObject bo)
            return ao.Count == bo.Count && ao.Properties().All(p => Same(p.Value, bo[p.Name]));
        return JToken.DeepEquals(a, b);
    }
}
