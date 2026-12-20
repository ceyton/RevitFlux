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

namespace RevitFlux.Tools.Sheets;

/// <summary>
/// What stands where on a sheet (get), and moving it (set): viewports, their titles, schedules and
/// text. Both report what covers what and what leaves the title block.
/// </summary>
[ToolSafety(false, false)]
public class SheetLayoutTool : ICortexTool
{
    public string Name => "sheet_layout";
    public string Category => "Sheets";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Read or change the layout of a sheet: place, type, rotation and title of viewports, schedules and text; reports overlaps.";

    private const double Mm = Spec.Mm;
    private const int MaxOverlaps = 60;

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No active document in session");

        var sheetIdValue = input["sheetId"]?.Value<long>() ?? 0;
        var sheet = (sheetIdValue > 0 ? doc.GetElement(ToolHelpers.ToElementId(sheetIdValue)) : doc.ActiveView) as ViewSheet;
        if (sheet == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                sheetIdValue > 0 ? $"{sheetIdValue} is not a sheet" : "The active view is not a sheet: pass sheetId");

        var action = (input["action"]?.Value<string>() ?? "get").ToLowerInvariant();
        try
        {
            return action switch
            {
                "get" => CortexResult<object>.Ok(Describe(doc, sheet)),
                "set" => Set(doc, sheet, input["edits"] as JArray),
                _ => CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'", suggestion: "Use get or set.")
            };
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"sheet_layout failed: {ex.Message}");
        }
    }

    // ── reading ────────────────────────────────────────────────────────────

    /// <summary>Viewports, schedules and text on the sheet. The revision table belongs to the title block.</summary>
    private static List<Element> Items(Document doc, ViewSheet sheet) =>
        new FilteredElementCollector(doc, sheet.Id).WhereElementIsNotElementType()
            .Where(e => e is Viewport or TextNote or ScheduleSheetInstance { IsTitleblockRevisionSchedule: false }).ToList();

    private static string Kind(Element e) => e switch { Viewport => "viewport", ScheduleSheetInstance => "schedule", _ => "text" };

    /// <summary>Paper mm. For a viewport the drawing itself, without the empty edge Revit keeps around it.</summary>
    internal static Rect2? Box(Document doc, ViewSheet sheet, Element item)
    {
        if (item is Viewport vp && doc.GetElement(vp.ViewId) is View view) return SheetBoxes.Crop(vp, view);
        return item.get_BoundingBox(sheet) is BoundingBoxXYZ b
            ? new Rect2(b.Min.X * Mm, b.Min.Y * Mm, b.Max.X * Mm, b.Max.Y * Mm) : (Rect2?)null;
    }

    private static JObject Describe(Document doc, ViewSheet sheet)
    {
        var items = Items(doc, sheet);
        var parts = new List<SheetPart>();
        var rows = new JArray();
        foreach (var item in items)
        {
            var box = Box(doc, sheet, item);
            var title = item is Viewport v ? SheetBoxes.Label(v) : null;
            if (box is Rect2 b) parts.Add(new SheetPart(Spec.Id(item.Id), Kind(item), b));
            if (title is Rect2 t) parts.Add(new SheetPart(Spec.Id(item.Id), "title", t));
            rows.Add(JObject.FromObject(Row(doc, item, box, title)));
        }

        var blocks = new FilteredElementCollector(doc, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsNotElementType().ToList();
        var reply = new JObject
        {
            ["sheetId"] = Spec.Id(sheet.Id),
            ["sheetNumber"] = sheet.SheetNumber,
            ["items"] = rows
        };
        var overlaps = SheetLayout.Overlaps(parts);
        reply["overlaps"] = Spec.Capped("pairs", overlaps.Select(o => new
        {
            a = o.A.Id, aKind = o.A.Kind, b = o.B.Id, bKind = o.B.Kind, size = new[] { o.Width, o.Height }
        }).ToList(), MaxOverlaps);

        if (blocks.Count > 0 && blocks[0].get_BoundingBox(sheet) is BoundingBoxXYZ frame)
        {
            var block = new Rect2(frame.Min.X * Mm, frame.Min.Y * Mm, frame.Max.X * Mm, frame.Max.Y * Mm);
            reply["titleBlock"] = new JObject { ["id"] = Spec.Id(blocks[0].Id), ["box"] = Numbers(block) };
            var outside = SheetLayout.Outside(parts, block);
            if (outside.Count > 0)
                reply["outsideTitleBlock"] = new JArray(outside.Select(p => new JObject { ["id"] = p.Id, ["kind"] = p.Kind }));
        }
        else reply["note"] = "No title block on this sheet, so the edges are not checked.";
        return reply;
    }

    /// <summary>One row per item, with the same keys in every row.</summary>
    private static Dictionary<string, object?> Row(Document doc, Element item, Rect2? box, Rect2? title)
    {
        var vp = item as Viewport;
        var schedule = item as ScheduleSheetInstance;
        var shown = vp?.ViewId ?? schedule?.ScheduleId;
        return new Dictionary<string, object?>
        {
            ["id"] = Spec.Id(item.Id),
            ["kind"] = Kind(item),
            ["name"] = shown != null ? doc.GetElement(shown)?.Name : Short((item as TextNote)?.Text),
            ["viewId"] = shown != null ? Spec.Id(shown) : (long?)null,
            ["type"] = schedule != null ? null : doc.GetElement(item.GetTypeId())?.Name,
            ["box"] = box is Rect2 b ? Numbers(b) : null,
            ["center"] = box is Rect2 c ? new JArray(Round((c.MinX + c.MaxX) / 2), Round((c.MinY + c.MaxY) / 2)) : null,
            ["rotation"] = (vp?.Rotation ?? schedule?.Rotation)?.ToString().ToLowerInvariant(),
            ["titleBox"] = title is Rect2 t ? Numbers(t) : null,
            ["titleOffset"] = vp != null ? new JArray(Round(vp.LabelOffset.X * Mm), Round(vp.LabelOffset.Y * Mm)) : null,
            ["titleLine"] = vp != null ? Round(vp.LabelLineLength * Mm) : (double?)null,
            ["pinned"] = item.Pinned
        };
    }

    private static JArray Numbers(Rect2 b) => new JArray(Round(b.MinX), Round(b.MinY), Round(b.MaxX), Round(b.MaxY));
    private static double Round(double value) => Math.Round(value, 1);

    private static string? Short(string? text)
    {
        text = text?.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text != null && text.Length > 60 ? text.Substring(0, 60) + "..." : text;
    }

    // ── changing ───────────────────────────────────────────────────────────

    private static CortexResult<object> Set(Document doc, ViewSheet sheet, JArray? edits)
    {
        if (edits == null || edits.Count == 0 || edits.Any(e => e is not JObject || e["id"] == null))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "set needs edits",
                suggestion: "edits:[{id, center:[x,y] or topLeft:[x,y], typeId, rotation, titleOffset:[x,y], titleLine}]");

        var items = Items(doc, sheet);
        var failed = new List<object>();
        var changed = 0;
        using (var tx = new Transaction(doc, "RevitFlux: Sheet layout"))
        {
            var failures = TransactionFailureHandling.SuppressWarnings(tx);
            tx.Start();
            foreach (var edit in edits.Cast<JObject>())
            {
                var id = edit["id"]!.Value<long>();
                using var one = new SubTransaction(doc);
                one.Start();
                try
                {
                    var item = items.FirstOrDefault(i => Spec.Id(i.Id) == id)
                        ?? throw new InvalidOperationException("no viewport, schedule or text with this id on the sheet");
                    Apply(doc, sheet, item, edit);
                    one.Commit();
                    changed++;
                }
                catch (Exception ex)
                {
                    one.RollBack();
                    failed.Add(new { id, reason = ex.Message });
                }
            }
            if (changed == 0)
            {
                tx.RollBack();
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "Nothing was changed",
                    context: new Dictionary<string, object> { ["failed"] = failed });
            }
            if (tx.Commit() != TransactionStatus.Committed)
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                    $"Revit rolled back the change: {TransactionFailureHandling.Describe(failures)}");
        }

        var reply = Describe(doc, sheet);
        reply["changed"] = changed;
        if (failed.Count > 0)
        {
            reply["success"] = false;
            reply["outcome"] = "partial";
            reply["failed"] = JArray.FromObject(failed);
        }
        return CortexResult<object>.Ok(reply);
    }

    private static void Apply(Document doc, ViewSheet sheet, Element item, JObject edit)
    {
        if (item.Pinned) throw new InvalidOperationException("is pinned: unpin it first");
        var center = Pair(edit, "center");
        var topLeft = Pair(edit, "topLeft");
        if (center != null && topLeft != null) throw new InvalidOperationException("give center or topLeft, not both");

        // Type, rotation and title first: they change the size, and the place is meant for the result.
        if (edit["typeId"]?.Value<long?>() is long typeId)
        {
            var type = ToolHelpers.ToElementId(typeId);
            if (item is ScheduleSheetInstance || !item.IsValidType(type)) throw new InvalidOperationException($"{typeId} is not a type for this {Kind(item)}");
            item.ChangeTypeId(type);
        }
        if (edit["rotation"]?.Value<string>() is string rotation)
        {
            var turn = rotation.ToLowerInvariant() switch
            {
                "none" => ViewportRotation.None,
                "clockwise" => ViewportRotation.Clockwise,
                "counterclockwise" => ViewportRotation.Counterclockwise,
                _ => throw new InvalidOperationException("rotation must be none, clockwise or counterclockwise")
            };
            if (item is Viewport v) v.Rotation = turn;
            else if (item is ScheduleSheetInstance s) s.Rotation = turn;
            else throw new InvalidOperationException("text cannot be rotated here");
        }
        var titleOffset = Pair(edit, "titleOffset");
        var titleLine = edit["titleLine"]?.Value<double?>();
        if (titleOffset != null || titleLine != null)
        {
            if (item is not Viewport vp) throw new InvalidOperationException("only viewports have a title");
            if (titleOffset != null) vp.LabelOffset = new XYZ(titleOffset.Value.X / Mm, titleOffset.Value.Y / Mm, 0);
            if (titleLine != null) vp.LabelLineLength = titleLine.Value / Mm;
        }
        if ((center ?? topLeft) is (double X, double Y) to)
        {
            doc.Regenerate();
            MoveTo(doc, sheet, item, to.X, to.Y, topLeft != null);
        }
    }

    /// <summary>Moves an item so the centre or the top left corner of its box comes to a point (paper mm).</summary>
    internal static void MoveTo(Document doc, ViewSheet sheet, Element item, double x, double y, bool topLeft)
    {
        var box = Box(doc, sheet, item) ?? throw new InvalidOperationException("Revit gives no size for it on this sheet");
        var (dx, dy) = SheetLayout.Move(box, x, y, topLeft);
        var delta = new XYZ(dx / Mm, dy / Mm, 0);
        if (item is Viewport vp) vp.SetBoxCenter(vp.GetBoxCenter() + delta);
        else if (item is ScheduleSheetInstance schedule) schedule.Point += delta;
        else ElementTransformUtils.MoveElement(doc, item.Id, delta);
    }

    private static (double X, double Y)? Pair(JObject edit, string key)
    {
        if (edit[key] == null || edit[key]!.Type == JTokenType.Null) return null;
        return edit[key] is JArray { Count: 2 } a ? (a[0].Value<double>(), a[1].Value<double>())
            : throw new InvalidOperationException($"{key} must be [x, y] in paper mm");
    }
}
