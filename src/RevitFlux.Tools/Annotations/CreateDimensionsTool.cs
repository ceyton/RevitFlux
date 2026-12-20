using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Packages;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Core.Workflows;
using RevitFlux.Tools.Utilities;
using RevitFlux.Tools.Views;

namespace RevitFlux.Tools.Annotations;

/// <summary>
/// Creates linear dimensions between elements (also in links) or between points, and says which
/// of the new dimensions the view does not show, and why.
/// </summary>
[ToolSafety(false, false)]
public class CreateDimensionsTool : ICortexTool
{
    public string Name => "create_dimensions";
    public string Category => "Annotations";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Creates linear dimensions between elements (elementIds, also in a link) or points, and reports the ones the view does not show. (Radial/diameter/angular dimensions are not available: the Revit API exposes them only via the Family editor's FamilyItemFactory, not in a project document.)";

    /// <summary>A dimension that was made, and what it hangs on.</summary>
    private sealed class Made
    {
        public Dimension Dimension = null!;
        public View View = null!;
        public List<ElementId> Anchors = new List<ElementId>();
        public List<XYZ> Points = new List<XYZ>();
    }

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                "No active document in session");

        var dimensions = input["dimensions"] as JArray;
        if (dimensions == null || dimensions.Count == 0)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                "dimensions array is required",
                suggestion: "Provide {\"dimensions\": [{\"startPoint\": {\"x\":0,\"y\":0,\"z\":0}, \"endPoint\": {\"x\":1000,\"y\":0,\"z\":0}}]}");

        var made = new List<Made>();
        var warnings = new List<string>();

        using var tx = new Transaction(doc, "RevitFlux: Create Dimensions");
        var txFailures = TransactionFailureHandling.SuppressWarnings(tx);
        tx.Start();

        try
        {
            for (var i = 0; i < dimensions.Count; i++)
            {
                // One dimension, one step: a refused one leaves no anchor lines behind.
                using var one = new SubTransaction(doc);
                one.Start();
                try
                {
                    if (dimensions[i] is not JObject spec) throw new InvalidOperationException("each dimension must be an object");
                    made.Add(Create(doc, spec));
                    one.Commit();
                }
                catch (Exception ex)
                {
                    one.RollBack();
                    warnings.Add($"Dimension {i + 1} not created: {ex.Message}");
                }
            }
            if (tx.Commit() != TransactionStatus.Committed)
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                    $"Revit rolled back the transaction: {TransactionFailureHandling.Describe(txFailures)}",
                    suggestion: "Fix the reported model errors and retry.");
        }
        catch
        {
            if (tx.GetStatus() == TransactionStatus.Started) tx.RollBack();
            throw;
        }

        // Revit may delete a dimension while it commits, when it cannot use a reference after all.
        foreach (var gone in made.Where(m => !m.Dimension.IsValidObject).ToList())
        {
            made.Remove(gone);
            warnings.Add("Revit deleted a new dimension again: its references were not usable in this view");
        }

        var hidden = made.Select(m => (Id: Spec.Id(m.Dimension.Id), Reasons: WhyHidden(doc, m))).Where(h => h.Reasons.Count > 0).ToList();
        return ToolHelpers.OkLean(new
        {
            success = warnings.Count > 0 ? false : (bool?)null,
            outcome = warnings.Count == 0 ? null : made.Count > 0 ? "partial" : "failed",
            createdCount = made.Count,
            createdDimensionIds = made.Select(m => Spec.Id(m.Dimension.Id)).ToList(),
            values = made.Select(m => Value(m.Dimension)).ToList(),
            notVisible = hidden.Count > 0 ? hidden.Select(h => new { id = h.Id, reasons = h.Reasons }).ToList() : null,
            warnings
        });
    }

    private static Made Create(Document doc, JObject spec)
    {
        var viewId = spec["viewId"]?.Value<long>() ?? -1;
        var view = (viewId > 0 ? doc.GetElement(ToolHelpers.ToElementId(viewId)) as View : doc.ActiveView)
            ?? throw new InvalidOperationException($"no view with id {viewId}");

        var made = new Made { View = view };
        var targets = Targets(doc, view, spec);
        if (targets.Count > 0) BetweenElements(doc, view, targets, spec, made);
        else if (Points(view, spec) is { Count: >= 2 } points) BetweenPoints(doc, view, points, spec, made);
        else throw new InvalidOperationException("give elementIds (2 or more), startPoint and endPoint, or points (2 or more)");

        var styleId = spec["dimensionStyleId"]?.Value<long>() ?? -1;
        if (styleId > 0)
            made.Dimension.DimensionType = doc.GetElement(ToolHelpers.ToElementId(styleId)) as DimensionType
                ?? throw new InvalidOperationException($"{styleId} is not a dimension type");
        return made;
    }

    // ── between elements ───────────────────────────────────────────────────

    /// <summary>elementIds (or referenceIds), or elements:[{id, linkInstanceId?, face?}] to mix models and faces.</summary>
    private static List<DimensionTarget> Targets(Document doc, View view, JObject spec)
    {
        var rows = (spec["elements"] as JArray)?.OfType<JObject>().ToList()
            ?? ((spec["elementIds"] ?? spec["referenceIds"]) as JArray)?.Select(id => new JObject { ["id"] = id }).ToList()
            ?? new List<JObject>();

        var targets = new List<DimensionTarget>();
        foreach (var row in rows)
        {
            var id = row["id"]?.Value<long>() ?? throw new InvalidOperationException("each of elements needs an id");
            var face = ((row["face"] ?? spec["face"])?.Value<string>() ?? "near").ToLowerInvariant();
            if (!DimensionFaces.Names.Contains(face))
                throw new InvalidOperationException($"face '{face}': use {string.Join(", ", DimensionFaces.Names)}");

            RevitLinkInstance? link = null;
            var source = doc;
            if ((row["linkInstanceId"] ?? spec["linkInstanceId"])?.Value<long?>() is long linkId && linkId > 0)
            {
                link = doc.GetElement(ToolHelpers.ToElementId(linkId)) as RevitLinkInstance;
                source = link?.GetLinkDocument() ?? throw new InvalidOperationException($"{linkId} is not a loaded Revit link");
            }
            var element = source.GetElement(ToolHelpers.ToElementId(id))
                ?? throw new InvalidOperationException($"element {id} not found" + (link == null ? "" : " in that link"));
            targets.Add(new DimensionTarget(view, element, link, face));
        }
        return targets;
    }

    private static void BetweenElements(Document doc, View view, List<DimensionTarget> targets, JObject spec, Made made)
    {
        foreach (var t in targets.Where(t => t.Planes.Count == 0))
            throw new InvalidOperationException(t.Face == "near" || t.Face == "far" || t.Face == "both"
                ? $"element {t.Id} has no flat face across this view to dimension to"
                : $"element {t.Id} has no {t.Face} reference across this view (center is for family instances, exterior and interior for walls)");

        P2 across = targets[targets.Count - 1].Center - targets[0].Center;
        var wanted = spec["direction"]?.Value<string>();
        if (wanted != null)
            across = wanted == "right" ? new P2(1, 0) : wanted == "up" ? new P2(0, 1)
                : throw new InvalidOperationException("direction must be right or up");
        var normals = targets.Select(t => (IReadOnlyList<P2>)t.Planes.Select(p => p.Normal).ToList()).ToList();
        var direction = DimensionFaces.Direction(across, normals)
            ?? throw new InvalidOperationException("these elements have no parallel faces in this view; dimension between points instead");
        if (wanted != null && !DimensionFaces.IsParallel(direction, across))
            throw new InvalidOperationException($"these elements have no faces across the direction {wanted}");

        double Along(P2 p) => p.X * direction.X + p.Y * direction.Y;
        var picked = new List<(DimensionTarget Target, DimensionPlane Plane, double Offset)>();
        for (var i = 0; i < targets.Count; i++)
        {
            var t = targets[i];
            var planes = t.Planes.Where(p => DimensionFaces.IsParallel(p.Normal, direction)).ToList();
            if (planes.Any(p => p.Named)) planes = planes.Where(p => p.Named).ToList();
            var offsets = planes.Select(p => Along(p.Point)).ToList();
            var other = targets[i == 0 ? targets.Count - 1 : 0];
            foreach (var index in DimensionFaces.Pick(offsets, Along(other.Center), t.Face))
                if (picked.All(p => Math.Abs(p.Offset - offsets[index]) > 0.5)) picked.Add((t, planes[index], offsets[index]));
        }
        if (picked.Count < 2)
            throw new InvalidOperationException("the chosen faces lie on one line, so there is nothing to measure; try face far or both");

        var line = DimensionLine(view, spec, direction, picked.Min(p => p.Offset), picked.Max(p => p.Offset), targets);
        made.Dimension = NewDimension(doc, view, line, plain => picked.Select(p => p.Target.InHost(doc, p.Plane.Reference, plain)),
            targets.Any(t => t.Link != null));
        made.Anchors.AddRange(targets.Select(t => t.Link?.Id ?? t.Element.Id).Distinct());
    }

    /// <summary>Along the direction, through linePoint, or 10 mm on paper beside the elements.</summary>
    private static Line DimensionLine(View view, JObject spec, P2 direction, double from, double to, List<DimensionTarget> targets)
    {
        var side = new P2(-direction.Y, direction.X);
        if (side.Y < -1e-9 || (Math.Abs(side.Y) < 1e-9 && side.X < 0)) side = side * -1;
        double at;
        if (spec["linePoint"] is JToken token && token.Type != JTokenType.Null)
        {
            var p = OnViewPlane(view, spec, token) - view.Origin;
            at = (p.DotProduct(view.RightDirection) * side.X + p.DotProduct(view.UpDirection) * side.Y) * Spec.Mm;
        }
        else at = targets.Average(t => t.Center.X * side.X + t.Center.Y * side.Y) + 10.0 * Math.Max(1, view.Scale);

        XYZ At(double along)
        {
            var p = direction * along + side * at;
            return view.Origin + (view.RightDirection * p.X + view.UpDirection * p.Y) / Spec.Mm;
        }
        return Line.CreateBound(At(from), At(to));
    }

    /// <summary>
    /// For links Revit's own form of the reference is tried first, then the form that works where
    /// Revit refuses the first.
    /// </summary>
    private static Dimension NewDimension(Document doc, View view, Line line, Func<bool, IEnumerable<Reference>> references, bool linked)
    {
        Dimension Try(bool plain)
        {
            var array = new ReferenceArray();
            foreach (var reference in references(plain)) array.Append(reference);
            return doc.Create.NewDimension(view, line, array)
                ?? throw new InvalidOperationException("Revit made no dimension from these references");
        }
        if (!linked) return Try(true);
        using (var first = new SubTransaction(doc))
        {
            first.Start();
            try
            {
                var dimension = Try(true);
                first.Commit();
                return dimension;
            }
            catch (Exception)
            {
                first.RollBack();
            }
        }
        return Try(false);
    }

    // ── between points ─────────────────────────────────────────────────────

    private static List<XYZ>? Points(View view, JObject spec)
    {
        var tokens = spec["points"] as JArray
            ?? (spec["startPoint"] != null && spec["endPoint"] != null ? new JArray(spec["startPoint"]!, spec["endPoint"]!) : null);
        return tokens?.Select(t => OnViewPlane(view, spec, t)).ToList();
    }

    private static void BetweenPoints(Document doc, View view, List<XYZ> points, JObject spec, Made made)
    {
        var across = points[points.Count - 1] - points[0];
        if (across.GetLength() < 1 / Spec.Mm)
            throw new InvalidOperationException("the first and last point are the same after projecting them onto the view plane");
        var dir = across.Normalize();
        var perp = view.ViewDirection.CrossProduct(dir).Normalize();

        // Revit dimensions references, not points: short detail lines across the direction carry it.
        var half = perp * (1.5 / Spec.Mm);
        var references = new ReferenceArray();
        var used = new List<double>();
        foreach (var p in points)
        {
            var offset = (p - points[0]).DotProduct(dir);
            if (used.Any(u => Math.Abs(u - offset) < 1 / Spec.Mm)) continue;
            used.Add(offset);
            var anchor = doc.Create.NewDetailCurve(view, Line.CreateBound(p - half, p + half));
            references.Append(anchor.GeometryCurve.Reference);
            made.Anchors.Add(anchor.Id);
            made.Points.Add(p);
        }

        // linePoint sets where the dimension line runs; default through the points.
        var shift = spec["linePoint"] is JToken token && token.Type != JTokenType.Null
            ? perp * (OnViewPlane(view, spec, token) - points[0]).DotProduct(perp)
            : XYZ.Zero;
        made.Dimension = doc.Create.NewDimension(view, Line.CreateBound(points[0] + shift, points[0] + shift + across), references)
            ?? throw new InvalidOperationException("Revit made no dimension between these points");
    }

    /// <summary>
    /// Points are model mm, or view mm (x right, y up from the view origin) with coords "view".
    /// Either way they are projected onto the view plane: a detail line off that plane, or anchors
    /// parallel to the dimension, made Revit reject the direction in sections and detail views.
    /// </summary>
    private static XYZ OnViewPlane(View view, JObject spec, JToken token)
    {
        var p = Spec.Point(token) ?? throw new InvalidOperationException("points are {x, y, z} or [x, y, z] in mm");
        var origin = view.Origin;
        if (string.Equals(spec["coords"]?.Value<string>(), "view", StringComparison.OrdinalIgnoreCase))
            return origin + view.RightDirection * p.X + view.UpDirection * p.Y;
        var n = view.ViewDirection;
        return p - n * (p - origin).DotProduct(n);
    }

    // ── result ─────────────────────────────────────────────────────────────

    /// <summary>What the dimension measures, as printed; several segments joined with " | ".</summary>
    private static string? Value(Dimension dimension)
    {
        try
        {
            return dimension.Segments.Size > 0
                ? string.Join(" | ", dimension.Segments.Cast<DimensionSegment>().Select(s => s.ValueString))
                : dimension.ValueString;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
    }

    /// <summary>Why the view does not show the dimension; empty when it does.</summary>
    private static List<string> WhyHidden(Document doc, Made made)
    {
        var reasons = new List<string>();
        try
        {
            var template = new ExplainVisibilityTool.TemplateControl(doc, made.View);
            reasons.AddRange(ExplainVisibilityTool.Facts(doc, made.View, made.Dimension, template).Where(f => f.Hides).Select(f => f.Detail));
            // A dimension disappears together with what it measures.
            foreach (var anchor in made.Anchors.Select(doc.GetElement).Where(e => e != null))
                reasons.AddRange(ExplainVisibilityTool.Facts(doc, made.View, anchor, template).Where(f => f.Hides)
                    .Select(f => $"what it measures ({anchor.Category?.Name} {Spec.Id(anchor.Id)}): {f.Detail}"));

            if (made.View.CropBoxActive && made.View.CropBox is BoundingBoxXYZ crop)
            {
                var plane = ViewPlane.Of(made.View);
                var inside = new Rect2(crop.Min.X * Spec.Mm, crop.Min.Y * Spec.Mm, crop.Max.X * Spec.Mm, crop.Max.Y * Spec.Mm);
                var outside = made.Points.Count(p => { var q = plane.ToView(p); return !Rect2.Around(q.X, q.Y, 0, 0).Inside(inside); });
                if (outside > 0) reasons.Add($"{outside} of its {made.Points.Count} points are outside the crop region");
                else if (made.Dimension.get_BoundingBox(made.View) is BoundingBoxXYZ box && !plane.Box(box).Overlaps(inside))
                    reasons.Add("it is outside the crop region");
            }
            if (reasons.Count == 0 && !new FilteredElementCollector(doc, made.View.Id).OfClass(typeof(Dimension)).ToElementIds().Contains(made.Dimension.Id))
                reasons.Add("Revit does not draw it in this view (explain_visibility tells more)");
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            reasons.Add("could not check: " + ex.Message);
        }
        return reasons.Distinct().ToList();
    }
}
