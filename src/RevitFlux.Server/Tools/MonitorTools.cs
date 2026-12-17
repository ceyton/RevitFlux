using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using RevitFlux.Server.Connection;

namespace RevitFlux.Server.Tools;

[McpServerToolType]
public static class MonitorTools
{
    [McpServerTool(Name = "monitors"), Description("Opt-in coordination monitors for this model. kinds lists them (undocumented_doors, room_boundaries, broken_tags, sheet_drift, template_exceptions, link_openings). enable kind for levels/sheets (architect agrees in Revit; records a baseline). run: one issue per root cause with views, sheets, evidence, confidence, smallest repair; new/reopened/resolved since last run. issue id: detail. locate: select and show. defer days, resolve (accepts the current state), except reason (reopens when its elements change). Repairs nothing.")]
    public static async Task<string> Monitors(
        RevitConnectionManager revit,
        [Description("kinds | list | enable | disable | run | issue | locate | defer | resolve | except. Default list")] string action = "list",
        [Description("enable/disable: monitor kind")] string? kind = null,
        [Description("enable: level names. Default all")] string[]? levels = null,
        [Description("enable: sheet numbers. Default all")] string[]? sheets = null,
        [Description("run: only these kinds")] string[]? kinds = null,
        [Description("run: issues to list. Default 30")] int? take = null,
        [Description("issue/locate/defer/resolve/except: issue id")] string? id = null,
        [Description("defer: days, 1-90. Default 7")] int? days = null,
        [Description("except: why it is acceptable")] string? reason = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (kind != null) p["kind"] = kind;
        if (levels != null) p["levels"] = new JArray(levels);
        if (sheets != null) p["sheets"] = new JArray(sheets);
        if (kinds != null) p["kinds"] = new JArray(kinds);
        if (take != null) p["take"] = take;
        if (id != null) p["id"] = id;
        if (days != null) p["days"] = days;
        if (reason != null) p["reason"] = reason;
        // enable and except wait for the architect's answer in Revit; run reads the whole scope.
        var result = await revit.ExecuteAsync("monitors", p, action is "enable" or "except" or "run" ? 300 : 30, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "fix_visibility"), Description("Shows an element in one view with the narrowest fix explain_visibility proposed: unhide it, reset temporary hide, or turn its category, filter or workset on in this view. Never edits a view template. dryRun (default) lists the changes.")]
    public static async Task<string> FixVisibility(
        RevitConnectionManager revit,
        [Description("Element id")] long elementId,
        [Description("Default: active view")] long? viewId = null,
        [Description("Only this fix: unhide_element | reset_temporary | category_on | filter_off | workset_visible")] string? action = null,
        [Description("Preview only. Default true")] bool? dryRun = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["elementId"] = elementId };
        if (viewId != null) p["viewId"] = viewId;
        if (action != null) p["action"] = action;
        if (dryRun != null) p["dryRun"] = dryRun;
        var result = await revit.ExecuteAsync("fix_visibility", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "corrections"), Description("Learn from the architect's corrections, only with their consent (asked in Revit). record: topic, what was suggested, what they chose, where. propose: the narrowest rule their corrections share, versioned, with positive and negative cases, checked against every past case. promote: makes it a proposed decision (asked in Revit; refused if any past case disagrees). why: which decision drives the suggestion for a topic in a place and the corrections behind it. reverse id: undoes a decision (the older one returns). revoke: stop and forget the cases.")]
    public static async Task<string> Corrections(
        RevitConnectionManager revit,
        [Description("consent | revoke | record | list | propose | promote | why | reverse. Default list")] string action = "list",
        [Description("record/propose/promote/why/list: e.g. 'door tag type'")] string? topic = null,
        [Description("record: what was proposed")] string? suggested = null,
        [Description("record: what the architect chose")] string? chosen = null,
        [Description("record/why: {level, view, category, element (UniqueId), words: [room name, ...]}")] JsonElement? context = null,
        [Description("reverse: decision id")] int? id = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (topic != null) p["topic"] = topic;
        if (suggested != null) p["suggested"] = suggested;
        if (chosen != null) p["chosen"] = chosen;
        if (context is { ValueKind: JsonValueKind.Object } cx) p["context"] = JObject.Parse(cx.GetRawText());
        if (id != null) p["id"] = id;
        var result = await revit.ExecuteAsync("corrections", p, action is "consent" or "promote" ? 300 : 30, ct);
        return result.ToLean();
    }
}
