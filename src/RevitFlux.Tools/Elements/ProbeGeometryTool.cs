using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Elements;

/// <summary>
/// Questions about where things are: cast a ray, an element's relations (host, hosted,
/// joined, group), and bounding boxes. Read-only.
/// </summary>
[ToolSafety(true, false)]
public class ProbeGeometryTool : ICortexTool
{
    public string Name => "probe_geometry";
    public string Category => "Elements";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Cast a ray, read an element's relations (host, hosted, joined, group), or bounding boxes.";

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var (doc, docError) = ToolHelpers.RequireDocument(session);
        if (doc == null) return docError!;
        var action = (input["action"]?.Value<string>() ?? "").ToLowerInvariant();
        try
        {
            return action switch
            {
                "raycast" => Raycast(doc, input),
                "relations" => Relations(doc, input),
                "bbox" => Boxes(doc, input),
                _ => CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'",
                    suggestion: "Use raycast, relations or bbox.")
            };
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"probe_geometry {action} failed: {ex.Message}");
        }
    }

    private static CortexResult<object> Raycast(Document doc, JObject input)
    {
        var origin = Spec.Point(input["origin"]);
        var dir = input["direction"] is JArray d && d.Count >= 2
            ? new XYZ(d[0].Value<double>(), d[1].Value<double>(), d.Count > 2 ? d[2].Value<double>() : 0) : null;
        if (origin == null || dir == null || dir.GetLength() < 1e-9)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "origin [x, y, z] mm and direction [dx, dy, dz] required");

        // ReferenceIntersector needs a 3D view; the view's visibility decides what can be hit.
        var view = Spec.Get(doc, input["viewId"]) as View3D
            ?? new FilteredElementCollector(doc).OfClass(typeof(View3D)).Cast<View3D>()
                .FirstOrDefault(v => !v.IsTemplate && !v.IsPerspective);
        if (view == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No 3D view to cast in",
                suggestion: "Create one (create_view viewType ThreeD) or pass viewId.");

        var categories = (input["categories"] as JArray)?.Select(c => c.Value<string>())
            .Select(c => Enum.TryParse<BuiltInCategory>(c, true, out var bic) ? (BuiltInCategory?)bic : null)
            .Where(c => c != null).Select(c => c!.Value).ToList();
        var intersector = categories is { Count: > 0 }
            ? new ReferenceIntersector(new ElementMulticategoryFilter(categories), FindReferenceTarget.Element, view)
            : new ReferenceIntersector(view) { TargetType = FindReferenceTarget.Element };
        intersector.FindReferencesInRevitLinks = false;

        var max = Math.Max(1, Math.Min(input["maxHits"]?.Value<int>() ?? 5, 50));
        var hits = intersector.Find(origin, dir.Normalize())
            .Where(h => h.Proximity > 1e-6)
            .GroupBy(h => h.GetReference().ElementId)
            .Select(g => g.OrderBy(h => h.Proximity).First())
            .OrderBy(h => h.Proximity)
            .ToList();
        var rows = hits.Take(max).Select(h =>
        {
            var e = doc.GetElement(h.GetReference().ElementId);
            return new JObject
            {
                ["id"] = Spec.Id(e?.Id),
                ["category"] = e?.Category?.Name,
                ["distanceMm"] = Math.Round(h.Proximity * Spec.Mm, 1),
                ["at"] = new JArray(Spec.ToMm(h.GetReference().GlobalPoint))
            };
        });
        var result = new JObject { ["view"] = view.Name, ["hits"] = new JArray(rows), ["count"] = hits.Count };
        if (hits.Count > max) result["omitted"] = hits.Count - max;
        return CortexResult<object>.Ok(result);
    }

    private static CortexResult<object> Relations(Document doc, JObject input)
    {
        var e = Spec.Get(doc, input["elementId"]);
        if (e == null) return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, "elementId not found");
        var o = new JObject { ["id"] = Spec.Id(e.Id), ["category"] = e.Category?.Name };

        if (e is FamilyInstance fi)
        {
            if (fi.Host != null) o["host"] = Spec.Id(fi.Host.Id);
            if (fi.SuperComponent != null) o["parent"] = Spec.Id(fi.SuperComponent.Id);
            var subs = fi.GetSubComponentIds();
            if (subs.Count > 0) o["subComponents"] = Ids(subs);
        }
        if (e is HostObject host)
        {
            var inserts = host.FindInserts(true, true, true, true);
            if (inserts.Count > 0) o["hosted"] = Ids(inserts);
        }
        else
        {
            var hosted = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>()
                .Where(f => f.Host != null && f.Host.Id == e.Id).Select(f => f.Id).ToList();
            if (hosted.Count > 0) o["hosted"] = Ids(hosted);
        }
        try
        {
            var joined = JoinGeometryUtils.GetJoinedElements(doc, e);
            if (joined.Count > 0) o["joined"] = Ids(joined);
        }
        catch { /* element kinds without geometry joins */ }
        if (e.Location is LocationCurve lc)
        {
            // Wall and beam end joins are not geometry joins: read them from the location curve.
            var atEnds = new List<ElementId>();
            for (var end = 0; end < 2; end++)
            {
                try { atEnds.AddRange(lc.get_ElementsAtJoin(end).Cast<Element>().Where(x => x.Id != e.Id).Select(x => x.Id)); }
                catch { /* not joinable */ }
            }
            if (atEnds.Count > 0) o["joinedAtEnds"] = Ids(atEnds.Distinct().ToList());
        }
        if (e.GroupId != ElementId.InvalidElementId) o["group"] = Spec.Id(e.GroupId);
        if (e.AssemblyInstanceId != ElementId.InvalidElementId) o["assembly"] = Spec.Id(e.AssemblyInstanceId);
        if (e is Group g) o["members"] = Ids(g.GetMemberIds());
        if (e.LevelId != ElementId.InvalidElementId) o["level"] = doc.GetElement(e.LevelId)?.Name;
        return CortexResult<object>.Ok(o);
    }

    private static JToken Ids(ICollection<ElementId> ids)
    {
        var list = ids.Select(Spec.Id).ToList();
        if (list.Count <= 50) return new JArray(list);
        return new JObject { ["ids"] = new JArray(list.Take(50)), ["count"] = list.Count, ["omitted"] = list.Count - 50 };
    }

    private static CortexResult<object> Boxes(Document doc, JObject input)
    {
        var ids = Spec.Ids(input["elementIds"]);
        if (ids.Count == 0) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "elementIds required");
        var rows = new JArray();
        foreach (var id in ids.Take(100))
        {
            var box = doc.GetElement(ToolHelpers.ToElementId(id))?.get_BoundingBox(null);
            rows.Add(box == null
                ? new JObject { ["id"] = id, ["error"] = "no bounding box" }
                : new JObject
                {
                    ["id"] = id,
                    ["min"] = new JArray(Spec.ToMm(box.Min)),
                    ["max"] = new JArray(Spec.ToMm(box.Max)),
                    ["center"] = new JArray(Spec.ToMm((box.Min + box.Max) / 2))
                });
        }
        var result = new JObject { ["boxes"] = rows };
        if (ids.Count > 100) result["omitted"] = ids.Count - 100;
        return CortexResult<object>.Ok(result);
    }
}
