using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using RevitFlux.Server.Connection;

namespace RevitFlux.Server.Tools;

[McpServerToolType]
public static class PackageTools
{
    [McpServerTool(Name = "drawing_package"), Description("Sheets for many rooms like one reference sheet (e.g. bathroom layouts). learn: read a reference sheet's views, scales, templates, layout and names, with evidence and confidence (notes are never copied). plan: compare rooms with its room: same, mirrored, exceptions, protected, blocked, each with why. approve: the architect accepts a variant in Revit. apply: makes plan + interior elevations + sheet per room, one undo each, measured on the sheet; never edits existing sheets. review: packaged rooms whose doors or boundary changed. Tags and dimensions are not placed.")]
    public static async Task<string> DrawingPackage(
        RevitConnectionManager revit,
        [Description("list | learn | rules | lock | unlock | approve | protect | unprotect | plan | review | apply | delete. Default plan")] string action = "plan",
        [Description("Rules name, e.g. 'Bathrooms'")] string? name = null,
        [Description("learn: reference sheet id or number")] string? sheet = null,
        [Description("learn: the room it draws (else the largest in its plan); approve: the room of the variant checked")] string? room = null,
        [Description("plan/apply: room ids or UniqueIds (apply: the accepted subset); protect: rooms")] string[]? rooms = null,
        [Description("plan: which rooms when rooms is empty: name (same name as the example, default) | level | all")] string? scope = null,
        [Description("approve: same | mirrored")] string? variant = null,
        [Description("lock/unlock: rule keys")] string[]? keys = null,
        [Description("plan/apply: {roomId: 'scale:25' | 'split'} for rooms that need a choice")] JsonElement? choices = null,
        [Description("apply: the planDigest from plan")] string? planDigest = null,
        [Description("apply: preview only. Default true")] bool? dryRun = null,
        [Description("learn: zones views avoid, [[minX,minY,maxX,maxY]] paper mm (title strip, revision zone)")] JsonElement? noGo = null,
        [Description("learn: paper margin mm. Default 10")] double? margin = null,
        [Description("protect: why")] string? reason = null,
        [Description("plan: views and boxes per room")] bool? detail = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (name != null) p["name"] = name;
        if (sheet != null) p["sheet"] = sheet;
        if (room != null) p["room"] = room;
        if (rooms != null) p["rooms"] = new JArray(rooms);
        if (scope != null) p["scope"] = scope;
        if (variant != null) p["variant"] = variant;
        if (keys != null) p["keys"] = new JArray(keys);
        if (choices is { ValueKind: JsonValueKind.Object } c) p["choices"] = JObject.Parse(c.GetRawText());
        if (planDigest != null) p["planDigest"] = planDigest;
        if (dryRun != null) p["dryRun"] = dryRun;
        if (noGo is { ValueKind: JsonValueKind.Array } z) p["noGo"] = JArray.Parse(z.GetRawText());
        if (margin != null) p["margin"] = margin;
        if (reason != null) p["reason"] = reason;
        if (detail != null) p["detail"] = detail;
        // approve and apply wait for the architect's answer in Revit; apply builds views.
        var wait = action is "apply" or "approve" ? 600 : 60;
        var result = await revit.ExecuteAsync("drawing_package", p, wait, ct);
        return result.ToLean();
    }
}
