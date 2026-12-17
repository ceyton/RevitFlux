using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Core.Memory;

/// <summary>What the brief is made from, read on Revit's thread (or built by a test).</summary>
public sealed class BriefInputs
{
    public string Title { get; set; } = "";
    public IdentityResolution Identity { get; set; } = new IdentityResolution();
    public string? ViewName { get; set; }
    public string? ViewType { get; set; }
    public int? Scale { get; set; }
    public string? Level { get; set; }
    public string? Phase { get; set; }
    public int Selected { get; set; }
    public string? Units { get; set; }
    public List<BriefLink> Links { get; set; } = new List<BriefLink>();
    public int Warnings { get; set; }
    public List<(string Text, int Count)> WarningGroups { get; set; } = new List<(string, int)>();
    public ProjectMemoryData Memory { get; set; } = new ProjectMemoryData();
    public List<RunChanges> Runs { get; set; } = new List<RunChanges>();
    public int UnresolvedWrites { get; set; }
    public List<string> Workflows { get; set; } = new List<string>();
    /// <summary>UniqueId → element id in this session (null when gone), for click-to-locate.</summary>
    public Func<string, long?> IdOf { get; set; } = _ => null;
    /// <summary>The model revision now: a later write with ifRevision runs only while it is unchanged.</summary>
    public long? Revision { get; set; }
    /// <summary>Model index status when one is built (coverage of the evidence below).</summary>
    public JObject? Index { get; set; }
    /// <summary>Run id → outputs a changed input affects, each with its evidence path.</summary>
    public Dictionary<string, List<JObject>> Affected { get; set; } = new Dictionary<string, List<JObject>>();
    /// <summary>What the brief could not read (coverage), said plainly.</summary>
    public List<string> NotRead { get; set; } = new List<string>();
}

public sealed class BriefLink
{
    public string Name { get; set; } = "";
    public string UniqueId { get; set; } = "";
    public bool Loaded { get; set; }
    public string Placement { get; set; } = "";
}

/// <summary>
/// The first reply on a model: where the architect is, what RevitFlux remembers, and what
/// changed since the last verified work, with element ids to select. Small by design (about
/// 4 KiB): lists are cut and the reply says how many were left out; nothing is cut silently.
/// </summary>
public static class ProjectBrief
{
    public const int MaxBytes = 4096;
    public const int MaxIdsPerList = 8;

    public static JObject Build(BriefInputs b, int maxBytes = MaxBytes)
    {
        // Lists are built long, then cut step by step until the reply fits.
        for (var keep = 6; keep >= 0; keep--)
        {
            var o = Compose(b, keep);
            if (Size(o) <= maxBytes || keep == 0) return o;
        }
        throw new InvalidOperationException("unreachable");
    }

    public static int Size(JToken t) => System.Text.Encoding.UTF8.GetByteCount(t.ToString(Formatting.None));

