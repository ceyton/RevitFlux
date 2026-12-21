using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Packages;
using RevitFlux.Core.Workflows;
using RevitFlux.Tools.Utilities;
using RevitFlux.Tools.Views;

namespace RevitFlux.Tools.Sheets;

/// <summary>
/// Makes the sheets of one unit from a learned set, or replaces the views of sheets nobody edited, as one
/// undo step. Every view is read back and compared with the plan; anything wrong rolls the unit back.
/// </summary>
internal sealed class UnitMaker
{
    private const double Mm = Spec.Mm;
    private readonly Document _doc;
    private readonly UnitSet _set;
    private readonly List<CheckLine> _look = new List<CheckLine>();
    private readonly Dictionary<string, ElementId> _schedules = new Dictionary<string, ElementId>();

    public UnitMaker(Document doc, UnitSet set) { _doc = doc; _set = set; }

    public UnitRecord? Make(PlannedUnit plan, UnitRecord? before, out string? failure)
    {
        failure = null;
        _look.Clear();
        _schedules.Clear();
        var update = before != null;
        using var group = new TransactionGroup(_doc, $"RevitFlux: Unit {plan.Number}" + (update ? " update" : ""));
        if (group.Start() != TransactionStatus.Started) { failure = "Revit did not start the change"; return null; }
        try
        {
            var record = new UnitRecord { Unit = plan.Number, Set = _set.Name, UnitState = plan.State, MadeUtc = DateTime.UtcNow };
            if (update) foreach (var old in before!.Sheets) record.Sheets[old.Key] = old.Value;
            var touched = plan.Sheets.Where(s => !update || (s.Made != null && !s.Edited)).ToList();
            var level = UnitReader.Level(_doc, plan.Unit.Level) ?? throw new InvalidOperationException($"level '{plan.Unit.Level}' is gone");
            using (var tx = new Transaction(_doc, "Unit"))
            {
                var failures = TransactionFailureHandling.SuppressWarnings(tx);
                tx.Start();
                foreach (var sheet in touched)
                    record.Sheets[sheet.Sheet.Uid] = update ? Update(plan, sheet, level) : NewSheet(plan, sheet, level);
                if (tx.Commit() != TransactionStatus.Committed)
                    throw new InvalidOperationException("Revit refused it: " + TransactionFailureHandling.Describe(failures));
            }
            group.Assimilate();
            foreach (var sheet in touched)
            {
                var made = record.Sheets[sheet.Sheet.Uid];
                made.LeftAs = UnitReader.State(_doc, made) ?? "";
            }
            record.Look = _look.ToList();
            return record;
        }
        catch (Exception ex)
        {
            if (group.HasStarted() && !group.HasEnded()) group.RollBack();
            failure = ex.Message + " (rolled back: nothing kept for this unit)";
            return null;
        }
    }

    // ---------- sheets ----------

    private MadeSheet NewSheet(PlannedUnit plan, PlannedSheet planned, Level level)
    {
        var sample = _doc.GetElement(planned.Sheet.Uid) as ViewSheet ?? throw new InvalidOperationException($"the sample sheet {planned.Sheet.Number} is gone");
        var block = UnitReader.TitleBlock(_doc, sample);
        var sheet = ViewSheet.Create(_doc, block?.GetTypeId() ?? ElementId.InvalidElementId);
        sheet.SheetNumber = planned.Number;
        sheet.Name = planned.Name;
        Copy(sample, sheet, plan.Unit, numbers: true);
        _doc.Regenerate();
        if (block != null && UnitReader.TitleBlock(_doc, sheet) is { } own)
        {
            Copy(block, own, plan.Unit, numbers: true);
            _doc.Regenerate();
            if (block.get_BoundingBox(sample) is { } a && own.get_BoundingBox(sheet) is { } b && (a.Min - b.Min).GetLength() * Mm > 0.1)
                ElementTransformUtils.MoveElement(_doc, own.Id, new XYZ(a.Min.X - b.Min.X, a.Min.Y - b.Min.Y, 0));
        }

        var made = new MadeSheet { Uid = sheet.UniqueId, Number = planned.Number };
        var placed = new List<(PlannedItem Item, Element Element)>();
        var numbers = new List<(Viewport Port, string Number)>();
        foreach (var item in planned.Items)
        {
            if (item.Item.What == "schedule") { placed.Add((item, PlaceSchedule(plan.Unit, sheet, item, made))); continue; }
            if (item.Item.What is "text" or "symbol") { CopyDrawn(plan.Unit, sample, sheet, item); continue; }
            var view = item.Item.What switch
            {
                "legend" => SampleView(item),
                "drafting" => Named(Duplicate(SampleView(item), ViewDuplicateOption.WithDetailing), item.Name),
                _ => Named(MakeView(plan, item, level), item.Name)
            };
            if (item.Item.What != "legend")
            {
                made.Views[item.Key] = view.UniqueId;
                // The number was only added because a name must be free: the title on the sheet stays the sample's.
                if (item.Item.NamePattern == item.Item.Name + UnitNames.Added && view.get_Parameter(BuiltInParameter.VIEW_DESCRIPTION) is { IsReadOnly: false } title && string.IsNullOrEmpty(title.AsString()))
                    title.Set(item.Item.Name);
            }
            var from = _doc.GetElement(item.Item.Uids[0]) as Viewport;
            var port = PlaceView(sheet, item, view, from);
            placed.Add((item, port));
            if (from?.get_Parameter(BuiltInParameter.VIEWPORT_DETAIL_NUMBER)?.AsString() is { Length: > 0 } number) numbers.Add((port, number));
        }
        Number(numbers);
        Measure(planned, sheet, placed);
        return made;
    }

