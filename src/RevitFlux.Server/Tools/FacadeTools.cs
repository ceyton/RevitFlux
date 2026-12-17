using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using RevitFlux.Server.Connection;

namespace RevitFlux.Server.Tools;

[McpServerToolType]
public static class FacadeTools
{
    [McpServerTool(Name = "facade_fins"), Description("Vertical fin options on a straight façade wall (or the selected one). resolve: exterior side, orientation, grids (host + links), openings, fin families. study: 3 layouts (even, bays on the grids, module) or your variants, compared on count, unique widths, spacing deviation, clearance conflicts, material, unresolved constraints, plus an SVG sketch; builds nothing. lock/unlock bays, override fins. apply: builds the chosen option only, changing just what differs (unchanged rerun writes nothing; hand edits kept). No daylight, cost or code claims.")]
    public static async Task<string> FacadeFins(
        RevitConnectionManager revit,
        [Description("resolve | study | lock | unlock | override | apply. Default study")] string action = "study",
        [Description("Façade wall id or UniqueId. Default: the one selected wall")] string? wall = null,
        [Description("study: base {spacing, depth, width, angle, standoff, startOffset, endOffset, topOffset, bottomOffset, corner, clearance, clearKinds, exclude:[[u0,u1]], maxGapFactor} mm/degrees")] JsonElement? settings = null,
        [Description("study: strategies ['even','bays','module'] or objects {name, strategy, spacing...} merged over settings")] JsonElement? variants = null,
        [Description("lock/unlock: bay keys like 'B|C'")] string[]? bays = null,
        [Description("override: {finKey: {depth, angle, width, omit} | null}")] JsonElement? fins = null,
        [Description("apply: option name from the last study")] string? option = null,
        [Description("apply: fin family type 'Family: Type' (Generic Model, level based; +Y = depth)")] string? type = null,
        [Description("apply: instance parameter names {depth, width, height}. Default Depth, Width, Height")] JsonElement? parameters = null,
        [Description("apply: preview only. Default true")] bool? dryRun = null,
        [Description("apply: from the preview")] string? applyDigest = null,
        [Description("apply: also replace fins edited by hand")] bool? replaceEdited = null,
        [Description("apply: make again fins deleted by hand")] bool? restore = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (wall != null) p["wall"] = wall;
        if (settings is { ValueKind: JsonValueKind.Object } s) p["settings"] = JObject.Parse(s.GetRawText());
        if (variants is { ValueKind: JsonValueKind.Array } v) p["variants"] = JArray.Parse(v.GetRawText());
        if (bays != null) p["bays"] = new JArray(bays);
        if (fins is { ValueKind: JsonValueKind.Object } f) p["fins"] = JObject.Parse(f.GetRawText());
        if (option != null) p["option"] = option;
        if (type != null) p["type"] = type;
        if (parameters is { ValueKind: JsonValueKind.Object } pa) p["parameters"] = JObject.Parse(pa.GetRawText());
        if (dryRun != null) p["dryRun"] = dryRun;
        if (applyDigest != null) p["applyDigest"] = applyDigest;
        if (replaceEdited != null) p["replaceEdited"] = replaceEdited;
        if (restore != null) p["restore"] = restore;
        var result = await revit.ExecuteAsync("facade_fins", p, action == "apply" ? 600 : 60, ct);
        return result.ToLean();
    }
}
