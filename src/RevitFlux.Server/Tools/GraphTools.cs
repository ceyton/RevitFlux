using System.ComponentModel;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using RevitFlux.Server.Connection;

namespace RevitFlux.Server.Tools;

[McpServerToolType]
public static class GraphTools
{
    [McpServerTool(Name = "graph"), Description("Node canvas (like Grasshopper) of recorded calls that changed the model. history: calls by task. create: graph from calls (default: latest task); inputs become editable, a call that used ids an earlier call created is wired to it; expose adds sliders; saved and opened in the canvas. save: a graph you write {name, nodes, wires}. run: one undo step; set changes parameters by name; replaces the previous run's elements (asks). list, get, show, bake (keep last run), delete.")]
    public static async Task<string> Graph(
        RevitConnectionManager revit,
        [Description("history | create | save | run | list | get | show | bake | delete")] string action = "list",
        [Description("Graph name")] string? name = null,
        [Description("create: history call ids (default: the latest task)")] int[]? calls = null,
        [Description("history/create: task number")] int? task = null,
        [Description("create/save: JSON [{call or node, input, name?, min?, max?, step?}]: a slider (toggle, text, point) per input")] string? expose = null,
        [Description("save: JSON {name, nodes:[{id, kind: tool|number|toggle|text|point|series|range|expression|item|watch, tool?, args?, name?, value?, min?, max?, step?, text?, x, y}], wires:[{from, fromPort, to, toPort}]}. Tool inputs come from args; outputs added|modified|result")] string? graph = null,
        [Description("run: JSON {parameterName: value}")] string? set = null,
        [Description("run: delete what the previous run made first. Default true")] bool? replace = null,
        [Description("create/save: open in the canvas. Default true")] bool? open = null,
        [Description("delete: preview only. Default true")] bool? dryRun = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (name != null) p["name"] = name;
        if (calls != null) p["calls"] = new JArray(calls);
        if (task != null) p["task"] = task;
        if (expose != null) p["expose"] = JArray.Parse(expose);
        if (graph != null) p["graph"] = JObject.Parse(graph);
        if (set != null) p["set"] = JObject.Parse(set);
        if (replace != null) p["replace"] = replace;
        if (open != null) p["open"] = open;
        if (dryRun != null) p["dryRun"] = dryRun;
        var result = await revit.ExecuteAsync("graph", p, action == "run" ? 600 : 120, ct);
        return result.ToLean();
    }
}
