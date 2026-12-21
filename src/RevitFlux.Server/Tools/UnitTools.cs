using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using RevitFlux.Server.Connection;

namespace RevitFlux.Server.Tools;

[McpServerToolType]
public static class UnitTools
{
    [McpServerTool(Name = "unit_package"), Description("Sheet sets for many tenant units (shops, apartments) from the finished sheets of one, also when the architecture is linked. set: keep units with outline, front and type. learn: sort what is on the sample's sheets into shared, moved, context, filtered, manual; change corrects it; approve asks the user in Revit. plan, then apply: views cropped and turned to each unit (also mirrored, other sizes), sections, elevations, schedules, sheets; one undo each. review: units that changed; apply updates only sheets nobody edited. check: what is left for a person. Tags and dimensions are not made.")]
    public static async Task<string> UnitPackage(
        RevitConnectionManager revit,
        [Description("list | units | set | remove | learn | change | approve | plan | apply | review | check | delete. Default plan")] string action = "plan",
        [Description("Set name, one per unit type, e.g. 'Corner'")] string? name = null,
        [Description("set: [{id (room, area, filled region), linkInstanceId?, number?, name?, front, mirrored?, set?, level?}] or [{number, outline:[[x,y]...] mm, front, level}]; front = side the front faces: north|south|east|west, degrees from X or [x,y]. Other actions: unit numbers")] JsonElement? units = null,
        [Description("learn: number of the finished unit")] string? unit = null,
        [Description("learn: its sheets, ids or numbers, in order")] string[]? sheets = null,
        [Description("change: [{key:'2.3', kind?, newName?}] or for a sheet [{key:'2', numberPattern?, namePattern?}]; patterns hold {unit} and {name}")] JsonElement? changes = null,
        [Description("apply: the planDigest of a plan of the same units")] string? planDigest = null,
        [Description("apply: preview only. Default true")] bool? dryRun = null,
        [Description("plan: items per sheet")] bool? detail = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (name != null) p["name"] = name;
        if (units is { ValueKind: JsonValueKind.Array } u) p["units"] = JArray.Parse(u.GetRawText());
        if (unit != null) p["unit"] = unit;
        if (sheets != null) p["sheets"] = new JArray(sheets);
        if (changes is { ValueKind: JsonValueKind.Array } c) p["changes"] = JArray.Parse(c.GetRawText());
        if (planDigest != null) p["planDigest"] = planDigest;
        if (dryRun != null) p["dryRun"] = dryRun;
        if (detail != null) p["detail"] = detail;
        // approve and apply wait for the user's answer in Revit; apply builds sheets.
        var result = await revit.ExecuteAsync("unit_package", p, action is "apply" or "approve" ? 600 : 90, ct);
        return result.ToLean();
    }
}
