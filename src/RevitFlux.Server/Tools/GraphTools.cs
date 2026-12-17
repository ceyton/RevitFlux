using System.ComponentModel;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using RevitFlux.Server.Connection;

namespace RevitFlux.Server.Tools;

[McpServerToolType]
public static class GraphTools
{
    [McpServerTool(Name = "graph"), Description("Node canvas (like Grasshopper) of recorded calls that changed the model. history: calls by task. create: graph from calls (default: latest task); inputs become editable, a call that used ids an earlier call created is wired to it; expose adds sliders; saved and opened in the canvas. save: a graph you write {name, nodes, wires}. edit: small changes, all or nothing (ops). nodes: library entries with typed ports. preview: what apply would do here, field by field; writes nothing. apply: one undo step; unchanged outputs stay, changed fields are written in place, hand edits are kept, conflicts wait for resolve. run (older): replaces the previous run's elements (asks). list, get, show, bake, delete.")]
    public static async Task<string> Graph(
        RevitConnectionManager revit,
        [Description("history | create | save | edit | nodes | preview | apply | run | list | get | show | bake | delete")] string action = "list",
        [Description("Graph name")] string? name = null,
        [Description("create: what the graph does (find_tools searches it)")] string? description = null,
        [Description("create: history call ids (default: the latest task)")] int[]? calls = null,
        [Description("history/create: task number")] int? task = null,
        [Description("create/save: JSON [{call or node, input, name?, min?, max?, step?}]: a slider (toggle, text, point) per input")] string? expose = null,
        [Description("save: JSON {name, nodes:[{id, kind: tool|number|toggle|text|point|series|range|expression|item|elements|gate|dispatch|watch, tool?, args?, reads?, ids?, name?, value?, min?, max?, step?, text?, x, y}], wires:[{from, fromPort, to, toPort}]}. Tool inputs come from args; outputs added|modified|result (reads: ids|result; elements: elements). gate {value, when}: passes value when true, else what follows does not run. dispatch {list, pattern}: yes|no")] string? graph = null,
        [Description("edit: JSON [{add:ref, entry|tool+args|kind...}, {wire:'ref.port', to:'ref.input'}, {unwire:'ref.input'}, {set:'ref.input'|'ref', value}, {remove:ref}]; ref = node id or a new name")] string? ops = null,
        [Description("nodes: search words")] string? query = null,
        [Description("edit: the revision get/create/save/edit gave; a graph changed since is not patched")] string? revision = null,
        [Description("preview/apply/run: JSON {parameterName: value}")] string? set = null,
        [Description("apply: JSON [{key, field?, choice: keepMine|adoptAsRule|applyProposed|detach}] for the conflicts preview listed")] string? resolve = null,
        [Description("apply: the bindingVersion preview gave; refused when what the graph made here changed since")] int? bindingVersion = null,
        [Description("preview/apply/run: bind a graph that does not say which model its element ids came from to this one")] bool? bindModel = null,
        [Description("run: delete what the previous run made first. Default true")] bool? replace = null,
        [Description("create/save: open in the canvas. Default true")] bool? open = null,
        [Description("delete: preview only. Default true")] bool? dryRun = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (name != null) p["name"] = name;
        if (description != null) p["description"] = description;
        if (calls != null) p["calls"] = new JArray(calls);
        if (task != null) p["task"] = task;
        if (expose != null) p["expose"] = JArray.Parse(expose);
        if (graph != null) p["graph"] = JObject.Parse(graph);
        if (ops != null) p["ops"] = JArray.Parse(ops);
        if (query != null) p["query"] = query;
        if (set != null) p["set"] = JObject.Parse(set);
        if (revision != null) p["revision"] = revision;
        if (resolve != null) p["resolve"] = JArray.Parse(resolve);
        if (bindingVersion != null) p["bindingVersion"] = bindingVersion;
        if (bindModel != null) p["bindModel"] = bindModel;
        if (replace != null) p["replace"] = replace;
        if (open != null) p["open"] = open;
        if (dryRun != null) p["dryRun"] = dryRun;
        var result = await revit.ExecuteAsync("graph", p, action is "run" or "apply" or "preview" ? 600 : 120, ct);
        return result.ToLean();
    }
}