    private MadeSheet Update(PlannedUnit plan, PlannedSheet planned, Level level)
    {
        var sheet = (ViewSheet)_doc.GetElement(planned.Made!.Uid);
        var made = new MadeSheet { Uid = planned.Made.Uid, Number = planned.Made.Number, Views = new Dictionary<string, string>(planned.Made.Views) };
        var placed = new List<(PlannedItem Item, Element Element)>();
        foreach (var item in planned.Items.Where(i => i.Place != null && made.Views.ContainsKey(i.Key)))
        {
            // Nobody worked on this view: a new one takes its place, with the same name and number.
            var old = (View)_doc.GetElement(made.Views[item.Key]);
            var number = sheet.GetAllViewports().Select(_doc.GetElement).OfType<Viewport>().FirstOrDefault(v => v.ViewId == old.Id)
                ?.get_Parameter(BuiltInParameter.VIEWPORT_DETAIL_NUMBER)?.AsString();
            var name = old.Name;
            var view = MakeView(plan, item, level);
            Remove(old, sheet);
            view.Name = name;
            var port = PlaceView(sheet, item, view, _doc.GetElement(item.Item.Uids[0]) as Viewport);
            if (number is { Length: > 0 }) Number(new List<(Viewport, string)> { (port, number) });
            made.Views[item.Key] = view.UniqueId;
            placed.Add((item, port));
        }
        Measure(planned, sheet, placed);
        return made;
    }

    /// <summary>Deletes a view this tool made, and stops when something of anybody else would go with it.</summary>
    private void Remove(View view, ViewSheet sheet)
    {
        var name = view.Name;
        var others = new HashSet<ElementId>(new FilteredElementCollector(_doc).WhereElementIsNotElementType()
            .Where(e => e.Category != null && ((e is View && e.Id != view.Id) || (e.ViewSpecific && e.OwnerViewId != view.Id && e.OwnerViewId != sheet.Id)))
            .Select(e => e.Id));
        // An elevation leaves its marker behind.
        var marker = new FilteredElementCollector(_doc).OfClass(typeof(ElevationMarker)).Cast<ElevationMarker>()
            .FirstOrDefault(m => m.CurrentViewCount == 1 && Enumerable.Range(0, m.MaximumViewCount).Any(i => m.GetViewId(i) == view.Id))?.Id;
        var gone = _doc.Delete(view.Id).Count(others.Contains);
        if (marker != null && _doc.GetElement(marker) != null) gone += _doc.Delete(marker).Count(others.Contains);
        if (gone > 0) throw new InvalidOperationException($"replacing '{name}' would delete {gone} other thing(s) that depend on it");
    }

