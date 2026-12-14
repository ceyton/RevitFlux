using System.ComponentModel;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using RevitFlux.Server.Connection;

namespace RevitFlux.Server.Tools;

[McpServerToolType]
public static class SpatialTools
{
    [McpServerTool(Name = "spatial_elements"), Description("Rooms, MEP spaces and areas. rooms_from_walls: a room in every closed wall circuit of a level. create_space / create_area: one per point inside a closed boundary (areas need an area plan viewId). separation_lines: room, space or area boundary lines in a plan. boundaries: loops (mm), area m2 and bounding element ids.")]
    public static async Task<string> SpatialElements(
        RevitConnectionManager revit,
        [Description("rooms_from_walls | create_space | create_area | separation_lines | boundaries")] string action,
        [Description("Level id")] long? levelId = null,
        [Description("Level name (alternative to levelId)")] string? levelName = null,
        [Description("create_area: area plan; separation_lines: plan view")] long? viewId = null,
        [Description("create_space/create_area: points [[x, y], ...] mm inside boundaries")] double[][]? points = null,
        [Description("separation_lines: [[[x, y], [x, y]], ...] mm")] double[][][]? lines = null,
        [Description("separation_lines: room | space | area. Default room")] string? kind = null,
        [Description("boundaries: room, space or area ids")] long[]? elementIds = null,
        [Description("boundaries: finish | center. Default finish")] string? location = null,
        [Description("create_space: phase id; default the last phase")] long? phaseId = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (levelId != null) p["levelId"] = levelId;
        if (levelName != null) p["levelName"] = levelName;
        if (viewId != null) p["viewId"] = viewId;
        if (points != null) p["points"] = JArray.FromObject(points);
        if (lines != null) p["lines"] = JArray.FromObject(lines);
        if (kind != null) p["kind"] = kind;
        if (elementIds != null) p["elementIds"] = new JArray(elementIds);
        if (location != null) p["location"] = location;
        if (phaseId != null) p["phaseId"] = phaseId;
        var result = await revit.ExecuteAsync("spatial_elements", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "probe_geometry", ReadOnly = true), Description("Where things are. raycast: elements hit by a ray from origin (mm) along direction, nearest first (uses a 3D view's visibility). relations: an element's host, hosted elements, joined elements, group, assembly, sub-components. bbox: bounding boxes in mm.")]
    public static async Task<string> ProbeGeometry(
        RevitConnectionManager revit,
        [Description("raycast | relations | bbox")] string action,
        [Description("raycast: start [x, y, z] mm")] double[]? origin = null,
        [Description("raycast: direction [dx, dy, dz]")] double[]? direction = null,
        [Description("raycast: only these categories, e.g. OST_Floors")] string[]? categories = null,
        [Description("raycast: 3D view id; default the first 3D view")] long? viewId = null,
        [Description("raycast: max hits, 1-50. Default 5")] int? maxHits = null,
        [Description("relations: element id")] long? elementId = null,
        [Description("bbox: element ids")] long[]? elementIds = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (origin != null) p["origin"] = new JArray(origin);
        if (direction != null) p["direction"] = new JArray(direction);
        if (categories != null) p["categories"] = new JArray(categories);
        if (viewId != null) p["viewId"] = viewId;
        if (maxHits != null) p["maxHits"] = maxHits;
        if (elementId != null) p["elementId"] = elementId;
        if (elementIds != null) p["elementIds"] = new JArray(elementIds);
        var result = await revit.ExecuteAsync("probe_geometry", p, ct);
        return result.ToLean();
    }
}
