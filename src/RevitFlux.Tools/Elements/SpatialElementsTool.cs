using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Elements;

/// <summary>
/// Rooms, MEP spaces and areas: create them from walls or points, draw separation lines,
/// and read their boundaries.
/// </summary>
[ToolSafety(false, false)]
public class SpatialElementsTool : ICortexTool
{
    public string Name => "spatial_elements";
    public string Category => "Elements";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Rooms from walls, spaces, areas, separation lines, and boundaries of rooms/spaces/areas.";

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var (doc, docError) = ToolHelpers.RequireDocument(session);
        if (doc == null) return docError!;
        var action = (input["action"]?.Value<string>() ?? "").ToLowerInvariant();
        if (action == "boundaries") return Boundaries(doc, input);

        try
        {
            using var tx = new Transaction(doc, $"RevitFlux: {action.Replace('_', ' ')}");
            var failures = TransactionFailureHandling.SuppressWarnings(tx);
            tx.Start();
            CortexResult<object> result = action switch
            {
                "rooms_from_walls" => RoomsFromWalls(doc, input),
                "create_space" => AtPoints(doc, input, "space"),
                "create_area" => AtPoints(doc, input, "area"),
                "separation_lines" => SeparationLines(doc, input),
                _ => CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'",
                    suggestion: "Use rooms_from_walls, create_space, create_area, separation_lines or boundaries.")
            };
            if (!result.Success) { tx.RollBack(); return result; }
            if (tx.Commit() != TransactionStatus.Committed)
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                    $"Revit rolled back the change: {TransactionFailureHandling.Describe(failures)}");
            return result;
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"spatial_elements {action} failed: {ex.Message}");
        }
    }

    private static CortexResult<object> RoomsFromWalls(Document doc, JObject input)
    {
        var level = Spec.Level(doc, input, 0);
        if (level == null) return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, "Level not found");
        var before = new HashSet<ElementId>(new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).ToElementIds());
        var ids = doc.Create.NewRooms2(level);
        var created = ids.Where(id => !before.Contains(id)).Select(Spec.Id).ToList();
        var result = new JObject { ["level"] = level.Name, ["created"] = created.Count, ["roomIds"] = new JArray(created.Take(50)) };
        if (created.Count > 50) result["omitted"] = created.Count - 50;
        if (created.Count == 0) result["note"] = "No closed, empty wall circuits on this level";
        return CortexResult<object>.Ok(result);
    }

    /// <summary>One space or area per point [x, y] mm inside a closed boundary.</summary>
    private static CortexResult<object> AtPoints(Document doc, JObject input, string kind)
    {
        var points = (input["points"] as JArray)?.Select(Spec.Point).ToList() ?? new List<XYZ?>();
        if (points.Count == 0 || points.Any(p => p == null))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "points needs [x, y] mm points inside closed boundaries");

        var ids = new List<long>();
        if (kind == "area")
        {
            if (Spec.Get(doc, input["viewId"]) is not ViewPlan areaPlan || areaPlan.ViewType != ViewType.AreaPlan)
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "create_area needs viewId of an area plan");
            foreach (var p in points) ids.Add(Spec.Id(doc.Create.NewArea(areaPlan, new UV(p!.X, p.Y)).Id));
        }
        else
        {
            var level = Spec.Level(doc, input, points[0]!.Z);
            if (level == null) return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, "Level not found");
            var phase = Spec.Get(doc, input["phaseId"]) as Phase
                ?? doc.Phases.Cast<Phase>().LastOrDefault();
            foreach (var p in points) ids.Add(Spec.Id(doc.Create.NewSpace(level, phase, new UV(p!.X, p.Y)).Id));
        }
        return CortexResult<object>.Ok(new JObject { [kind == "area" ? "areaIds" : "spaceIds"] = new JArray(ids) });
    }

    private static CortexResult<object> SeparationLines(Document doc, JObject input)
    {
        var kind = (input["kind"]?.Value<string>() ?? "room").ToLowerInvariant();
        if (Spec.Get(doc, input["viewId"]) is not ViewPlan view)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "separation_lines needs viewId of a plan view");
        if (kind == "area" && view.ViewType != ViewType.AreaPlan)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "Area boundaries need an area plan");

        var z = view.GenLevel?.Elevation ?? 0;
        var curves = new CurveArray();
        foreach (var line in (input["lines"] as JArray) ?? new JArray())
        {
            var a = Spec.Point((line as JArray)?.ElementAtOrDefault(0));
            var b = Spec.Point((line as JArray)?.ElementAtOrDefault(1));
            if (a == null || b == null || a.DistanceTo(b) < 1 / Spec.Mm)
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "lines needs [[x, y], [x, y]] pairs in mm");
            curves.Append(Line.CreateBound(new XYZ(a.X, a.Y, z), new XYZ(b.X, b.Y, z)));
        }
        if (curves.IsEmpty) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "lines required");

        var plane = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, z)));
        var ids = new List<long>();
        switch (kind)
        {
            case "room":
                foreach (ModelCurve c in doc.Create.NewRoomBoundaryLines(plane, curves, view)) ids.Add(Spec.Id(c.Id));
                break;
            case "space":
                foreach (ModelCurve c in doc.Create.NewSpaceBoundaryLines(plane, curves, view)) ids.Add(Spec.Id(c.Id));
                break;
            case "area":
                foreach (Curve c in curves) ids.Add(Spec.Id(doc.Create.NewAreaBoundaryLine(plane, c, view).Id));
                break;
            default:
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "kind must be room, space or area");
        }
        return CortexResult<object>.Ok(new JObject { ["kind"] = kind, ["lineIds"] = new JArray(ids) });
    }

    private static CortexResult<object> Boundaries(Document doc, JObject input)
    {
        var ids = Spec.Ids(input["elementIds"]);
        if (ids.Count == 0) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "elementIds required (rooms, spaces or areas)");
        var options = new SpatialElementBoundaryOptions
        {
            SpatialElementBoundaryLocation = (input["location"]?.Value<string>() ?? "finish").ToLowerInvariant() == "center"
                ? SpatialElementBoundaryLocation.Center : SpatialElementBoundaryLocation.Finish
        };
        var rows = new JArray();
        foreach (var id in ids.Take(30))
        {
            if (doc.GetElement(ToolHelpers.ToElementId(id)) is not SpatialElement s)
            {
                rows.Add(new JObject { ["id"] = id, ["error"] = "not a room, space or area" });
                continue;
            }
            var loops = s.GetBoundarySegments(options) ?? new List<IList<BoundarySegment>>();
            rows.Add(new JObject
            {
                ["id"] = id,
                ["name"] = s.Name,
                ["areaM2"] = Math.Round(s.Area * 0.09290304, 2),
                ["loops"] = new JArray(loops.Select(loop => new JObject
                {
                    ["points"] = new JArray(loop.Select(seg =>
                    {
                        var p = seg.GetCurve().GetEndPoint(0);
                        return new JArray(Math.Round(p.X * Spec.Mm, 1), Math.Round(p.Y * Spec.Mm, 1));
                    })),
                    ["boundedBy"] = new JArray(loop.Select(seg => Spec.Id(seg.ElementId)).Where(v => v > 0).Distinct())
                }))
            });
        }
        var result = new JObject { ["elements"] = rows };
        if (ids.Count > 30) result["omitted"] = ids.Count - 30;
        return CortexResult<object>.Ok(result);
    }
}