    private Viewport PlaceView(ViewSheet sheet, PlannedItem item, View view, Viewport? from)
    {
        if (!Viewport.CanAddViewToSheet(_doc, sheet.Id, view.Id)) throw new InvalidOperationException($"'{view.Name}' cannot be put on a sheet");
        double x = (item.Box.MinX + item.Box.MaxX) / 2, y = (item.Box.MinY + item.Box.MaxY) / 2;
        var port = Viewport.Create(_doc, sheet.Id, view.Id, new XYZ(x / Mm, y / Mm, 0));
        if (from != null)
        {
            if (port.IsValidType(from.GetTypeId())) port.ChangeTypeId(from.GetTypeId());
            port.Rotation = from.Rotation;
        }
        _doc.Regenerate();
        SheetLayoutTool.MoveTo(_doc, sheet, port, x, y, topLeft: false);
        if (from != null)
        {
            port.LabelOffset = from.LabelOffset;
            if (from.LabelLineLength > 0) port.LabelLineLength = from.LabelLineLength;
            // Revit measures the offset from a box that grows with marks and level heads: measure from the drawing instead.
            _doc.Regenerate();
            if (SheetBoxes.Label(from) is Rect2 title && SheetBoxes.Label(port) is Rect2 own)
            {
                var crop = SheetBoxes.Crop(port, view);
                double dx = title.MinX - item.Item.Box.MinX - (own.MinX - crop.MinX), dy = title.MinY - item.Item.Box.MinY - (own.MinY - crop.MinY);
                if (Math.Abs(dx) > 0.1 || Math.Abs(dy) > 0.1) port.LabelOffset += new XYZ(dx / Mm, dy / Mm, 0);
            }
        }
        return port;
    }

    /// <summary>The sample's detail numbers; by way of free ones, because Revit gave the new viewports numbers of its own.</summary>
    private static void Number(List<(Viewport Port, string Number)> numbers)
    {
        for (var pass = 0; pass < 2; pass++)
            for (var i = 0; i < numbers.Count; i++)
                if (numbers[i].Port.get_Parameter(BuiltInParameter.VIEWPORT_DETAIL_NUMBER) is { IsReadOnly: false } p) p.Set(pass == 0 ? $"~{i}" : numbers[i].Number);
    }

    /// <summary>What the plan could not know: real sizes of schedules and titles.</summary>
    private void Measure(PlannedSheet planned, ViewSheet sheet, List<(PlannedItem Item, Element Element)> placed)
    {
        _doc.Regenerate();
        var boxes = placed.Select(p => (p.Item, p.Element, Box: SheetLayoutTool.Box(_doc, sheet, p.Element))).ToList();
        foreach (var (item, element, box) in boxes)
        {
            if (box is not Rect2 b) continue;
            void Look(string why) => _look.Add(new CheckLine { Sheet = sheet.SheetNumber, What = Label(item), Why = why });
            if (item.Place != null && (Math.Abs(b.MaxX - b.MinX - (item.Box.MaxX - item.Box.MinX)) > 1 || Math.Abs(b.MaxY - b.MinY - (item.Box.MaxY - item.Box.MinY)) > 1))
                throw new InvalidOperationException($"'{Label(item)}' came out as {b} on the sheet, not {item.Box}");
            if (item.Item.What == "schedule" && !b.Inside(planned.Sheet.Paper) && item.Item.Box.Inside(planned.Sheet.Paper))
                Look("is longer than the sample's and reaches off the sheet");
            if (element is Viewport port && SheetBoxes.Label(port) is Rect2 label)
            {
                var before = _doc.GetElement(item.Item.Uids[0]) is Viewport v ? SheetBoxes.Label(v) : null;
                if (boxes.Any(o => o.Element.Id != element.Id && o.Box is Rect2 other && other.Overlaps(label) && !(before is Rect2 was && o.Item.Item.Box.Overlaps(was))))
                    Look("its title runs over another view");
            }
            foreach (var other in boxes.Where(o => string.CompareOrdinal(o.Item.Key, item.Key) > 0))
                if (other.Box is Rect2 ob && ob.Overlaps(b) && !other.Item.Item.Box.Overlaps(item.Item.Box)) Look($"overlaps '{Label(other.Item)}'");
        }
    }

    private static string Label(PlannedItem item) => item.Name.Length > 0 ? item.Name : item.Item.Name;

    // ---------- schedules, text, symbols ----------