    private static JObject Compose(BriefInputs b, int keep)
    {
        var o = new JObject { ["model"] = b.Title };
        if (b.Revision != null) o["revision"] = b.Revision;
        var id = b.Identity;
        if (id.IsSession) o["memory"] = "until this model closes (not saved)";
        if (id.Note != null) o["identity"] = id.Note;

        var here = new JObject();
        if (b.ViewName != null) here["view"] = b.ViewName + (b.ViewType != null ? $" ({b.ViewType}{(b.Scale is > 0 ? ", 1:" + b.Scale : "")})" : "");
        if (b.Level != null) here["level"] = b.Level;
        if (b.Phase != null) here["phase"] = b.Phase;
        if (b.Selected > 0) here["selected"] = b.Selected;
        if (b.Units != null) here["units"] = b.Units;
        o["here"] = here;

        if (b.Links.Count > 0)
        {
            var links = new JObject { ["count"] = b.Links.Count };
            var unloaded = b.Links.Where(l => !l.Loaded).Select(l => l.Name).ToList();
            if (unloaded.Count > 0) links["notLoaded"] = Cut(unloaded, keep, out var more) is var u && more > 0 ? Append(u, more) : new JArray(unloaded);
            var moved = b.Links.Where(l => b.Memory.Links.TryGetValue(l.UniqueId, out var then) && then != l.Placement).ToList();
            if (moved.Count > 0) links["movedSinceLastLook"] = new JArray(moved.Take(Math.Max(1, keep)).Select(l => l.Name));
            o["links"] = links;
        }
        if (b.Warnings > 0)
        {
            var w = new JObject { ["count"] = b.Warnings };
            var groups = b.WarningGroups.OrderByDescending(g => g.Count).ToList();
            if (keep > 0) w["most"] = new JArray(groups.Take(Math.Min(3, keep)).Select(g => $"{g.Count}× {Short(g.Text, 90)}"));
            o["warnings"] = w;
        }

        // Memory: pinned and approved rules first, then other active rules; suggestions last.
        var mem = b.Memory;
        var active = mem.Decisions.Where(d => d.Status == DecisionStatus.Active)
            .OrderByDescending(d => d.Pinned).ThenByDescending(d => d.Approved).ThenBy(d => d.IsSuggestion).ThenByDescending(d => d.At).ToList();
        if (active.Count > 0)
        {
            var shown = active.Take(keep).ToList();
            var dec = new JObject { ["rules"] = new JArray(shown.Select(d => DecisionActions.Describe(d))) };
            if (active.Count > shown.Count) dec["omitted"] = active.Count - shown.Count;
            var conflicts = DecisionBook.Conflicts(mem.Decisions).Count;
            if (conflicts > 0) dec["conflicts"] = conflicts;
            o["decisions"] = dec;
        }
        if (mem.Notes.Count > 0)
        {
            var notes = mem.Notes.OrderByDescending(n => n.At).ToList();
            var shown = notes.Take(Math.Min(3, keep)).ToList();
            var n = new JObject { ["count"] = notes.Count };
            if (shown.Count > 0) n["latest"] = new JArray(shown.Select(x => Short(x.Text, 160)));
            o["notes"] = n;
        }
        if (mem.Audits.Count > 0)
        {
            var last = mem.Audits[mem.Audits.Count - 1];
            o["lastAudit"] = $"{last.Standard}: {last.Score} on {last.At:yyyy-MM-dd}";
        }

        // What changed since the last verified work, newest first.
        if (b.Runs.Count > 0)
        {
            var runs = new JArray();
            foreach (var r in b.Runs.OrderByDescending(x => x.Run.At).Take(Math.Max(1, keep)))
            {
                var item = new JObject { ["task"] = r.Run.Summary, ["verified"] = r.Run.At.ToString("yyyy-MM-dd HH:mm") };
                if (r.Unchanged) item["state"] = "unchanged";
                else
                {
                    item["state"] = r.OutOfDate ? "out of date" : "edited by hand";
                    AddIds(item, "inputsChanged", r.ChangedInputs, b.IdOf, keep);
                    AddIds(item, "inputsGone", r.MissingInputs, b.IdOf, keep, gone: true);
                    AddIds(item, "editedByHand", r.EditedOutputs, b.IdOf, keep);
                    AddIds(item, "outputsGone", r.MissingOutputs, b.IdOf, keep, gone: true);
                    if (b.Affected.TryGetValue(r.Run.Id, out var affected) && affected.Count > 0)
                    {
                        var take = Math.Max(1, Math.Min(MaxIdsPerList, keep));
                        var a = new JObject { ["count"] = affected.Count, ["items"] = new JArray(affected.Take(take)) };
                        if (affected.Count > take) a["omitted"] = affected.Count - take;
                        item["dependentWork"] = a;
                    }
                    if (r.NotChecked > 0) item["notChecked"] = r.NotChecked;
                    if (r.EditedOutputs.Count > 0) item["keep"] = "edited outputs are kept: an update leaves them as they are";
                }
                runs.Add(item);
            }
            if (b.Runs.Count > runs.Count) o["runsOmitted"] = b.Runs.Count - runs.Count;
            o["sinceLastRun"] = runs;
        }
        if (b.Index != null) o["index"] = b.Index;
        if (b.UnresolvedWrites > 0) o["unresolvedWrites"] = b.UnresolvedWrites;
        if (b.Workflows.Count > 0)
            o["workflows"] = Cut(b.Workflows, keep, out var moreFlows) is var wf && moreFlows > 0 ? Append(wf, moreFlows) : new JArray(b.Workflows);
        if (b.NotRead.Count > 0) o["notRead"] = new JArray(b.NotRead);
        var next = Next(b, active);
        if (next.Count > 0) o["next"] = new JArray(next.Take(Math.Max(1, Math.Min(4, keep + 1))));
        return o;
    }

