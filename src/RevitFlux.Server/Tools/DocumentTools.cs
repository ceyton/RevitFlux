using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using RevitFlux.Server.Connection;

namespace RevitFlux.Server.Tools;

[McpServerToolType]
public static class DocumentTools
{
    [McpServerTool(Name = "document"), Description("The open model and the user's screen. state: path, unsaved changes, workshared, active view, other open documents. save: save (asks the user; saveAsPath for a never-saved model; no sync). activate_view. select: set the selection. show: zoom the active view to elements and select them. instances: the Revits running RevitFlux; use: send calls to one (pid).")]
    public static async Task<string> Document(
        RevitConnectionManager revit,
        [Description("state | save | activate_view | select | show | instances | use")] string action = "state",
        [Description("activate_view: view id")] long? viewId = null,
        [Description("select/show: element ids")] long[]? elementIds = null,
        [Description("save: .rvt path for a model that was never saved")] string? saveAsPath = null,
        [Description("use: Revit process id")] int? pid = null,
        CancellationToken ct = default)
    {
        if (action == "instances") return revit.ListInstances().ToLean();
        if (action == "use")
            return (pid is int id ? revit.Use(id)
                : RevitBridge.Failure("MissingArgument", "use needs pid.", "List them with document action=instances.")).ToLean();
        var p = new JObject { ["action"] = action };
        if (viewId != null) p["viewId"] = viewId;
        if (elementIds != null) p["elementIds"] = new JArray(elementIds);
        if (saveAsPath != null) p["saveAsPath"] = saveAsPath;
        var result = await revit.ExecuteAsync("document", p, action == "save" ? 900 : 120, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "view_sheet_sets"), Description("Saved view/sheet sets (print sets). list (name: its view ids), create (replaces a set with that name), delete (dryRun first).")]
    public static async Task<string> ViewSheetSets(
        RevitConnectionManager revit,
        [Description("list | create | delete")] string action = "list",
        [Description("Set name")] string? name = null,
        [Description("create: view and sheet ids")] long[]? viewIds = null,
        [Description("delete: preview only. Default true")] bool? dryRun = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (name != null) p["name"] = name;
        if (viewIds != null) p["viewIds"] = new JArray(viewIds);
        if (dryRun != null) p["dryRun"] = dryRun;
        var result = await revit.ExecuteAsync("view_sheet_sets", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "families"), Description("Loaded families (list them with load_family). types: a family's types with instance counts. replace_type: swap one type for another in every instance. unload: remove a family and its instances. Changes preview first (dryRun) and ask the user.")]
    public static async Task<string> Families(
        RevitConnectionManager revit,
        [Description("types | replace_type | unload")] string action = "types",
        [Description("Family id")] long? familyId = null,
        [Description("Family name (alternative to familyId)")] string? familyName = null,
        [Description("replace_type: type to replace")] long? fromTypeId = null,
        [Description("replace_type: new type")] long? toTypeId = null,
        [Description("Preview only. Default true")] bool? dryRun = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (familyId != null) p["familyId"] = familyId;
        if (familyName != null) p["familyName"] = familyName;
        if (fromTypeId != null) p["fromTypeId"] = fromTypeId;
        if (toTypeId != null) p["toTypeId"] = toTypeId;
        if (dryRun != null) p["dryRun"] = dryRun;
        var result = await revit.ExecuteAsync("families", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "dialog_answers"), Description("Declare answers for Revit dialogs the next calls may raise (match = dialog id or part of its text; answer = ok, cancel, yes, no, close, retry, link1-4). Only used during RevitFlux calls; they expire; every dialog shown during a call is listed in its reply under dialogs.")]
    public static async Task<string> DialogAnswers(
        RevitConnectionManager revit,
        [Description("set | list | clear")] string action = "set",
        [Description("set: [{match, answer}]")] JsonElement? answers = null,
        [Description("set: minutes they stay active, 1-60. Default 10")] double? minutes = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (answers is { ValueKind: JsonValueKind.Array } a) p["answers"] = JArray.Parse(a.GetRawText());
        if (minutes != null) p["minutes"] = minutes;
        var result = await revit.ExecuteAsync("dialog_answers", p, ct);
        return result.ToLean();
    }
}
