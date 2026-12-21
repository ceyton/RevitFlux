using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using RevitFlux.Core.Packages;
using RevitFlux.Core.Workflows;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Sheets;

/// <summary>Reads what the unit packages work from: unit outlines (also in links), sample sheets, and how made sheets are now.</summary>
internal static class UnitReader
{
    private const double Mm = Spec.Mm;

    // ---------- units ----------

    /// <summary>Outline, number, name and level of a room, area or filled region, in this model's coordinates.</summary>
    public static UnitInfo Read(Document doc, string sourceUid, string? linkUid)
    {
        var source = doc;
        var place = Transform.Identity;
        if (linkUid != null)
        {
            var link = doc.GetElement(linkUid) as RevitLinkInstance ?? throw new InvalidOperationException("its link is not in this model any more");
            source = link.GetLinkDocument() ?? throw new InvalidOperationException($"its link '{link.Name}' is not loaded");
            place = link.GetTotalTransform();
        }
        var element = source.GetElement(sourceUid) ?? throw new InvalidOperationException("the room, area or region its outline comes from is gone");
        var unit = new UnitInfo { Source = sourceUid, Link = linkUid };
        IEnumerable<IEnumerable<Curve>> loops;
        double z;
        switch (element)
        {
            case SpatialElement spatial and (Room or Area):
                unit.Number = spatial.Number;
                unit.Name = spatial.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? "";
                var options = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish };
                loops = (spatial.GetBoundarySegments(options) ?? new List<IList<BoundarySegment>>()).Select(l => l.Select(s => s.GetCurve()));
                z = spatial.Level?.ProjectElevation ?? 0;
                break;
            case FilledRegion region:
                loops = region.GetBoundaries().Select(l => (IEnumerable<Curve>)l);
                z = (source.GetElement(region.OwnerViewId) as ViewPlan)?.GenLevel?.ProjectElevation
                    ?? throw new InvalidOperationException("the filled region is not drawn in a plan");
                break;
            default:
                throw new InvalidOperationException($"{element.Category?.Name ?? "this element"} has no outline to use: give a room, an area, a filled region or an outline");
        }
        unit.Outline = loops.Select(l => l.SelectMany(Points).Select(p =>
            {
                var q = place.OfPoint(p);
                return new P2(Math.Round(q.X * Mm, 1), Math.Round(q.Y * Mm, 1));
            }).ToList())
            .Where(l => l.Count >= 3).OrderByDescending(l => Math.Abs(RoomShape.SignedArea(l))).FirstOrDefault()
            ?? throw new InvalidOperationException("the room or area is not enclosed");
        // A link has its own levels: the one of this model at the same height.
        var height = place.OfPoint(new XYZ(0, 0, z)).Z;
        var level = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => Math.Abs(l.ProjectElevation - height)).FirstOrDefault();
        if (level != null && Math.Abs(level.ProjectElevation - height) * Mm < 300) unit.Level = level.Name;
        return unit;
    }

    /// <summary>A curve's points without its last, which is the first of the next curve.</summary>
    private static IEnumerable<XYZ> Points(Curve curve)
    {
        if (curve is Line) return new[] { curve.GetEndPoint(0) };
        var points = curve.Tessellate();
        return points.Take(Math.Max(1, points.Count - 1));
    }

    public static Level? Level(Document doc, string name) => new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
        .FirstOrDefault(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));

    // ---------- views ----------

    /// <summary>Where a cropped plan, section or elevation is; null when it is not cropped or not upright.</summary>
    public static ViewPlace? Place(View view, double levelZ)
    {
        if (!view.CropBoxActive) return null;
        var crop = view.CropBox;
        XYZ min = crop.Transform.OfPoint(crop.Min), max = crop.Transform.OfPoint(crop.Max);
        var plan = view is ViewPlan;
        var axis = plan ? view.UpDirection : -view.ViewDirection;
        if (Math.Abs(axis.Z) > 1e-6 || (!plan && Math.Abs(view.UpDirection.Z - 1) > 1e-6)) return null;
        var place = new ViewPlace { Upright = !plan, Axis = new P2(axis.X, axis.Y) };
        place.Left = UnitFrame.Dot(Flat(min), place.Right);
        place.RightEdge = UnitFrame.Dot(Flat(max), place.Right);
        if (plan)
        {
            place.Bottom = UnitFrame.Dot(Flat(min), place.Axis);
            place.Top = UnitFrame.Dot(Flat(max), place.Axis);
            var manager = view.GetCropRegionShapeManager();
            if (manager.ShapeSet && !manager.Split)
                place.Shape = manager.GetCropShape().SelectMany(l => l).Select(c => Flat(c.GetEndPoint(0))).ToList();
            return place;
        }
        place.Bottom = (min.Z - levelZ) * Mm;
        place.Top = (max.Z - levelZ) * Mm;
        place.Plane = UnitFrame.Dot(Flat(view.Origin), place.Axis);
        if (view.get_Parameter(BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING) is { } clip && clip.AsInteger() != 0
            && view.get_Parameter(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR) is { HasValue: true } far)
            place.Far = place.Plane + far.AsDouble() * Mm;
        return place;
    }

    private static P2 Flat(XYZ p) => new P2(p.X * Mm, p.Y * Mm);

    // ---------- the sample ----------

    public static UnitSheet Sheet(Document doc, ViewSheet sheet, int index, UnitFrame unit, double levelZ)
    {
        var result = new UnitSheet
        {
            Uid = sheet.UniqueId, Number = sheet.SheetNumber, Name = sheet.Name,
            NumberPattern = UnitNames.Pattern(sheet.SheetNumber, unit.Unit), NamePattern = UnitNames.Pattern(sheet.Name, unit.Unit)
        };
        var block = TitleBlock(doc, sheet)?.get_BoundingBox(sheet);
        result.Paper = block != null ? Box(block)
            : new Rect2(sheet.Outline.Min.U * Mm, sheet.Outline.Min.V * Mm, sheet.Outline.Max.U * Mm, sheet.Outline.Max.V * Mm);

        void Add(UnitItem item, bool carries, ViewPlace? place)
        {
            item.Key = $"{index}.{result.Items.Count + 1}";
            if (item.Why.Length == 0) (item.Kind, item.Why) = UnitSet.Guess(item.What, carries, place, unit);
            result.Items.Add(item);
        }

        foreach (var vp in sheet.GetAllViewports().Select(doc.GetElement).OfType<Viewport>().OrderByDescending(v => v.GetBoxCenter().Y).ThenBy(v => v.GetBoxCenter().X))
        {
            var view = (View)doc.GetElement(vp.ViewId);
            var item = new UnitItem
            {
                Name = view.Name, ViewUid = view.UniqueId, Uids = { vp.UniqueId }, Scale = view.Scale,
                Box = SheetBoxes.Crop(vp, view), Turned = vp.Rotation != ViewportRotation.None, NamePattern = NamePattern(view.Name, unit.Unit)
            };
            var family = (doc.GetElement(view.GetTypeId()) as ViewFamilyType)?.ViewFamily;
            item.What = view switch
            {
                ViewPlan => "plan",
                ViewSection when family == ViewFamily.Section => "section",
                ViewSection when family == ViewFamily.Elevation => "elevation",
                ViewDrafting => "drafting",
                _ when view.ViewType == ViewType.Legend => "legend",
                _ => "other"
            };
            ViewPlace? place = null;
            if (item.What is "plan" or "section" or "elevation")
            {
                place = Place(view, levelZ);
                if (place != null) item.Rule = ViewRule.Learn(place, unit);
                if (view is ViewPlan { GenLevel: null }) { item.Kind = UnitKinds.Manual; item.Why = "a plan without a level"; }
            }
            if (item.What != "legend")
            {
                var drawn = Drawn(doc, view).GroupBy(e => e.Category.Name).ToDictionary(g => g.Key, g => g.Count());
                if (drawn.Count > 0) item.Drawn = new SortedDictionary<string, int>(drawn, StringComparer.Ordinal);
                if (view is not ViewDrafting) item.Look = FilterNote(doc, view, unit.Unit);
            }
            Add(item, UnitNames.Carries(view.Name, unit.Unit), place);
        }

        var lines = new List<Element>();
        foreach (var element in Drawn(doc, sheet))
        {
            var item = new UnitItem
            {
                Uids = { element.UniqueId }, Name = element.Category.Name,
                Box = element.get_BoundingBox(sheet) is BoundingBoxXYZ b ? Box(b) : default
            };
            var carries = false;
            switch (element)
            {
                case Viewport:
                case ScheduleSheetInstance { IsTitleblockRevisionSchedule: true }:
                    continue;
                case ScheduleSheetInstance placed when doc.GetElement(placed.ScheduleId) is ViewSchedule schedule:
                    item.What = "schedule"; item.Name = schedule.Name; item.ViewUid = schedule.UniqueId;
                    item.NamePattern = NamePattern(schedule.Name, unit.Unit);
                    carries = FilterValues(schedule).Any(v => UnitNames.Carries(v, unit.Unit));
                    break;
                case TextNote note:
                    item.What = "text"; item.Name = Short(note.Text); carries = UnitNames.Carries(note.Text, unit.Unit);
                    break;
                case FamilyInstance:
                    item.What = "symbol"; item.Name = doc.GetElement(element.GetTypeId())?.Name ?? item.Name;
                    break;
                case CurveElement:
                    lines.Add(element);
                    continue;
            }
            Add(item, carries, null);
        }
        if (lines.Count > 0)
            Add(new UnitItem { What = "lines", Name = lines.Count + (lines.Count == 1 ? " line" : " lines"), Uids = lines.Select(l => l.UniqueId).ToList() }, false, null);
        return result;
    }

    /// <summary>The name for other units; made to hold the number, because Revit allows a name once.</summary>
    private static string NamePattern(string name, UnitInfo unit)
    {
        var pattern = UnitNames.Pattern(name, unit);
        return pattern.Contains("{unit}") ? pattern : pattern + UnitNames.Added;
    }

    public static FamilyInstance? TitleBlock(Document doc, ViewSheet sheet) => new FilteredElementCollector(doc, sheet.Id)
        .OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsNotElementType().OfType<FamilyInstance>().FirstOrDefault();

    private static readonly HashSet<long> NotDrawn = new HashSet<long>(new[]
    {
        BuiltInCategory.OST_TitleBlocks, BuiltInCategory.OST_Viewers, BuiltInCategory.OST_Views, BuiltInCategory.OST_Cameras,
        BuiltInCategory.OST_Elev, BuiltInCategory.OST_CropBoundary, BuiltInCategory.OST_CropBoundarySpecial, BuiltInCategory.OST_GuideGrid
    }.Select(c => (long)c));

    /// <summary>What was drawn by hand in a view or on a sheet, without the title block.</summary>
    public static List<Element> Drawn(Document doc, View view) => new FilteredElementCollector(doc).OwnedByView(view.Id).WhereElementIsNotElementType()
        .Where(e => e.Category is { } c && !c.Name.StartsWith("<", StringComparison.Ordinal) && !NotDrawn.Contains(Spec.Id(c.Id))
                    && (c.CategoryType == CategoryType.Annotation || e is Viewport or ScheduleSheetInstance or FamilyInstance or CurveElement or FilledRegion or ImageInstance or Group)).ToList();

    public static IEnumerable<string> FilterValues(ViewSchedule schedule) =>
        schedule.Definition.GetFilters().Where(f => f.IsStringValue).Select(f => f.GetStringValue());

    /// <summary>A view filter on the unit's number shows the sample on another unit's sheet: told on the check list.</summary>
    private static string? FilterNote(Document doc, View view, UnitInfo unit)
    {
        if (!view.AreGraphicsOverridesAllowed()) return null;
        var names = view.GetFilters().Select(doc.GetElement).OfType<ParameterFilterElement>()
            .Where(f => UnitNames.Carries(f.Name, unit) || Texts(f.GetElementFilter()).Any(t => UnitNames.Carries(t, unit))).Select(f => f.Name).ToList();
        return names.Count == 0 ? null : $"view filter {string.Join(", ", names.Select(n => $"'{n}'"))} is for unit {unit.Number}: give this view its own";
    }

    private static IEnumerable<string> Texts(ElementFilter? filter)
    {
        switch (filter)
        {
            case ElementLogicalFilter logical:
                return logical.GetFilters().SelectMany(Texts);
            case ElementParameterFilter byParameter:
                return byParameter.GetRules().Select(r => r is FilterInverseRule inverse ? inverse.GetInnerRule() : r).OfType<FilterStringRule>().Select(r => r.RuleString);
            default:
                return Enumerable.Empty<string>();
        }
    }

    private static Rect2 Box(BoundingBoxXYZ b) => new Rect2(b.Min.X * Mm, b.Min.Y * Mm, b.Max.X * Mm, b.Max.Y * Mm);

    private static string Short(string text)
    {
        text = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length > 50 ? text.Substring(0, 50) + "..." : text;
    }

    // ---------- what was made ----------

    /// <summary>
    /// How a made sheet is now: what is on it and where, and the version of every view made for it.
    /// Anything a person does to them gives another text. Null when the sheet is gone.
    /// </summary>
    public static string? State(Document doc, MadeSheet made)
    {
        if (doc.GetElement(made.Uid) is not ViewSheet sheet) return null;
        var parts = new List<string> { sheet.SheetNumber, sheet.Name };
        string At(XYZ p) => $"{Math.Round(p.X * Mm)},{Math.Round(p.Y * Mm)}";
        foreach (var e in Drawn(doc, sheet))
            parts.Add(e switch
            {
                Viewport vp => $"{doc.GetElement(vp.ViewId)?.UniqueId}@{At(vp.GetBoxCenter())}/{vp.Rotation}/{At(vp.LabelOffset)}",
                ScheduleSheetInstance s => $"{doc.GetElement(s.ScheduleId)?.UniqueId}@{At(s.Point)}",
                TextNote t => $"{t.UniqueId}@{At(t.Coord)}/{t.Text}",
                _ => e.UniqueId
            });
        foreach (var uid in made.Views.Values.Distinct())
        {
            if (doc.GetElement(uid) is not View view) { parts.Add(uid + " gone"); continue; }
            parts.Add($"{uid}/{view.VersionGuid}/{view.Name}/{view.Scale}/{Spec.Id(view.ViewTemplateId)}");
            if (view is not ViewSchedule) parts.AddRange(Drawn(doc, view).Select(e => $"{e.UniqueId}/{e.VersionGuid}"));
        }
        parts.Sort(StringComparer.Ordinal);
        return UnitStore.Hash(string.Join("|", parts));
    }

    /// <summary>Sheets and views of a workshared model that this user cannot rely on, each with the reason.</summary>
    public static List<string> Held(Document doc, IEnumerable<string> uids)
    {
        var held = new List<string>();
        if (!doc.IsWorkshared) return held;
        foreach (var element in uids.Distinct().Select(doc.GetElement).Where(e => e != null))
        {
            var name = element is ViewSheet sheet ? "sheet " + sheet.SheetNumber : $"'{element.Name}'";
            if (WorksharingUtils.GetCheckoutStatus(doc, element.Id, out var owner) == CheckoutStatus.OwnedByOtherUser)
                held.Add($"{name} is owned by {owner}");
            else if (WorksharingUtils.GetModelUpdatesStatus(doc, element.Id) is ModelUpdatesStatus.UpdatedInCentral or ModelUpdatesStatus.DeletedInCentral)
                held.Add($"{name} is newer in the central model");
        }
        return held;
    }
}
