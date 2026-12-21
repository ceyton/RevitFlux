using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Core.Workflows;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Views;

/// <summary>
/// Reads and sets a view's crop in view coordinates (mm): box, shape, annotation crop and, for plans,
/// rotation; the far clip of sections and elevations; and realigns a section by moving its line.
/// </summary>
[ToolSafety(false, false)]
public class ViewCropTool : ICortexTool
{
    public string Name => "view_crop";
    public string Category => "Views";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Get or set a view's crop box (view mm), far clip, and a section's line.";

    private const double Mm = GeometryTools.Mm;

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No active document in session");

        var viewIdValue = input["viewId"]?.Value<long>() ?? 0;
        var view = viewIdValue > 0 ? doc.GetElement(ToolHelpers.ToElementId(viewIdValue)) as View : doc.ActiveView;
        if (view == null || view.IsTemplate)
            return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, $"No view with id {viewIdValue}");
        if (!view.CanBePrinted || view.ViewType is ViewType.Schedule or ViewType.DrawingSheet or ViewType.Legend)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"{view.ViewType} views have no crop box");

        var action = (input["action"]?.Value<string>() ?? "get").ToLowerInvariant();
        if (action == "get") return CortexResult<object>.Ok(Describe(view));
        if (action != "set")
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'", suggestion: "Use get or set.");

        try
        {
            using var tx = new Transaction(doc, "RevitFlux: View Crop");
            var failures = TransactionFailureHandling.SuppressWarnings(tx);
            tx.Start();
            var error = Apply(doc, view, input);
            if (error != null)
            {
                tx.RollBack();
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, error);
            }
            if (tx.Commit() != TransactionStatus.Committed)
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                    $"Revit rolled back the change: {TransactionFailureHandling.Describe(failures)}");
            return CortexResult<object>.Ok(Describe(view));
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"view_crop failed: {ex.Message}");
        }
    }

    private static string? Apply(Document doc, View view, JObject input)
    {
        if (input["cropActive"] != null) view.CropBoxActive = input["cropActive"]!.Value<bool>();
        if (input["cropVisible"] != null) view.CropBoxVisible = input["cropVisible"]!.Value<bool>();

        if (input["line"] is JObject line)
        {
            if (view.ViewType != ViewType.Section)
                return "line works on sections only";
            var error = MoveSectionLine(doc, view, line);
            if (error != null) return error;
        }

        var right = Range(input["right"]);
        var up = Range(input["up"]);
        var shape = input["shape"] is JToken { Type: not JTokenType.Null } s ? s : null;
        var rotation = input["rotation"]?.Value<double?>();
        if (shape != null && (right != null || up != null)) return "Give shape, or right and up, not both";
        if (right != null || up != null || shape != null || rotation != null)
        {
            // A scope box owns the crop: setting CropBox is ignored without an error.
            var scope = ScopeBox(view);
            if (scope != null)
            {
                if (input["clearScopeBox"]?.Value<bool>() != true)
                    return $"Scope box '{scope.Value.name}' controls this crop; pass clearScopeBox=true to detach it";
                scope.Value.param.Set(ElementId.InvalidElementId);
                doc.Regenerate();
            }
        }
        // Rotation first: right, up and shape are meant in the turned view.
        if (rotation != null && Rotate(doc, view, rotation.Value) is string turnError) return turnError;
        if (right != null || up != null)
        {
            var box = view.CropBox;
            var min = box.Min;
            var max = box.Max;
            if (right != null) { min = new XYZ(right.Value.a / Mm, min.Y, min.Z); max = new XYZ(right.Value.b / Mm, max.Y, max.Z); }
            if (up != null) { min = new XYZ(min.X, up.Value.a / Mm, min.Z); max = new XYZ(max.X, up.Value.b / Mm, max.Z); }
            if (max.X - min.X < 1e-3 || max.Y - min.Y < 1e-3) return "Each range needs min < max";
            box.Min = min;
            box.Max = max;
            view.CropBox = box;
            doc.Regenerate();
            var check = view.CropBox;
            if (Math.Abs(check.Max.X - max.X) > 1e-6 || Math.Abs(check.Max.Y - max.Y) > 1e-6
                || Math.Abs(check.Min.X - min.X) > 1e-6 || Math.Abs(check.Min.Y - min.Y) > 1e-6)
                return "Revit did not take the new crop (a scope box, a template or a dependent view may control it)";
        }

        if (shape != null && SetShape(doc, view, shape) is string shapeError) return shapeError;
        if (input["annotationCrop"] is JToken { Type: not JTokenType.Null } annotation
            && SetAnnotationCrop(view, annotation) is string annotationError) return annotationError;

        if (input["farClip"] != null)
        {
            var far = view.get_Parameter(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR);
            if (far == null || far.IsReadOnly) return $"{view.ViewType} views have no far clip offset";
            far.Set(input["farClip"]!.Value<double>() / Mm);
            var clip = view.get_Parameter(BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING);
            if (clip != null && !clip.IsReadOnly && clip.AsInteger() == 0) clip.Set(1);
        }
        return null;
    }

    /// <summary>
    /// Turns a plan so that its right direction points <paramref name="degrees"/> counterclockwise from
    /// the model's X axis. The view follows its crop region element, turned around the crop's centre.
    /// </summary>
    internal static string? Rotate(Document doc, View view, double degrees)
    {
        if (view is not ViewPlan) return "rotation works on plans only; turn a section with lineStart and lineEnd";
        var a = degrees * Math.PI / 180;
        var to = new Core.Packages.P2(Math.Cos(a), Math.Sin(a));
        double Off() => ViewAim.Turn(new Core.Packages.P2(view.RightDirection.X, view.RightDirection.Y), to);
        var turn = Off();
        if (Math.Abs(turn) < 1e-7) return null;

        var active = view.CropBoxActive;
        if (!active) { view.CropBoxActive = true; doc.Regenerate(); }
        var region = CropRegion(doc, view);
        if (region == null) return "Revit has no crop region element for this view, so it cannot be turned";
        var box = view.CropBox;
        var centre = box.Transform.OfPoint((box.Min + box.Max) / 2);
        ElementTransformUtils.RotateElement(doc, region.Id, Line.CreateBound(centre, centre + XYZ.BasisZ), turn);
        doc.Regenerate();
        if (!active) view.CropBoxActive = false;
        return Math.Abs(Off()) < 1e-5 ? null
            : "Revit did not turn the view (a scope box, a template, a dependent view or 'True North' may control it)";
    }

    /// <summary>shape: corners [[right, up], ...] in view mm, or "rectangle" to go back to a plain crop.</summary>
    private static string? SetShape(Document doc, View view, JToken shape)
    {
        var manager = view.GetCropRegionShapeManager();
        if (!manager.CanHaveShape) return "This view cannot have a shaped crop";
        if (shape.Type == JTokenType.String && shape.Value<string>()!.Equals("rectangle", StringComparison.OrdinalIgnoreCase))
        {
            if (manager.ShapeSet) manager.RemoveCropRegionShape();
            return null;
        }
        if (shape is not JArray rows || rows.Any(r => r is not JArray { Count: 2 }))
            return "shape must be corners [[right, up], ...] in view mm, or \"rectangle\"";
        var corners = CropShape.Corners(rows.Select(r => new Core.Packages.P2(r[0]!.Value<double>(), r[1]!.Value<double>())).ToList(), out var problem);
        if (corners == null) return problem;
        if (manager.Split) manager.RemoveSplit();

        var plane = ViewPlane.Of(view);
        var points = corners.Select(c => plane.ToModel(c)).ToList();
        var loop = new CurveLoop();
        for (var i = 0; i < points.Count; i++) loop.Append(Line.CreateBound(points[i], points[(i + 1) % points.Count]));
        if (!manager.IsCropRegionShapeValid(loop)) return "Revit does not accept this crop shape";
        manager.SetCropShape(loop);
        view.CropBoxActive = true;
        doc.Regenerate();
        return null;
    }

    /// <summary>annotationCrop: true, false, or offsets in paper mm: one number or {left, right, top, bottom}.</summary>
    private static string? SetAnnotationCrop(View view, JToken value)
    {
        var manager = view.GetCropRegionShapeManager();
        var switchOn = view.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE);
        if (!manager.CanHaveAnnotationCrop || switchOn == null) return "This view has no annotation crop";
        var on = value.Type != JTokenType.Boolean || value.Value<bool>();
        if ((switchOn.AsInteger() == 1) != on)
        {
            if (switchOn.IsReadOnly) return "The annotation crop cannot be switched here (the view template may control it)";
            switchOn.Set(on ? 1 : 0);
        }
        if (value.Type == JTokenType.Boolean) return null;
        double? Offset(string side) => (value is JObject o ? o[side]?.Value<double?>() : value.Value<double>()) / Mm;
        if (value is not JObject && value.Type is not (JTokenType.Integer or JTokenType.Float))
            return "annotationCrop must be true, false, a number or {left, right, top, bottom} in paper mm";
        // Revit's smallest offset is 1/8 inch on paper.
        foreach (var side in new[] { "left", "right", "top", "bottom" })
            if (Offset(side) is double small && small < 1.0 / 96 - 1e-9) return $"annotationCrop {side}: Revit needs 3.2 mm or more";
        if (Offset("left") is double left) manager.LeftAnnotationCropOffset = left;
        if (Offset("right") is double right) manager.RightAnnotationCropOffset = right;
        if (Offset("top") is double top) manager.TopAnnotationCropOffset = top;
        if (Offset("bottom") is double bottom) manager.BottomAnnotationCropOffset = bottom;
        return null;
    }

    /// <summary>The element that stands for the view in the model: a section's marker, a plan's crop region.</summary>
    /// <summary>A plan's crop region: an element without a category that names the view in ID_PARAM.</summary>
    private static Element? CropRegion(Document doc, View view) => new FilteredElementCollector(doc)
        .WherePasses(new ElementParameterFilter(ParameterFilterRuleFactory.CreateEqualsRule(new ElementId(BuiltInParameter.ID_PARAM), view.Id)))
        .FirstOrDefault(x => x.Id != view.Id && x.Category == null);

    private static Element? Viewer(Document doc, View view) => new FilteredElementCollector(doc)
        .OfCategory(BuiltInCategory.OST_Viewers).WhereElementIsNotElementType().FirstOrDefault(x => x.Name == view.Name);

    // The section marker (an OST_Viewers element with the view's name) carries the line:
    // rotating and moving it moves the view. The crop width then follows the new length.
    private static string? MoveSectionLine(Document doc, View view, JObject line)
    {
        var s = Point(line["start"]);
        var e = Point(line["end"]);
        if (s == null || e == null) return "line needs start and end as [x, y] in mm";
        var newStart = new XYZ(s[0] / Mm, s[1] / Mm, 0);
        var newEnd = new XYZ(e[0] / Mm, e[1] / Mm, 0);
        var length = (newEnd - newStart).GetLength();
        if (length < 1e-3) return "line start and end are the same point";

        var marker = Viewer(doc, view);
        if (marker == null) return "Section marker not found";

        var (oldStart, oldEnd) = SectionLine(view);
        var flatStart = new XYZ(oldStart.X, oldStart.Y, 0);
        var oldDir = (new XYZ(oldEnd.X, oldEnd.Y, 0) - flatStart).Normalize();
        var newDir = (newEnd - newStart).Normalize();
        var angle = Math.Atan2(oldDir.X * newDir.Y - oldDir.Y * newDir.X, oldDir.DotProduct(newDir));
        if (Math.Abs(angle) > 1e-9)
            ElementTransformUtils.RotateElement(doc, marker.Id,
                Line.CreateBound(oldStart, oldStart + XYZ.BasisZ), angle);
        var move = newStart - flatStart;
        if (move.GetLength() > 1e-9) ElementTransformUtils.MoveElement(doc, marker.Id, move);
        doc.Regenerate();

        var box = view.CropBox;
        box.Max = new XYZ(box.Min.X + length, box.Max.Y, box.Max.Z);
        view.CropBox = box;
        doc.Regenerate();
        return null;
    }

    internal static (Parameter param, string name)? ScopeBox(View view)
    {
        var p = view.get_Parameter(BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP);
        if (p == null || p.IsReadOnly) return null;
        var id = p.AsElementId();
        if (id == null || id == ElementId.InvalidElementId) return null;
        return (p, view.Document.GetElement(id)?.Name ?? "?");
    }

    // The line at the cut plane, at the height of the view origin.
    private static (XYZ start, XYZ end) SectionLine(View view)
    {
        var box = view.CropBox;
        var local = box.Transform.Inverse.OfPoint(view.Origin);
        return (box.Transform.OfPoint(new XYZ(box.Min.X, local.Y, local.Z)),
                box.Transform.OfPoint(new XYZ(box.Max.X, local.Y, local.Z)));
    }

    private static object Describe(View view)
    {
        var box = view.CropBox;
        var t = box.Transform;
        object? line = null;
        if (view.ViewType == ViewType.Section)
        {
            var (s, e) = SectionLine(view);
            line = new { start = P2(s), end = P2(e) };
        }
        var far = view.get_Parameter(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR);
        return new
        {
            viewId = ToolHelpers.GetElementIdValue(view.Id),
            view = view.Name,
            viewType = view.ViewType.ToString(),
            cropActive = view.CropBoxActive,
            cropVisible = view.CropBoxVisible,
            right = new[] { R(box.Min.X * Mm), R(box.Max.X * Mm) },
            up = new[] { R(box.Min.Y * Mm), R(box.Max.Y * Mm) },
            depth = new[] { R(box.Min.Z * Mm), R(box.Max.Z * Mm) },
            origin = P3(t.Origin),
            rightDir = D(t.BasisX),
            upDir = D(t.BasisY),
            viewDir = D(view.ViewDirection),
            farClip = far != null && far.HasValue ? R(far.AsDouble() * Mm) : (double?)null,
            scopeBox = ScopeBox(view)?.name,
            line,
            rotation = view is ViewPlan ? ViewAim.Degrees(new Core.Packages.P2(t.BasisX.X, t.BasisX.Y)) : (double?)null,
            shape = Shape(view),
            annotationCrop = AnnotationCrop(view),
        };
    }

    /// <summary>The corners of a crop that is not a rectangle.</summary>
    private static List<double[]>? Shape(View view)
    {
        try
        {
            var manager = view.GetCropRegionShapeManager();
            if (!manager.ShapeSet) return null;
            var plane = ViewPlane.Of(view);
            return manager.GetCropShape().SelectMany(l => l).Select(c => ViewPlane.Row(plane.ToView(c.GetEndPoint(0)))).ToList();
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
    }

    /// <summary>Offsets in paper mm; null when it is off.</summary>
    private static object? AnnotationCrop(View view)
    {
        try
        {
            var manager = view.GetCropRegionShapeManager();
            if (!manager.CanHaveAnnotationCrop || view.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE)?.AsInteger() != 1) return null;
            return new
            {
                left = R(manager.LeftAnnotationCropOffset * Mm), right = R(manager.RightAnnotationCropOffset * Mm),
                top = R(manager.TopAnnotationCropOffset * Mm), bottom = R(manager.BottomAnnotationCropOffset * Mm)
            };
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
    }

    private static (double a, double b)? Range(JToken? token)
    {
        if (token is not JArray a || a.Count != 2) return null;
        double x = a[0].Value<double>(), y = a[1].Value<double>();
        return (Math.Min(x, y), Math.Max(x, y));
    }

    private static double[]? Point(JToken? token) =>
        token is JArray a && a.Count >= 2 ? new[] { a[0].Value<double>(), a[1].Value<double>() } : null;

    private static double R(double v) => Math.Round(v, 1);
    private static double[] P2(XYZ p) => new[] { R(p.X * Mm), R(p.Y * Mm) };
    private static double[] P3(XYZ p) => new[] { R(p.X * Mm), R(p.Y * Mm), R(p.Z * Mm) };
    private static double[] D(XYZ v) => new[] { Math.Round(v.X, 4), Math.Round(v.Y, 4), Math.Round(v.Z, 4) };
}
