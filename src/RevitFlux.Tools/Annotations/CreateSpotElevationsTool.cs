using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Annotations;

/// <summary>
/// Places spot elevations on the top face of elements, with prefix and suffix. Revit does not
/// draw the prefix of a spot created without a leader, so spots "without a leader" get a
/// zero-length one.
/// </summary>
[ToolSafety(false, false)]
public class CreateSpotElevationsTool : ICortexTool
{
    public string Name => "create_spot_elevations";
    public string Category => "Annotations";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Place spot elevations on the top faces of elements, with prefix and suffix.";

    private const double Mm = GeometryTools.Mm;
    private const int MaxSpots = 500;

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No active document in session");

        if (input["spots"] is not JArray spots || spots.Count == 0)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "spots required: [{elementId, point:[x,y] mm, prefix?, suffix?}]");
        if (spots.Count > MaxSpots)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"At most {MaxSpots} spots per call");

        var viewIdValue = input["viewId"]?.Value<long>() ?? 0;
        var view = viewIdValue > 0 ? doc.GetElement(ToolHelpers.ToElementId(viewIdValue)) as View : doc.ActiveView;
        if (view == null || view.IsTemplate || view is ViewSheet)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "viewId must be a model view");

        var leader = input["leader"]?.Value<bool>() ?? false;
        var defaultPrefix = input["prefix"]?.Value<string>();
        var defaultSuffix = input["suffix"]?.Value<string>();
        var offset = input["offset"] is JArray o && o.Count >= 2
            ? view.RightDirection * (o[0].Value<double>() / Mm) + view.UpDirection * (o[1].Value<double>() / Mm)
            : view.RightDirection * (500 / Mm) + view.UpDirection * (500 / Mm);

        var created = new List<object>();
        var failed = new List<object>();
        var texts = new List<(SpotDimension dim, string? prefix, string? suffix)>();
        try
        {
            using var tx = new Transaction(doc, "RevitFlux: Spot Elevations");
            var failures = TransactionFailureHandling.SuppressWarnings(tx);
            tx.Start();
            foreach (var spot in spots.OfType<JObject>())
            {
                var rawId = spot["elementId"]?.Value<long>() ?? 0;
                var element = doc.GetElement(ToolHelpers.ToElementId(rawId));
                var p = spot["point"] as JArray;
                if (element == null || p == null || p.Count < 2)
                {
                    failed.Add(new { elementId = rawId, reason = element == null ? "not found" : "point [x,y] mm required" });
                    continue;
                }
                var xy = new XYZ(p[0].Value<double>() / Mm, p[1].Value<double>() / Mm, 0);
                var hit = TopFace(doc, element, view, xy);
                if (hit == null)
                {
                    failed.Add(new { elementId = rawId, reason = "no top face under the point" });
                    continue;
                }
                try
                {
                    var origin = hit.Value.point;
                    // A zero-length leader keeps the prefix visible.
                    var end = leader ? origin + offset : origin;
                    var bend = leader ? origin + offset * 0.5 : origin;
                    var dim = doc.Create.NewSpotElevation(view, hit.Value.reference, origin, bend, end, origin, true);
                    texts.Add((dim, spot["prefix"]?.Value<string>() ?? defaultPrefix, spot["suffix"]?.Value<string>() ?? defaultSuffix));
                    created.Add(new
                    {
                        id = ToolHelpers.GetElementIdValue(dim.Id), elementId = rawId,
                        z = Math.Round(origin.Z * Mm, 1),
                    });
                }
                catch (Exception ex)
                {
                    failed.Add(new { elementId = rawId, reason = ex.Message });
                }
            }
            // Before the first regeneration the prefix parameter is reset by Revit, and the
            // Prefix property crashes Revit 2026 (DimSegValue.getTextFields). Regenerate first.
            if (texts.Any(t => t.prefix != null || t.suffix != null))
            {
                doc.Regenerate();
                foreach (var (dim, prefix, suffix) in texts)
                {
                    if (prefix != null) dim.Prefix = prefix;
                    if (suffix != null) dim.Suffix = suffix;
                }
            }
            if (tx.Commit() != TransactionStatus.Committed)
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                    $"Revit rolled back the spots: {TransactionFailureHandling.Describe(failures)}");
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"create_spot_elevations failed: {ex.Message}");
        }

        return CortexResult<object>.Ok(new
        {
            created = created.Count,
            spots = created,
            failed = failed.Count > 0 ? failed : null,
        });
    }

    // The highest face under the point, facing up.
    private static (Reference reference, XYZ point)? TopFace(Document doc, Element element, View view, XYZ xy)
    {
        var faces = new List<(Reference, Face)>();
        if (element is HostObject host)
        {
            foreach (var r in HostObjectUtils.GetTopFaces(host))
                if (element.GetGeometryObjectFromReference(r) is Face f) faces.Add((r, f));
        }
        if (faces.Count == 0)
        {
            var options = new Options { ComputeReferences = true, View = view };
            foreach (var solid in Solids(element.get_Geometry(options)))
                foreach (Face f in solid.Faces)
                    if (f.Reference != null && f is PlanarFace pf && pf.FaceNormal.Z > 0.7) faces.Add((f.Reference, f));
        }

        (Reference, XYZ)? best = null;
        double bestZ = double.MinValue;
        foreach (var (reference, face) in faces)
        {
            var probe = new XYZ(xy.X, xy.Y, 0);
            // Project from far above: a point on the face below has the same x and y.
            var result = face.Project(new XYZ(xy.X, xy.Y, 1e4));
            if (result == null) continue;
            var pt = result.XYZPoint;
            if (Math.Abs(pt.X - probe.X) > 1e-3 || Math.Abs(pt.Y - probe.Y) > 1e-3) continue;
            if (pt.Z > bestZ) { bestZ = pt.Z; best = (reference, pt); }
        }
        return best;
    }

    private static IEnumerable<Solid> Solids(GeometryElement? geometry)
    {
        if (geometry == null) yield break;
        foreach (var obj in geometry)
        {
            if (obj is Solid s && s.Faces.Size > 0) yield return s;
            else if (obj is GeometryInstance gi)
                foreach (var inner in Solids(gi.GetInstanceGeometry())) yield return inner;
        }
    }
}