    private ScheduleSheetInstance PlaceSchedule(UnitInfo unit, ViewSheet sheet, PlannedItem item, MadeSheet made)
    {
        var from = _doc.GetElement(item.Item.Uids[0]) as ScheduleSheetInstance ?? throw new InvalidOperationException($"'{item.Item.Name}' is not on the sample sheet any more");
        var id = from.ScheduleId;
        if (item.Item.Kind == UnitKinds.Filtered)
        {
            if (!_schedules.TryGetValue(item.Item.ViewUid, out var own))
                _schedules[item.Item.ViewUid] = own = Schedule(unit, (ViewSchedule)SampleView(item), item.Name);
            id = own;
            made.Views[item.Key] = _doc.GetElement(id).UniqueId;
        }
        var placed = from.SegmentIndex >= 0 && ((ViewSchedule)_doc.GetElement(id)).GetSegmentCount() > from.SegmentIndex
            ? ScheduleSheetInstance.Create(_doc, sheet.Id, id, from.Point, from.SegmentIndex)
            : ScheduleSheetInstance.Create(_doc, sheet.Id, id, from.Point);
        if (from.Rotation != ViewportRotation.None) placed.Rotation = from.Rotation;
        return placed;
    }

    private ElementId Schedule(UnitInfo unit, ViewSchedule sample, string name)
    {
        var schedule = (ViewSchedule)Named(Duplicate(sample, ViewDuplicateOption.Duplicate), name);
        var definition = schedule.Definition;
        var changed = 0;
        for (var i = 0; i < definition.GetFilterCount(); i++)
        {
            var filter = definition.GetFilter(i);
            if (!filter.IsStringValue || !UnitNames.Carries(filter.GetStringValue(), _set.Sample)) continue;
            filter.SetValue(Text(filter.GetStringValue(), unit));
            definition.SetFilter(i, filter);
            changed++;
        }
        if (changed == 0) throw new InvalidOperationException($"schedule '{sample.Name}' does not filter on {_set.Sample.Number}; make it shared or manual, or learn the set again");
        // A title typed by hand does not follow the schedule's name.
        var head = schedule.GetTableData().GetSectionData(SectionType.Header);
        if (head != null)
            for (var r = head.FirstRowNumber; r <= head.LastRowNumber; r++)
                for (var c = head.FirstColumnNumber; c <= head.LastColumnNumber; c++)
                    if (head.GetCellType(r, c) == CellType.Text && UnitNames.Carries(head.GetCellText(r, c) ?? "", _set.Sample))
                        head.SetCellText(r, c, Text(head.GetCellText(r, c), unit));
        return schedule.Id;
    }

    private void CopyDrawn(UnitInfo unit, ViewSheet sample, ViewSheet sheet, PlannedItem item)
    {
        var ids = item.Item.Uids.Select(u => _doc.GetElement(u)?.Id ?? throw new InvalidOperationException($"'{item.Item.Name}' is gone from the sample sheet")).ToList();
        foreach (var copy in ElementTransformUtils.CopyElements(sample, ids, sheet, Transform.Identity, new CopyPasteOptions()).Select(_doc.GetElement).Where(e => e != null))
        {
            if (copy is TextNote note) Fill(note, unit);
            else Texts(copy, unit);
        }
    }

    /// <summary>Replaces the sample's number and name in a note and keeps its formatting.</summary>
    private void Fill(TextNote note, UnitInfo unit)
    {
        var text = note.GetFormattedText();
        var changed = false;
        foreach (var (word, by) in new[] { (_set.Sample.Number.Trim(), unit.Number), (_set.Sample.Name.Trim(), unit.Name) })
        {
            if (word.Length == 0 || !UnitNames.Carries(text.GetPlainText(), new UnitInfo { Number = word })) continue;
            var start = 0;
            while (start < text.GetPlainText().Length)
            {
                var range = text.Find(word, start, false, true);
                if (range.Length == 0) break;
                text.SetPlainText(range, by);
                start = range.Start + by.Length;
                changed = true;
            }
        }
        if (changed) note.SetFormattedText(text);
    }

    // ---------- views ----------

    private View SampleView(PlannedItem item) => _doc.GetElement(item.Item.ViewUid) as View ?? throw new InvalidOperationException($"the sample's '{item.Item.Name}' is gone");

    private View Duplicate(View view, ViewDuplicateOption how) => view.CanViewBeDuplicated(how) ? (View)_doc.GetElement(view.Duplicate(how))
        : throw new InvalidOperationException($"Revit cannot duplicate '{view.Name}'");

