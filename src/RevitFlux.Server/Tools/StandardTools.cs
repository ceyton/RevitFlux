using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using RevitFlux.Server.Connection;

namespace RevitFlux.Server.Tools;

[McpServerToolType]
public static class StandardTools
{
    [McpServerTool(Name = "audit_model"), Description("Check the model against an office standard (JSON rules: naming, required/allowed parameter values, view templates, limits on warnings, in-place families, CAD imports, unplaced rooms/views...): score, findings with ids. fix applies the rules' fixes (renames, values, templates; dryRun first, one undo step). learn writes a standard from a well-kept model's naming. standards/get/save/delete manage them (built-in: 'RevitFlux basics').")]
    public static async Task<string> AuditModel(
        RevitConnectionManager revit,
        [Description("run | fix | learn | standards | get | save | delete. Default run")] string action = "run",
        [Description("Standard name. Default: RevitFlux basics")] string? standard = null,
        [Description("run/fix: only these rule ids")] string[]? rules = null,
        [Description("save: JSON {name, rules:[{id, check: naming|required|value|max|template, severity: error|warning|info, target: views|sheets|levels|grids|rooms|families|types|materials|filters|worksets|<category>, pattern?, forbid?, parameter?, allowed?, measure?, max?, viewType?, fix?: {find, replace}|{prefix}|{value}|{template}}]}")] string? definition = null,
        [Description("fix: preview only. Default true")] bool? dryRun = null,
        [Description("learn: save the learned standard. Default false")] bool? save = null,
        [Description("learn: share of names a pattern must cover. Default 0.6")] double? minShare = null,
        [Description("run: ids per finding. Default 30")] int? maxIds = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (standard != null) p["standard"] = standard;
        if (rules != null) p["rules"] = new JArray(rules);
        if (definition != null) p["definition"] = JObject.Parse(definition);
        if (dryRun != null) p["dryRun"] = dryRun;
        if (save != null) p["save"] = save;
        if (minShare != null) p["minShare"] = minShare;
        if (maxIds != null) p["maxIds"] = maxIds;
        var result = await revit.ExecuteAsync("audit_model", p, 300, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "project_notes"), Description("Memory for the open model, kept between sessions on this computer: notes (conventions, decisions, where things are) and its audit score history. Read at the start of work on a model; add what the next session should know.")]
    public static async Task<string> ProjectNotes(
        RevitConnectionManager revit,
        [Description("list | add | remove | adopt (a copy takes its original's memory; the user confirms). Default list")] string action = "list",
        [Description("add: the note")] string? text = null,
        [Description("add: tags")] string[]? tags = null,
        [Description("list: words to find")] string? query = null,
        [Description("remove: note id")] int? id = null,
        [Description("list: notes. Default 30")] int? limit = null,
        [Description("adopt: the model's key to take memory from. Default: the original of this copy")] string? from = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (text != null) p["text"] = text;
        if (tags != null) p["tags"] = new JArray(tags);
        if (query != null) p["query"] = query;
        if (id != null) p["id"] = id;
        if (limit != null) p["limit"] = limit;
        if (from != null) p["from"] = from;
        var result = await revit.ExecuteAsync("project_notes", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "write_outcomes", ReadOnly = true), Description("Writes sent with run_tool idempotencyKey. list: unresolved ones (outcome unknown after a crash); all=true for recent. reconcile: after checking the model, settle one: committed (the key replays) or notRun (the key may run again; the user confirms).")]
    public static async Task<string> WriteOutcomes(
        RevitConnectionManager revit,
        [Description("list | reconcile. Default list")] string action = "list",
        [Description("list: recent writes too, not only unresolved")] bool? all = null,
        [Description("list: entries. Default 20")] int? limit = null,
        [Description("reconcile: the idempotency key")] string? key = null,
        [Description("reconcile: committed | partial | notRun")] string? state = null,
        [Description("reconcile: what you checked in the model")] string? note = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (all != null) p["all"] = all;
        if (limit != null) p["limit"] = limit;
        if (key != null) p["key"] = key;
        if (state != null) p["state"] = state;
        if (note != null) p["note"] = note;
        var result = await revit.ExecuteAsync("write_outcomes", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "delegation"), Description("Let named low-risk operations run without a dialog for a while (repetitive work the user already approved once). request asks the user in Revit; Auto mode never answers it. Deletes, type-wide edits and external effects still ask. status | request | stop.")]
    public static async Task<string> Delegation(
        RevitConnectionManager revit,
        [Description("status | request | stop. Default status")] string action = "status",
        [Description("request: operations (status lists the delegable ones)")] string[]? operations = null,
        [Description("request: minutes, 1-120. Default 30")] int? minutes = null,
        [Description("request: most elements per change. Default 50")] int? maxPerChange = null,
        [Description("request: most elements in all. Default 200")] int? maxTotal = null,
        [Description("request: only in the active view. Default true")] bool? sameView = null,
        [Description("request: why, shown to the user")] string? reason = null,
        [Description("stop: one delegation; none stops all")] string? id = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (operations != null) p["operations"] = new JArray(operations);
        if (minutes != null) p["minutes"] = minutes;
        if (maxPerChange != null) p["maxPerChange"] = maxPerChange;
        if (maxTotal != null) p["maxTotal"] = maxTotal;
        if (sameView != null) p["sameView"] = sameView;
        if (reason != null) p["reason"] = reason;
        if (id != null) p["id"] = id;
        // A request waits for the user's answer in Revit.
        var result = await revit.ExecuteAsync("delegation", p, action == "request" ? 300 : 30, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "decisions"), Description("The architect's rules for this model, kept between sessions: topic + value, where (scope), except where, why. Record what the architect says (add); a rule drives unattended work only after they approve it in Revit (approve). applicable: what to follow for a topic in a place. Observed/inferred kinds are suggestions, never rules. list | add | edit | approve | pin | forget | conflicts | applicable | export.")]
    public static async Task<string> Decisions(
        RevitConnectionManager revit,
        [Description("Default list")] string action = "list",
        [Description("add/applicable: what it decides, e.g. 'door tag type'. list: filter")] string? topic = null,
        [Description("add/edit: what to do, e.g. 'Door Tag Small'")] string? value = null,
        [Description("add: rule (default) | override (named elements) | observed | inferred")] string? kind = null,
        [Description("add/edit: where, {levels, views (UniqueIds), areas ('west wing'), categories, elements (UniqueIds)}")] JsonElement? scope = null,
        [Description("add/edit: places it does not apply, e.g. ['accessible rooms']")] string[]? except = null,
        [Description("add/edit: elements it does not apply to (UniqueIds)")] string[]? exceptElements = null,
        [Description("add/edit: why")] string? reason = null,
        [Description("add: elements it was learned from (UniqueIds)")] string[]? sources = null,
        [Description("add: observed/inferred, 0-1")] double? confidence = null,
        [Description("add: id of the decision this replaces")] int? supersedes = null,
        [Description("edit/approve/pin/forget: decision id")] int? id = null,
        [Description("pin: false unpins")] bool? pinned = null,
        [Description("applicable: {level, view, category, element, words: [room name, department, ...]}")] JsonElement? context = null,
        [Description("applicable: approved rules only")] bool? unattended = null,
        [Description("list: superseded too")] bool? all = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (topic != null) p["topic"] = topic;
        if (value != null) p["value"] = value;
        if (kind != null) p["kind"] = kind;
        if (scope is { ValueKind: JsonValueKind.Object } sc) p["scope"] = JObject.Parse(sc.GetRawText());
        if (except != null) p["except"] = new JArray(except);
        if (exceptElements != null) p["exceptElements"] = new JArray(exceptElements);
        if (reason != null) p["reason"] = reason;
        if (sources != null) p["sources"] = new JArray(sources);
        if (confidence != null) p["confidence"] = confidence;
        if (supersedes != null) p["supersedes"] = supersedes;
        if (id != null) p["id"] = id;
        if (pinned != null) p["pinned"] = pinned;
        if (context is { ValueKind: JsonValueKind.Object } cx) p["context"] = JObject.Parse(cx.GetRawText());
        if (unattended != null) p["unattended"] = unattended;
        if (all != null) p["all"] = all;
        // approve waits for the architect's answer in Revit.
        var result = await revit.ExecuteAsync("decisions", p, action == "approve" ? 300 : 30, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "project_brief", ReadOnly = true), Description("Start here on a model: where the architect is (view, level, phase, selection, units, links, warnings), what is remembered (rules, notes, last audit), and what changed since the last verified work (ids to select; hand edits to keep). About 4 KiB.")]
    public static async Task<string> ProjectBrief(RevitConnectionManager revit, CancellationToken ct = default)
    {
        var result = await revit.ExecuteAsync("project_brief", new JObject(), ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "model_index", ReadOnly = true), Description("What a change affects and why, from the model's index of elements and references (tags, hosts, dimensions, views, sheets, rooms, schedules). Each result has an evidence path: verified (stored reference), geometric (Revit's room/door inference) or possible (same category in a schedule). Built on first use; replies say how complete it is.")]
    public static async Task<string> ModelIndex(
        RevitConnectionManager revit,
        [Description("status | build | impact | why. Default status")] string action = "status",
        [Description("impact: element ids or UniqueIds that changed")] string[]? ids = null,
        [Description("why: what changed (id or UniqueId)")] string? from = null,
        [Description("why: what may be affected (id or UniqueId)")] string? to = null,
        [Description("impact: steps to follow, 1-8. Default 5")] int? depth = null,
        [Description("impact: weakest evidence to include: verified | geometric | possible (default)")] string? evidence = null,
        [Description("build: seconds to spend now, 0.1-10; the rest continues while Revit is idle")] double? seconds = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (ids != null) p["ids"] = new JArray(ids);
        if (from != null) p["from"] = from;
        if (to != null) p["to"] = to;
        if (depth != null) p["depth"] = depth;
        if (evidence != null) p["evidence"] = evidence;
        if (seconds != null) p["seconds"] = seconds;
        var result = await revit.ExecuteAsync("model_index", p, ct);
        return result.ToLean();
    }
}
