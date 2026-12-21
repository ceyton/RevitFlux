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
/// How long grids and levels are drawn in one view, and on which side their heads are. Changes
/// stay in that view (2D extents); the grids and levels themselves do not move.
/// </summary>
[ToolSafety(false, false)]
public class DatumExtentsTool : ICortexTool
{
    public string Name => "datum_extents";
    public string Category => "Views";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Length and heads of grids and levels in one view: get, set (range, margin, stub, bubbles, reset) or copy to parallel views.";

    private static readonly DatumEnds[] Ends = { DatumEnds.End0, DatumEnds.End1 };
    private static readonly string[] Sides = { "left", "right", "top", "bottom", "both", "none" };

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No active document in session");

        var viewIdValue = input["viewId"]?.Value<long>() ?? 0;
        var view = viewIdValue > 0 ? doc.GetElement(ToolHelpers.ToElementId(viewIdValue)) as View : doc.ActiveView;
        if (view == null || view.IsTemplate || view is ViewSheet || view.ViewType is ViewType.Schedule or ViewType.Legend or ViewType.DraftingView)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "viewId must be a plan, section or elevation");

        var action = (input["action"]?.Value<string>() ?? "get").ToLowerInvariant();
        try
        {
            var datums = Datums(doc, view, input, out var error);
            if (error != null) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, error);
            switch (action)
            {
                case "get": return Reply(view, datums, new List<object>(), datums.Count);
                case "set": return Set(doc, view, datums, input);
                case "copy": return Copy(doc, view, datums, Spec.Ids(input["toViewIds"]));
                default:
                    return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'", suggestion: "Use get, set or copy.");
            }
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"datum_extents failed: {ex.Message}");
        }
    }

    /// <summary>The given grids and levels, or every one the view shows.</summary>
    private static List<DatumPlane> Datums(Document doc, View view, JObject input, out string? error)
    {
        error = null;
        var ids = Spec.Ids(input["datumIds"]);
        if (ids.Count > 0)
        {
            var given = ids.Select(id => doc.GetElement(ToolHelpers.ToElementId(id))).ToList();
            var wrong = ids.Where((id, i) => given[i] is not (Grid or Level)).ToList();
            if (wrong.Count > 0) error = $"not a grid or level of this model: {string.Join(", ", wrong)} (grids in a link cannot be changed from here)";
            return given.OfType<DatumPlane>().ToList();
        }
        var kind = (input["kind"]?.Value<string>() ?? "both").ToLowerInvariant();
        if (kind is not ("grids" or "levels" or "both")) error = "kind must be grids, levels or both";
        var shown = new List<DatumPlane>();
        if (kind != "levels") shown.AddRange(new FilteredElementCollector(doc, view.Id).OfClass(typeof(Grid)).Cast<DatumPlane>());
        if (kind != "grids") shown.AddRange(new FilteredElementCollector(doc, view.Id).OfClass(typeof(Level)).Cast<DatumPlane>());
        return shown;
    }

    private static CortexResult<object> Set(Document doc, View view, List<DatumPlane> datums, JObject input)
    {
        var range = input["range"] as JArray;
        var margin = input["margin"]?.Value<double?>();
        var stub = input["stub"] as JObject;
        var reset = input["reset"]?.Value<bool>() == true;
        var bubbles = input["bubbles"]?.Value<string>()?.ToLowerInvariant();
        var ways = new[] { range != null, margin != null, stub != null, reset }.Count(w => w);
        if (ways > 1 || (ways == 0 && bubbles == null))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "Give one of range, margin, stub or reset, and/or bubbles");
        if (range != null && range.Count != 2)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "range must be [from, to] in view mm");
        if (bubbles != null && !Sides.Contains(bubbles))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"bubbles must be {string.Join(", ", Sides)}");
        var side = stub?["side"]?.Value<string>()?.ToLowerInvariant();
        var length = stub?["length"]?.Value<double>() ?? 0;
        if (stub != null && (side is not ("left" or "right" or "top" or "bottom") || length < 1))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "stub needs side (left, right, top, bottom) and length in mm");
        if ((margin != null || stub != null) && !view.CropBoxActive)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "margin and stub need a view with an active crop",
                suggestion: "Turn the crop on with view_crop, or use range.");

        var crop = view.CropBox;
        var cropBox = new Rect2(crop.Min.X * Spec.Mm, crop.Min.Y * Spec.Mm, crop.Max.X * Spec.Mm, crop.Max.Y * Spec.Mm);
        var plane = ViewPlane.Of(view);
        var skipped = new List<object>();
        var changed = new List<DatumPlane>();
        void Skip(DatumPlane d, string reason) => skipped.Add(new { id = Spec.Id(d.Id), name = d.Name, reason });

        using var tx = new Transaction(doc, "RevitFlux: Grid and level extents");
        var failures = TransactionFailureHandling.SuppressWarnings(tx);
        tx.Start();

        var usable = new List<DatumPlane>();
        foreach (var d in datums)
            if (d.CanBeVisibleInView(view)) usable.Add(d);
            else Skip(d, "cannot be shown in this view (it does not stand upright on it)");

        // The view's own line only exists once the ends are 2D and the model is regenerated. One
        // regeneration for all of them: it is the slow part in a large model.
        var was3D = new HashSet<ElementId>();
        var drawn = new Dictionary<ElementId, Line>();
        if (ways > 0 && !reset)
        {
            foreach (var d in usable)
                foreach (var end in Ends.Where(e => d.GetDatumExtentTypeInView(e, view) == DatumExtentType.Model))
                {
                    d.SetDatumExtentType(end, view, DatumExtentType.ViewSpecific);
                    was3D.Add(d.Id);
                }
            if (was3D.Count > 0) doc.Regenerate();
        }

        foreach (var d in usable)
        {
            using var one = new SubTransaction(doc);
            one.Start();
            try
            {
                if (reset)
                    foreach (var end in Ends) d.SetDatumExtentType(end, view, DatumExtentType.Model);
                else if (ways > 0)
                    drawn[d.Id] = SetLine(doc, view, d, plane, line => range != null ? (range[0].Value<double>(), range[1].Value<double>())
                        : margin != null ? line.Across(cropBox, margin.Value)
                        : line.Stub(cropBox, side!, length, stub!["gap"]?.Value<double>() ?? 0)
                            ?? throw new InvalidOperationException($"does not run to the {side} of this view"));
                if (bubbles != null) SetBubbles(view, d, plane, bubbles);
                one.Commit();
                changed.Add(d);
            }
            catch (Exception ex)
            {
                one.RollBack();
                if (was3D.Contains(d.Id))
                    foreach (var end in Ends) d.SetDatumExtentType(end, view, DatumExtentType.Model);
                Skip(d, ex.Message);
            }
        }

        if (changed.Count == 0)
        {
            tx.RollBack();
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, datums.Count == 0 ? "The view shows no grids or levels" : "No grid or level was changed",
                context: new Dictionary<string, object> { ["skipped"] = skipped });
        }
        if (tx.Commit() != TransactionStatus.Committed)
            return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, $"Revit rolled back the change: {TransactionFailureHandling.Describe(failures)}");
        return Reply(view, changed, skipped, changed.Count, drawn);
    }

    private static Line SetLine(Document doc, View view, DatumPlane datum, ViewPlane plane, Func<DatumLine, (double From, double To)> where)
    {
        var curve = Own(view, datum);
        if (curve == null)
        {
            // Ends that are 2D without a line of their own: go back to 3D and start over.
            foreach (var type in new[] { DatumExtentType.Model, DatumExtentType.ViewSpecific })
            {
                foreach (var end in Ends) datum.SetDatumExtentType(end, view, type);
                doc.Regenerate();
            }
            curve = Own(view, datum) ?? throw new InvalidOperationException("Revit gives no line for it in this view");
        }
        if (curve is not Line line) throw new InvalidOperationException("is curved: only straight grids can be set to a range");

        var start = line.GetEndPoint(0);
        var along = line.GetEndPoint(1) - start;
        var drawn = new DatumLine(plane.ToView(start), plane.ToView(line.GetEndPoint(1)));
        var (from, to) = where(drawn);
        var parts = drawn.Parts(from, to) ?? throw new InvalidOperationException("the new length is shorter than 1 mm");
        // Points on the line Revit gave, in its direction: anything else is refused as not coincident.
        var set = Line.CreateBound(start + along * parts.T0, start + along * parts.T1);
        datum.SetCurveInView(DatumExtentType.ViewSpecific, view, set);
        return set;
    }

    private static Curve? Own(View view, DatumPlane datum) =>
        datum.GetCurvesInView(DatumExtentType.ViewSpecific, view)?.FirstOrDefault();

    /// <summary>The line as drawn now: the view's own when an end is 2D, else the model's.</summary>
    private static Curve? Drawn(View view, DatumPlane datum) =>
        (Ends.Any(e => datum.GetDatumExtentTypeInView(e, view) == DatumExtentType.ViewSpecific) ? Own(view, datum) : null)
        ?? datum.GetCurvesInView(DatumExtentType.Model, view)?.FirstOrDefault();

    private static void SetBubbles(View view, DatumPlane datum, ViewPlane plane, string side)
    {
        var curve = Drawn(view, datum) ?? throw new InvalidOperationException("Revit gives no line for it in this view");
        var line = new DatumLine(plane.ToView(curve.GetEndPoint(0)), plane.ToView(curve.GetEndPoint(1)));
        var on = line.Bubbles(side) ?? throw new InvalidOperationException($"has no end at the {side} of this view");
        void Show(DatumEnds end, bool show)
        {
            if (show) datum.ShowBubbleInView(end, view);
            else datum.HideBubbleInView(end, view);
        }
        Show(DatumEnds.End0, on.Start);
        Show(DatumEnds.End1, on.End);
    }

    private static CortexResult<object> Copy(Document doc, View view, List<DatumPlane> datums, List<long> toViewIds)
    {
        if (toViewIds.Count == 0)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "copy needs toViewIds");
        var skipped = new List<object>();
        var changed = new List<DatumPlane>();
        using var tx = new Transaction(doc, "RevitFlux: Copy grid and level extents");
        var failures = TransactionFailureHandling.SuppressWarnings(tx);
        tx.Start();
        foreach (var d in datums)
        {
            var possible = d.CanBeVisibleInView(view) ? d.GetPropagationViews(view) : new HashSet<ElementId>();
            var targets = toViewIds.Select(ToolHelpers.ToElementId).ToList();
            var fit = new HashSet<ElementId>(targets.Where(possible.Contains));
            var rest = targets.Where(t => !fit.Contains(t)).Select(Spec.Id).ToList();
            if (rest.Count > 0) skipped.Add(new { id = Spec.Id(d.Id), name = d.Name, reason = $"cannot be copied to view {string.Join(", ", rest)}: not parallel to this one, or it does not show there" });
            if (fit.Count == 0) continue;
            d.PropagateToViews(view, fit);
            changed.Add(d);
        }
        if (changed.Count == 0)
        {
            tx.RollBack();
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "Nothing could be copied",
                context: new Dictionary<string, object> { ["skipped"] = skipped });
        }
        if (tx.Commit() != TransactionStatus.Committed)
            return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, $"Revit rolled back the change: {TransactionFailureHandling.Describe(failures)}");
        return Reply(view, changed, skipped, changed.Count);
    }

    private static CortexResult<object> Reply(View view, List<DatumPlane> datums, List<object> skipped, int count, Dictionary<ElementId, Line>? drawn = null)
    {
        var plane = ViewPlane.Of(view);
        var rows = datums.Select(d => Row(view, plane, d, drawn != null && drawn.TryGetValue(d.Id, out var l) ? l : null)).ToList();
        return ToolHelpers.OkLean(new
        {
            success = skipped.Count > 0 ? false : (bool?)null,
            outcome = skipped.Count > 0 ? "partial" : null,
            viewId = Spec.Id(view.Id),
            count,
            datums = rows,
            note = rows.Any(r => r["extent"] is string x && x != "3D" && r["start"] == null)
                ? "No start and end: Revit gives no line for a grid or level drawn wholly outside the crop" : null,
            skipped = skipped.Count > 0 ? skipped : null
        });
    }

    /// <summary>One row per grid or level, with the same keys in every row.</summary>
    private static Dictionary<string, object?> Row(View view, ViewPlane plane, DatumPlane datum, Line? set)
    {
        var row = new Dictionary<string, object?>
        {
            ["id"] = Spec.Id(datum.Id), ["name"] = datum.Name, ["kind"] = datum is Grid ? "grid" : "level",
            ["start"] = null, ["end"] = null, ["extent"] = null, ["bubbles"] = null
        };
        if (!datum.CanBeVisibleInView(view)) return row;
        var own = Ends.Count(e => datum.GetDatumExtentTypeInView(e, view) == DatumExtentType.ViewSpecific);
        row["extent"] = own == 0 ? "3D" : own == 2 ? "2D" : "2D and 3D";
        if (Drawn(view, datum) is not Curve curve || !curve.IsBound) return row;
        var line = new DatumLine(plane.ToView(curve.GetEndPoint(0)), plane.ToView(curve.GetEndPoint(1)));
        // Drawn wholly outside the crop, Revit gives no line of the view's own: the model's would be a wrong length.
        var own2D = set ?? Own(view, datum);
        if (own == 0 || own2D != null)
        {
            var shown = own == 0 ? curve : own2D!;
            row["start"] = ViewPlane.Row(plane.ToView(shown.GetEndPoint(0)));
            row["end"] = ViewPlane.Row(plane.ToView(shown.GetEndPoint(1)));
        }
        var heads = Ends.Where(e => datum.HasBubbleInView(e, view) && datum.IsBubbleVisibleInView(e, view))
            .Select(e => line.SideOf(e == DatumEnds.End1)).ToList();
        row["bubbles"] = heads.Count == 0 ? "none" : heads.Count == 2 ? "both" : heads[0];
        return row;
    }
}
