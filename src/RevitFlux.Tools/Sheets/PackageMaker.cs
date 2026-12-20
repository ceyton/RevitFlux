using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitFlux.Core.Packages;
using RevitFlux.Core.Workflows;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Sheets;

/// <summary>
/// Makes one room's package in one undo unit: the plan cropped to the room, an interior
/// elevation per wall looked at from a point inside the room, and a sheet with the views where
/// the plan put them, measured after regeneration. Anything wrong rolls the whole unit back.
/// </summary>
internal sealed class PackageMaker
{
    private const double Mm = DrawingPackageTool.Mm;
    private readonly Document _doc;
    private readonly PackageRules _rules;
    private readonly Dictionary<string, double> _levelZ;
    private readonly Dictionary<string, ElementId> _levels;

    public PackageMaker(Document doc, PackageRules rules, Dictionary<string, double> levelZ, Dictionary<string, ElementId> levels)
    {
        _doc = doc; _rules = rules; _levelZ = levelZ; _levels = levels;
    }

    public PackageRecord? Make(PackageItem item, out string? failure)
    {
        failure = null;
        using var group = new TransactionGroup(_doc, $"RevitFlux: Drawing package {item.Room.Number}");
        if (group.Start() != TransactionStatus.Started) { failure = "Revit did not start the change"; return null; }
        try
        {
            var record = new PackageRecord
            {
                RoomUid = item.Room.UniqueId, RoomNumber = item.Room.Number, Rules = _rules.Name,
                Boundary = PackagePlanner.BoundaryDigest(item.Room), AppliedUtc = DateTime.UtcNow,
                Openings = item.Room.Openings.ToDictionary(o => o.UniqueId, o => o.Fingerprint),
                Walls = new Dictionary<string, int>(item.Views.Where(v => v.Wall >= 0).ToDictionary(v => v.Role, v => v.Wall))
            };
            var views = new Dictionary<PlannedView, View>();
            using (var tx = new Transaction(_doc, "Views"))
            {
                var failures = TransactionFailureHandling.SuppressWarnings(tx);
                tx.Start();
                foreach (var planned in item.Views) views[planned] = MakeView(item, planned);
                if (tx.Commit() != TransactionStatus.Committed)
                    throw new InvalidOperationException("Revit refused the views: " + TransactionFailureHandling.Describe(failures));
            }

            var sheets = new List<ViewSheet>();
            using (var tx = new Transaction(_doc, "Sheet"))
            {
                var failures = TransactionFailureHandling.SuppressWarnings(tx);
                tx.Start();
                var titleBlock = new FilteredElementCollector(_doc).OfClass(typeof(FamilySymbol)).OfCategory(BuiltInCategory.OST_TitleBlocks)
                    .Cast<FamilySymbol>().FirstOrDefault(s => s.FamilyName + ": " + s.Name == _rules.TitleBlockType)
                    ?? throw new InvalidOperationException($"title block '{_rules.TitleBlockType}' is gone");
                for (var i = 0; i < item.SheetNumbers.Count; i++)
                {
                    if (new FilteredElementCollector(_doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Any(s => string.Equals(s.SheetNumber, item.SheetNumbers[i], StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException($"sheet number {item.SheetNumbers[i]} was taken meanwhile");
                    var sheet = ViewSheet.Create(_doc, titleBlock.Id);
                    sheet.SheetNumber = item.SheetNumbers[i];
                    sheet.Name = item.SheetNames[i];
                    sheets.Add(sheet);
                }
                var ports = new Dictionary<PlannedView, Viewport>();
                foreach (var pair in views)
                {
                    var box = pair.Key.Box;
                    var center = new XYZ((box.MinX + box.MaxX) / 2 / Mm, (box.MinY + box.MaxY) / 2 / Mm, 0);
                    ports[pair.Key] = Viewport.Create(_doc, sheets[pair.Key.Sheet].Id, pair.Value.Id, center);
                }
                _doc.Regenerate();
                // Line each view's crop up on the edge the reference aligns, then measure again.
                // The crop is what the plan sized; level heads and section marks reach beyond it.
                foreach (var pair in ports)
                {
                    var planned = pair.Key.Box;
                    var real = Box(pair.Value);
                    var dx = _rules.RowJustify == "center" ? (planned.MinX + planned.MaxX - real.MinX - real.MaxX) / 2 : planned.MinX - real.MinX;
                    var dy = _rules.RowAlign switch
                    {
                        "top" => planned.MaxY - real.MaxY,
                        "center" => (planned.MinY + planned.MaxY - real.MinY - real.MaxY) / 2,
                        _ => planned.MinY - real.MinY
                    };
                    if (Math.Abs(dx) > 0.1 || Math.Abs(dy) > 0.1)
                        pair.Value.SetBoxCenter(pair.Value.GetBoxCenter() + new XYZ(dx / Mm, dy / Mm, 0));
                }
                _doc.Regenerate();
                var problems = new List<string>();
                var marks = new List<string>();
                foreach (var pair in ports)
                {
                    var real = Box(pair.Value);
                    if (!real.Inside(Grow(_rules.Safe, 0.5))) problems.Add($"{pair.Key.Name} leaves the safe area ({real})");
                    if (_rules.NoGo.Any(z => z.Overlaps(real))) problems.Add($"{pair.Key.Name} reaches a no-go zone");
                    var full = SheetBoxes.Outline(pair.Value);
                    if (!full.Inside(_rules.Paper) || _rules.NoGo.Any(z => z.Overlaps(full)))
                        marks.Add($"{pair.Key.Name}: its marks or level heads reach off the sheet or into a no-go zone; check the sheet");
                    if (SheetBoxes.Label(pair.Value) is Rect2 label
                        && (!label.Inside(_rules.Paper) || ports.Any(o => o.Key != pair.Key && o.Key.Sheet == pair.Key.Sheet && Box(o.Value).Overlaps(label))))
                        marks.Add($"{pair.Key.Name}: its title reaches off the sheet or over another view; move the title");
                    foreach (var other in ports.Where(o => o.Key != pair.Key && o.Key.Sheet == pair.Key.Sheet && string.CompareOrdinal(o.Key.Role, pair.Key.Role) > 0))
                        if (Box(other.Value).Overlaps(real)) problems.Add($"{pair.Key.Name} overlaps {other.Key.Name}");
                }
                if (problems.Count > 0) throw new InvalidOperationException("measured after regeneration: " + string.Join("; ", problems));
                item.Notes.AddRange(marks);
                if (tx.Commit() != TransactionStatus.Committed)
                    throw new InvalidOperationException("Revit refused the sheet: " + TransactionFailureHandling.Describe(failures));
            }
            group.Assimilate();
            record.SheetUid = sheets[0].UniqueId;
            record.SheetNumber = string.Join(" + ", item.SheetNumbers);
            foreach (var pair in views) record.Views[pair.Key.Role] = pair.Value.UniqueId;
            return record;
        }
        catch (Exception ex)
        {
            if (group.HasStarted()) group.RollBack();
            failure = ex.Message + " (rolled back: nothing kept for this room)";
            return null;
        }
    }

    private View MakeView(PackageItem item, PlannedView planned)
    {
        if (!_levels.TryGetValue(item.Room.UniqueId, out var levelId)) throw new InvalidOperationException("the room has no level");
        var z = _levelZ.TryGetValue(item.Room.UniqueId, out var lz) ? lz : (_doc.GetElement(levelId) as Level)?.Elevation ?? 0;
        View view;
        if (planned.Crop != null)
        {
            var family = planned.ViewType == "CeilingPlan" ? ViewFamily.CeilingPlan : ViewFamily.FloorPlan;
            var plan = ViewPlan.Create(_doc, FamilyType(family, planned.Family), levelId);
            plan.CropBoxActive = true;
            var loop = new CurveLoop();
            for (var i = 0; i < planned.Crop.Count; i++)
            {
                var a = planned.Crop[i]; var b = planned.Crop[(i + 1) % planned.Crop.Count];
                if ((b - a).Length < 2) continue;
                loop.Append(Line.CreateBound(new XYZ(a.X / Mm, a.Y / Mm, z), new XYZ(b.X / Mm, b.Y / Mm, z)));
            }
            try { plan.GetCropRegionShapeManager().SetCropShape(loop); }
            catch (Exception)
            {
                // A shape Revit refuses: crop to its extents instead.
                var box = plan.CropBox;
                box.Min = new XYZ(planned.Crop.Min(p => p.X) / Mm, planned.Crop.Min(p => p.Y) / Mm, box.Min.Z);
                box.Max = new XYZ(planned.Crop.Max(p => p.X) / Mm, planned.Crop.Max(p => p.Y) / Mm, box.Max.Z);
                plan.CropBox = box;
                item.Notes.Add($"{planned.Name}: cropped to the room's extents (Revit refused the room's outline)");
            }
            view = plan;
        }
        else
        {
            // Look from the point inside the room at the wall, square to it.
            var look = new XYZ(planned.ViewDirection.X, planned.ViewDirection.Y, 0).Normalize();
            var start = planned.WallStart; var end = planned.WallEnd;
            var mid = new XYZ((start.X + end.X) / 2 / Mm, (start.Y + end.Y) / 2 / Mm, z);
            var inside = new XYZ(planned.Interior.X / Mm, planned.Interior.Y / Mm, z);
            var toWall = (mid - inside).DotProduct(look);
            if (toWall <= 0) throw new InvalidOperationException($"{planned.Name}: the wall is not in front of the point inside the room");
            var origin = mid - look * toWall;
            var up = XYZ.BasisZ;
            // CreateSection looks along the box's BasisZ, from Min.Z to Max.Z.
            var t = Transform.Identity;
            t.Origin = origin; t.BasisX = up.CrossProduct(look); t.BasisY = up; t.BasisZ = look;
            var half = (end - start).Length / 2 / Mm + planned.CropMargin / Mm;
            var margin = planned.CropMargin / Mm;
            var box = new BoundingBoxXYZ
            {
                Transform = t,
                Min = new XYZ(-half, -margin, 0),
                Max = new XYZ(half, planned.Height / Mm + margin, toWall + 300 / Mm)
            };
            view = ViewSection.CreateSection(_doc, FamilyType(ViewFamily.Section, planned.ViewType == "Section" ? planned.Family : null), box);
            if (planned.ViewType != "Section") item.Notes.Add($"{planned.Name}: drawn as a section (the reference used a {planned.ViewType.ToLowerInvariant()})");
        }
        try { view.Scale = planned.Scale; } catch (Exception) { }
        if (planned.Template != null)
        {
            var template = new FilteredElementCollector(_doc).OfClass(typeof(View)).Cast<View>().FirstOrDefault(v => v.IsTemplate && v.Name == planned.Template)
                ?? throw new InvalidOperationException($"view template '{planned.Template}' is gone");
            view.ViewTemplateId = template.Id;
            if (template.Scale != planned.Scale)
            {
                _doc.Regenerate();
                // The template sets the scale and would undo the architect's choice: take its
                // settings once, without the link. The shared template is never changed.
                if (view.Scale != planned.Scale)
                {
                    view.ViewTemplateId = ElementId.InvalidElementId;
                    view.ApplyViewTemplateParameters(template);
                    view.Scale = planned.Scale;
                    item.Notes.Add($"{planned.Name}: 1:{planned.Scale} as chosen, so it has the settings of '{planned.Template}' but is not linked to it");
                }
            }
        }
        view.Name = planned.Name;
        return view;
    }

    private ElementId FamilyType(ViewFamily family, string? name)
    {
        var types = new FilteredElementCollector(_doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().Where(t => t.ViewFamily == family).ToList();
        var type = types.FirstOrDefault(t => t.Name == name) ?? types.FirstOrDefault()
                   ?? throw new InvalidOperationException($"no {family} view type in this model");
        return type.Id;
    }

    private Rect2 Box(Viewport vp) => SheetBoxes.Crop(vp, (View)_doc.GetElement(vp.ViewId));

    private static Rect2 Grow(Rect2 r, double d) => new Rect2(r.MinX - d, r.MinY - d, r.MaxX + d, r.MaxY + d);
}