    /// <summary>
    /// The verified run's outputs that a changed input affects, each with the shortest evidence
    /// path from the index ("Tag [4001] tags Doors [3003]"). Outputs not reached are not listed:
    /// only dependent work is flagged.
    /// </summary>
    public static List<JObject> DependentWork(Index.ModelIndex index, RunChanges changes, out bool complete)
    {
        complete = true;
        var list = new List<JObject>();
        var seeds = changes.ChangedInputs.Concat(changes.MissingInputs)
            .Select(uid => index.IdOf(uid)).Where(id => id != null).Select(id => id!.Value).ToList();
        var goneInputs = changes.MissingInputs.Count;
        if (seeds.Count == 0 && goneInputs == 0) return list;
        if (seeds.Count == 0) { complete = false; return list; }
        var reached = Index.IndexQueries.Impact(index, seeds, out complete);
        foreach (var uid in changes.Run.Outputs.Keys)
        {
            if (index.IdOf(uid) is not { } outId || !reached.TryGetValue(outId, out var path) || path.Steps.Count == 0) continue;
            var o = path.ToJson(index);
            o.AddFirst(new JProperty("id", outId));
            list.Add(o);
        }
        return list.OrderByDescending(o => o["evidence"]!.ToString() == "verified").ThenBy(o => ((JArray)o["path"]!).Count).ToList();
    }

    private static List<string> Next(BriefInputs b, List<Decision> active)
    {
        var next = new List<string>();
        if (b.UnresolvedWrites > 0) next.Add("Settle the writes whose outcome is unknown (write_outcomes) before changing anything.");
        if (b.Identity.Status == IdentityStatus.Copy) next.Add("Ask whether this copy should use the original's notes and rules (project_notes adopt).");
        var outOfDate = b.Runs.Where(r => r.OutOfDate).ToList();
        if (outOfDate.Count > 0) next.Add($"{outOfDate.Count} verified task(s) are out of date: preview the update (it keeps hand edits) before applying.");
        if (DecisionBook.Conflicts(b.Memory.Decisions).Count > 0) next.Add("Rules disagree: ask the architect which applies (decisions conflicts).");
        var unapproved = active.Count(d => !d.IsSuggestion && !d.Approved);
        if (unapproved > 0) next.Add($"{unapproved} rule(s) are recorded but not approved: they guide proposals only.");
        return next;
    }

    private static void AddIds(JObject item, string name, List<string> uids, Func<string, long?> idOf, int keep, bool gone = false)
    {
        if (uids.Count == 0) return;
        if (gone) { item[name] = uids.Count; return; }
        var take = Math.Min(MaxIdsPerList, Math.Max(1, keep + 2));
        var ids = uids.Take(take).Select(idOf).Where(x => x != null).Select(x => x!.Value).ToList();
        var o = new JObject { ["count"] = uids.Count, ["ids"] = new JArray(ids) };
        if (uids.Count > take) o["idsOmitted"] = uids.Count - take;
        item[name] = o;
    }

    private static List<string> Cut(List<string> items, int keep, out int more)
    {
        var take = Math.Max(1, keep);
        more = Math.Max(0, items.Count - take);
        return items.Take(take).ToList();
    }

    private static JArray Append(List<string> items, int more) => new JArray(items.Concat(new[] { $"+{more} more" }));

    private static string Short(string s, int max) => s.Length <= max ? s : s.Substring(0, max - 1) + "…";
}