    private static View Named(View view, string name) { view.Name = name; return view; }

    private View MakeView(PlannedUnit plan, PlannedItem item, Level level)
    {
        var sample = SampleView(item);
        var place = item.Place;
        View view;
        if (sample is ViewPlan samplePlan)
        {
            if (samplePlan.GenLevel?.Id == level.Id)
            {
                view = Duplicate(sample, ViewDuplicateOption.Duplicate);
                Texts(view, plan.Unit);
            }
            else
            {
                // A plan belongs to its level for good: a new one on the unit's level, with the sample's settings.
                view = samplePlan.AreaScheme != null ? ViewPlan.CreateAreaPlan(_doc, samplePlan.AreaScheme.Id, level.Id) : ViewPlan.Create(_doc, sample.GetTypeId(), level.Id);
                Settings(sample, view, plan.Unit);
                place ??= UnitReader.Place(sample, 0);
            }
            _doc.Regenerate();
            if (place != null) CropPlan(view, place, level);
        }
        else view = Upright(sample, place ?? throw new InvalidOperationException($"'{item.Name}' has no place"), level, plan.Unit);
        _doc.Regenerate();
        if (place == null) return view;

        // Read back with the reader that learned it: a wrong direction or crop never reaches a sheet.
        var real = UnitReader.Place(view, level.ProjectElevation) ?? throw new InvalidOperationException($"'{item.Name}' is not cropped");
        var off = new[]
        {
            real.Left - place.Left, real.RightEdge - place.RightEdge, real.Bottom - place.Bottom, real.Top - place.Top,
            (real.Axis - place.Axis).Length * 1000, place.Upright ? real.Plane - place.Plane : 0
        }.Max(d => Math.Abs(d));
        if (off > 2) throw new InvalidOperationException($"'{item.Name}' came out {Math.Round(off)} mm away from its planned place");
        return view;
    }

    private void CropPlan(View view, ViewPlace place, Level level)
    {
        if (ViewCropTool.ScopeBox(view) is { } scope) { scope.param.Set(ElementId.InvalidElementId); _doc.Regenerate(); }
        view.CropBoxActive = true;
        var manager = view.GetCropRegionShapeManager();
        if (manager.Split) manager.RemoveSplit();
        if (manager.ShapeSet) manager.RemoveCropRegionShape();
        _doc.Regenerate();
        if (ViewCropTool.Rotate(_doc, view, ViewAim.Degrees(place.Right)) is string error) throw new InvalidOperationException($"'{view.Name}': {error}");
        XYZ Model(P2 p) => new XYZ(p.X / Mm, p.Y / Mm, level.ProjectElevation);
        var box = view.CropBox;
        var toView = box.Transform.Inverse;
        XYZ min = toView.OfPoint(Model(place.Point(place.Left, place.Bottom))), max = toView.OfPoint(Model(place.Point(place.RightEdge, place.Top)));
        box.Min = new XYZ(min.X, min.Y, box.Min.Z);
        box.Max = new XYZ(max.X, max.Y, box.Max.Z);
        view.CropBox = box;
        _doc.Regenerate();
        if (place.Shape == null) return;
        var plane = ViewPlane.Of(view);
        var points = place.Shape.Select(p => plane.ToModel(plane.ToView(Model(p)))).ToList();
        var loop = new CurveLoop();
        for (var i = 0; i < points.Count; i++) loop.Append(Line.CreateBound(points[i], points[(i + 1) % points.Count]));
        if (!manager.IsCropRegionShapeValid(loop)) throw new InvalidOperationException($"'{view.Name}': Revit does not accept a crop along this outline");
        manager.SetCropShape(loop);
    }

