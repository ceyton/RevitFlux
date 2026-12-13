using System;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Views;

/// <summary>
/// Reads and sets a view's crop box in view coordinates (mm), the far clip of sections and
/// elevations, and realigns a section by moving its line.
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
        if (right != null || up != null)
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

        var marker = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Viewers)
            .WhereElementIsNotElementType().FirstOrDefault(x => x.Name == view.Name);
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
        };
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
