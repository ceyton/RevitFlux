using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Geometry;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Elements;

/// <summary>
/// Replaces or offsets the boundary sketch of floors, ceilings and roofs in place, so the
/// element keeps its id, type, parameters and hosted elements.
/// </summary>
[ToolSafety(false, false)]
public class EditSketchTool : ICortexTool
{
    public string Name => "edit_sketch";
    public string Category => "Elements";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Replace or offset the boundary sketch of floors, ceilings or roofs in place (arcs allowed); ids are kept.";

    private const double Mm = GeometryTools.Mm;

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No active document in session");
        if (doc.IsModifiable)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "A transaction is already open");

        var ids = GeometryTools.Ids(input["elementIds"]);
        var single = input["elementId"]?.Value<long>() ?? 0;
        if (single > 0 && !ids.Contains(single)) ids.Add(single);
        if (ids.Count == 0)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "elementIds required");

        var boundary = input["boundary"] as JArray;
        var offsetMm = input["offset"]?.Value<double>();
        if ((boundary == null) == (offsetMm == null))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "Give either boundary or offset",
                suggestion: "boundary: list of loops, outer first; " + Path2D.Help + " (mm). offset: mm, positive grows the element.");
        if (boundary != null && ids.Count > 1)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "boundary applies to one element; use offset for several");

        var results = new List<object>();
        string? lastError = null;
        int done = 0;
        foreach (var raw in ids)
        {
            var element = doc.GetElement(ToolHelpers.ToElementId(raw));
            double? area = null;
            var error = element == null ? "not found" : Edit(doc, element, boundary, offsetMm, out area);
            if (error == null)
            {
                done++;
                results.Add(new { id = raw, areaM2 = area });
            }
            else
            {
                lastError = error;
                results.Add(new { id = raw, error });
            }
        }

        if (done == 0 && ids.Count == 1)
            return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, lastError!,
                suggestion: "get_geometry gives the current boundary as paths.");
        return CortexResult<object>.Ok(new { edited = done, failed = ids.Count - done, elements = results });
    }

    private static string? Edit(Document doc, Element element, JArray? boundary, double? offsetMm, out double? area)
    {
        area = null;
        var sketch = element.GetDependentElements(new ElementClassFilter(typeof(Sketch)))
            .Select(doc.GetElement).OfType<Sketch>().FirstOrDefault();
        if (sketch == null) return $"{element.Category?.Name ?? "element"} has no boundary sketch";

        var plane = sketch.SketchPlane.GetPlane();
        if (Math.Abs(Math.Abs(plane.Normal.Z) - 1) > 1e-6) return "only horizontal sketches are supported";
        var z = plane.Origin.Z;

        List<CurveLoop> loops;
        try
        {
            loops = boundary != null
                ? boundary.Select((loop, i) => GeometryTools.ToLoop(loop, $"boundary[{i}]", (x, y) => new XYZ(x / Mm, y / Mm, z))).ToList()
                : Offset(sketch, offsetMm!.Value / Mm);
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
        if (loops.Count == 0) return "boundary is empty";

        var scope = new SketchEditScope(doc, "RevitFlux: Edit Sketch");
        var failures = new TransactionFailureHandling.FailureCapture();
        try
        {
            scope.Start(sketch.Id);
            using (var tx = new Transaction(doc, "RevitFlux: Sketch Boundary"))
            {
                tx.Start();
                var current = (Sketch)doc.GetElement(sketch.Id);
                foreach (var id in current.GetAllElements().Where(id => doc.GetElement(id) is CurveElement).ToList())
                    doc.Delete(id);
                foreach (var loop in loops)
                    foreach (var curve in loop)
                        doc.Create.NewModelCurve(curve, current.SketchPlane);
                tx.Commit();
            }
            scope.Commit(failures);
        }
        catch (Exception ex)
        {
            // Cancelling a scope whose Commit failed has crashed Revit: only cancel an active one.
            try { if (scope.IsActive) scope.Cancel(); } catch { }
            var detail = failures.Errors.Count > 0 ? " " + string.Join("; ", failures.Errors.Take(3)) : "";
            return $"Revit refused the sketch: {ex.Message}{detail}";
        }
        finally
        {
            scope.Dispose();
        }
        if (failures.Errors.Count > 0)
            return "Revit refused the sketch: " + string.Join("; ", failures.Errors.Take(3));

        var areaParam = element.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED);
        if (areaParam != null && areaParam.HasValue) area = Math.Round(areaParam.AsDouble() * 0.09290304, 3);
        return null;
    }

    // Positive offsets grow the element: the outer loop gets bigger and openings smaller.
    private static List<CurveLoop> Offset(Sketch sketch, double distance)
    {
        var loops = new List<List<Curve>>();
        foreach (CurveArray array in sketch.Profile)
            loops.Add(array.Cast<Curve>().ToList());
        if (loops.Count == 0) return new List<CurveLoop>();

        var areas = loops.Select(l => GeometryTools.AreaM2(l, XYZ.BasisX, XYZ.BasisY)).ToList();
        var outer = areas.IndexOf(areas.Max());
        var result = new List<CurveLoop>();
        for (var i = 0; i < loops.Count; i++)
        {
            var loop = CurveLoop.Create(loops[i]);
            var a = CurveLoop.CreateViaOffset(loop, distance, XYZ.BasisZ);
            var b = CurveLoop.CreateViaOffset(loop, -distance, XYZ.BasisZ);
            var areaA = GeometryTools.AreaM2(a, XYZ.BasisX, XYZ.BasisY);
            var areaB = GeometryTools.AreaM2(b, XYZ.BasisX, XYZ.BasisY);
            bool grow = i == outer ? distance > 0 : distance < 0;
            result.Add(grow == (areaA >= areaB) ? a : b);
        }
        return result;
    }
}