    /// <summary>A section or elevation at a place: made new, then given the sample's settings.</summary>
    private View Upright(View sample, ViewPlace place, Level level, UnitInfo unit)
    {
        var z = level.ProjectElevation * Mm;
        JArray At(P2 p) => new JArray(p.X, p.Y);
        var type = _doc.GetElement(sample.GetTypeId()) as ViewFamilyType ?? throw new InvalidOperationException($"'{sample.Name}' has no view type");
        var input = new JObject
        {
            ["viewFamilyType"] = type.Name,
            ["zRange"] = new JArray(z + place.Bottom, z + place.Top),
            ["depth"] = place.Far is double far ? far - place.Plane : 5000,
            ["scale"] = sample.Scale
        };
        View? view;
        if (type.ViewFamily == ViewFamily.Elevation)
        {
            var eye = place.Point((place.Left + place.RightEdge) / 2, place.Plane);
            input["originX"] = eye.X; input["originY"] = eye.Y; input["originZ"] = z;
            input["direction"] = At(place.Axis);
            input["width"] = place.Wide;
            var host = new FilteredElementCollector(_doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                .FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel?.Id == level.Id)
                ?? throw new InvalidOperationException($"an elevation needs a floor plan of {level.Name}, and there is none");
            input["planId"] = Spec.Id(host.Id);
            view = CreateViewTool.CreateElevationView(_doc, input);
        }
        else
        {
            input["lineStart"] = At(place.Point(place.Left, place.Plane));
            input["lineEnd"] = At(place.Point(place.RightEdge, place.Plane));
            view = CreateViewTool.CreateSectionView(_doc, input);
        }
        if (view == null) throw new InvalidOperationException($"Revit has no view type for '{sample.Name}'");
        _doc.Regenerate();
        Settings(sample, view, unit);
        view.CropBoxActive = true;
        if (place.Far == null && view.get_Parameter(BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING) is { IsReadOnly: false } clip) clip.Set(0);
        return view;
    }

    /// <summary>All the sample's view would give to a view template, then its own template, phase and texts.</summary>
    private void Settings(View sample, View view, UnitInfo unit)
    {
        var settings = sample.CreateViewTemplate();
        view.ApplyViewTemplateParameters(settings);
        _doc.Delete(settings.Id);
        if (sample.ViewTemplateId != ElementId.InvalidElementId) view.ViewTemplateId = sample.ViewTemplateId;
        if (sample.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId() is { } phase && view.get_Parameter(BuiltInParameter.VIEW_PHASE) is { IsReadOnly: false } p) p.Set(phase);
        Copy(sample, view, unit, numbers: false);
        view.CropBoxVisible = sample.CropBoxVisible;
    }

    // ---------- parameters ----------

    private string Text(string text, UnitInfo unit) => UnitNames.Fill(UnitNames.Pattern(text, _set.Sample), unit);

    /// <summary>The unit's number and name instead of the sample's, in texts an element was copied with.</summary>
    private void Texts(Element element, UnitInfo unit)
    {
        foreach (var p in element.Parameters.Cast<Parameter>().Where(p => p.StorageType == StorageType.String && Fillable(p)).ToList())
            if (p.AsString() is { Length: > 0 } text && UnitNames.Carries(text, _set.Sample)) p.Set(Text(text, unit));
    }

    /// <summary>Values typed on the sample, with its number and name replaced. Built-in numbers only when asked: on views they are settings.</summary>
    private void Copy(Element from, Element to, UnitInfo unit, bool numbers)
    {
        foreach (var p in from.Parameters.Cast<Parameter>().Where(p => Fillable(p) && p.HasValue).ToList())
        {
            if (to.get_Parameter(p.Definition) is not { IsReadOnly: false } target) continue;
            var own = ((InternalDefinition)p.Definition).BuiltInParameter == BuiltInParameter.INVALID;
            switch (p.StorageType)
            {
                case StorageType.String when p.AsString() is { Length: > 0 } text: target.Set(Text(text, unit)); break;
                case StorageType.Integer when (own || numbers) && target.AsInteger() != p.AsInteger(): target.Set(p.AsInteger()); break;
                case StorageType.Double when (own || numbers) && Math.Abs(target.AsDouble() - p.AsDouble()) > 1e-9: target.Set(p.AsDouble()); break;
                case StorageType.ElementId when own && target.AsElementId() != p.AsElementId(): target.Set(p.AsElementId()); break;
            }
        }
    }

    private static bool Fillable(Parameter p) => !p.IsReadOnly && p.Definition is InternalDefinition d && d.BuiltInParameter is not
        (BuiltInParameter.SHEET_NUMBER or BuiltInParameter.SHEET_NAME or BuiltInParameter.VIEW_NAME or BuiltInParameter.VIEWPORT_DETAIL_NUMBER or BuiltInParameter.ELEM_PARTITION_PARAM);
}
