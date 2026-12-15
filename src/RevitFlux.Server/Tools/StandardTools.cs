using System.ComponentModel;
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
        [Description("list | add | remove. Default list")] string action = "list",
        [Description("add: the note")] string? text = null,
        [Description("add: tags")] string[]? tags = null,
        [Description("list: words to find")] string? query = null,
        [Description("remove: note id")] int? id = null,
        [Description("list: notes. Default 30")] int? limit = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (text != null) p["text"] = text;
        if (tags != null) p["tags"] = new JArray(tags);
        if (query != null) p["query"] = query;
        if (id != null) p["id"] = id;
        if (limit != null) p["limit"] = limit;
        var result = await revit.ExecuteAsync("project_notes", p, ct);
        return result.ToLean();
    }
}
