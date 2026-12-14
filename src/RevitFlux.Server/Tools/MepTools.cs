using System.ComponentModel;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using RevitFlux.Server.Connection;

namespace RevitFlux.Server.Tools;

[McpServerToolType]
public static class MepTools
{
    [McpServerTool(Name = "create_mep_curves"), Description("Draw a duct, pipe, conduit or cable tray run through points in mm (one segment per leg, elbows at corners when the type's routing preferences allow). Type and system default to the first loaded.")]
    public static async Task<string> CreateMepCurves(
        RevitConnectionManager revit,
        [Description("duct | pipe | conduit | cable_tray")] string kind,
        [Description("Run points [[x, y, z], ...] in mm, at least two")] double[][] points,
        [Description("Duct/pipe/conduit/cable tray type id")] long? typeId = null,
        [Description("Type name (alternative to typeId)")] string? typeName = null,
        [Description("Duct or pipe system type id")] long? systemTypeId = null,
        [Description("System type name or part of it, e.g. 'Supply Air', 'Domestic Cold'")] string? systemTypeName = null,
        [Description("Level id; default the highest level at or below the first point")] long? levelId = null,
        [Description("Round size in mm (duct, pipe, conduit)")] double? diameter = null,
        [Description("Width in mm (rectangular duct, cable tray)")] double? width = null,
        [Description("Height in mm (rectangular duct, cable tray)")] double? height = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["kind"] = kind, ["points"] = JArray.FromObject(points) };
        if (typeId != null) p["typeId"] = typeId;
        if (typeName != null) p["typeName"] = typeName;
        if (systemTypeId != null) p["systemTypeId"] = systemTypeId;
        if (systemTypeName != null) p["systemTypeName"] = systemTypeName;
        if (levelId != null) p["levelId"] = levelId;
        if (diameter != null) p["diameter"] = diameter;
        if (width != null) p["width"] = width;
        if (height != null) p["height"] = height;
        var result = await revit.ExecuteAsync("create_mep_curves", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "mep_network"), Description("MEP connections. connectors: each element's connectors (position mm, domain, size, connected to). connect: join two elements' nearest free ends (fitting added when they are apart). open_ends: unconnected ends in the model or a view. systems: MEP systems with element counts.")]
    public static async Task<string> MepNetwork(
        RevitConnectionManager revit,
        [Description("connectors | connect | open_ends | systems")] string action,
        [Description("connectors: element ids; connect: exactly two")] long[]? elementIds = null,
        [Description("connect: add an elbow or transition when the ends are apart. Default true")] bool? fitting = null,
        [Description("open_ends: only elements in this view")] long? viewId = null,
        [Description("open_ends/systems: max rows. Default 100")] int? limit = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (elementIds != null) p["elementIds"] = new JArray(elementIds);
        if (fitting != null) p["fitting"] = fitting;
        if (viewId != null) p["viewId"] = viewId;
        if (limit != null) p["limit"] = limit;
        var result = await revit.ExecuteAsync("mep_network", p, ct);
        return result.ToLean();
    }
}
