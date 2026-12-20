using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Workflows;

namespace RevitFlux.Core.Packages;

/// <summary>What a package made for one room, kept so a later task neither duplicates it nor
/// misses a change that affects it.</summary>
public sealed class PackageRecord
{
    [JsonProperty("room")] public string RoomUid { get; set; } = "";
    [JsonProperty("roomNumber")] public string RoomNumber { get; set; } = "";
    [JsonProperty("rules")] public string Rules { get; set; } = "";
    [JsonProperty("sheetUid")] public string SheetUid { get; set; } = "";
    [JsonProperty("sheetNumber")] public string SheetNumber { get; set; } = "";
    /// <summary>Role -> view UniqueId.</summary>
    [JsonProperty("views")] public Dictionary<string, string> Views { get; set; } = new Dictionary<string, string>();
    [JsonProperty("boundary")] public string Boundary { get; set; } = "";
    /// <summary>Opening UniqueId -> its fingerprint when the package was made.</summary>
    [JsonProperty("openings")] public Dictionary<string, string> Openings { get; set; } = new Dictionary<string, string>();
    /// <summary>Role -> example wall index's matching wall in this room, so a changed door finds its elevation.</summary>
    [JsonProperty("walls")] public Dictionary<string, int> Walls { get; set; } = new Dictionary<string, int>();
    [JsonProperty("appliedUtc")] public DateTime AppliedUtc { get; set; }
}

/// <summary>What the model holds that a plan must respect.</summary>
public sealed class PackageContext
{
    public string Model { get; set; } = "";
    public HashSet<string> SheetNumbers { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ViewNames { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Templates { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> TitleBlocks { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    /// <summary>Rooms whose drawings must not be touched (an issued package), with the reason.</summary>
    public Dictionary<string, string> Protected { get; set; } = new Dictionary<string, string>();
    /// <summary>Packages made before in this model, by room UniqueId.</summary>
    public Dictionary<string, PackageRecord> Records { get; set; } = new Dictionary<string, PackageRecord>();
    /// <summary>Records whose sheet still exists: a deleted package can be made again.</summary>
    public Func<PackageRecord, bool> RecordAlive { get; set; } = _ => true;
}

[JsonConverter(typeof(StringEnumConverter), true)]
public enum PackageStatus
{
    /// <summary>Ready to make: an approved variant, fits, prerequisites present.</summary>
    Package,
    /// <summary>Made before and nothing it depends on changed: left alone, never duplicated.</summary>
    Unchanged,
    /// <summary>Made before, and a door or the boundary changed since: these views need a look.</summary>
    Review,
    /// <summary>Like an example, but its variant is not approved yet.</summary>
    AwaitingApproval,
    /// <summary>Does not fit the sheet as learned: choose an alternate scale or a split.</summary>
    NeedsChoice,
    /// <summary>Not like the example: drawn by hand or approved on its own.</summary>
    Exception,
    /// <summary>Something it needs is missing (template, title block, a plan, a closed boundary).</summary>
    Blocked,
    /// <summary>Its drawings are issued or protected: untouched.</summary>
    Protected,
    /// <summary>The room drawn on the reference sheet.</summary>
    Reference
}

public sealed class PlannedView
{
    public string Role { get; set; } = "";
    public string Name { get; set; } = "";
    public string ViewType { get; set; } = "";
    public int Scale { get; set; }
    public string? Template { get; set; }
    public string? Family { get; set; }
    public double CropMargin { get; set; }
    /// <summary>Elevations: the wall in this room, the point the viewer stands at, and the height to show.</summary>
    public int Wall { get; set; } = -1;
    public P2 WallStart { get; set; }
    public P2 WallEnd { get; set; }
    public P2 ViewDirection { get; set; }
    public P2 Interior { get; set; }
    public double Height { get; set; }
    /// <summary>Plans: the crop follows the room's outer boundary, offset by the margin.</summary>
    public List<P2>? Crop { get; set; }
    /// <summary>Planned place on the sheet (paper mm); the add-in measures the real one after regenerating.</summary>
    public Rect2 Box { get; set; }
    public int Sheet { get; set; }
}

public sealed class PackageItem
{
    public RoomInfo Room { get; set; } = new RoomInfo();
    public PackageStatus Status { get; set; }
    /// <summary>same, mirrored, or empty.</summary>
    public string Variant { get; set; } = "";
    public string? Map { get; set; }
    public double Confidence { get; set; }
    public List<string> Reasons { get; } = new List<string>();
    public List<string> Notes { get; } = new List<string>();
    public List<string> SheetNumbers { get; } = new List<string>();
    public List<string> SheetNames { get; } = new List<string>();
    public List<PlannedView> Views { get; } = new List<PlannedView>();
    /// <summary>NeedsChoice: what the architect can pick ("scale:25", "split").</summary>
    public List<string> Options { get; } = new List<string>();
    /// <summary>The choice the plan was made with, if any.</summary>
    public string? Choice { get; set; }
    /// <summary>Review: the views and sheet a change touches.</summary>
    public List<string> Affected { get; } = new List<string>();
    public Dictionary<string, int> Walls { get; } = new Dictionary<string, int>();
    public string Digest { get; set; } = "";
}

public sealed class PackagePlan
{
    public string Rules { get; set; } = "";
    public List<PackageItem> Items { get; } = new List<PackageItem>();
    /// <summary>What no API call can prove; the architect checks it on the sheet image.</summary>
    public List<string> Unproven { get; } = new List<string>();

    public JObject Summary(bool detail = false, int take = 50)
    {
        var o = new JObject { ["rules"] = Rules };
        var counts = new JObject();
        foreach (var g in Items.GroupBy(i => i.Status).OrderBy(g => g.Key)) counts[Lower(g.Key)] = g.Count();
        o["counts"] = counts;
        // Repetitive cases and exceptions apart: the first are approved by kind, the second one by one.
        var groups = new JObject();
        foreach (var g in Items.GroupBy(i => i.Status).OrderBy(g => g.Key))
        {
            var rows = new JArray();
            foreach (var i in g.Take(take))
            {
                var row = new JObject { ["room"] = i.Room.Number + " " + i.Room.Name, ["uid"] = i.Room.UniqueId };
                if (i.Variant.Length > 0) row["variant"] = i.Variant;
                if (i.Reasons.Count > 0) row["why"] = string.Join("; ", i.Reasons);
                if (i.SheetNumbers.Count > 0) row["sheet"] = string.Join(" + ", i.SheetNumbers);
                if (i.Options.Count > 0) row["options"] = new JArray(i.Options);
                if (i.Affected.Count > 0) row["affected"] = new JArray(i.Affected);
                if (i.Status == PackageStatus.Package) row["digest"] = i.Digest;
                if (detail && i.Views.Count > 0)
                    row["views"] = new JArray(i.Views.Select(v => new JObject
                    {
                        ["role"] = v.Role, ["name"] = v.Name, ["scale"] = v.Scale,
                        ["box"] = string.Format(CultureInfo.InvariantCulture, "{0:0},{1:0} {2:0},{3:0}", v.Box.MinX, v.Box.MinY, v.Box.MaxX, v.Box.MaxY)
                    }));
                if (detail && i.Notes.Count > 0) row["notes"] = new JArray(i.Notes);
                rows.Add(row);
            }
            if (g.Count() > take) rows.Add(new JObject { ["omitted"] = g.Count() - take });
            groups[Lower(g.Key)] = rows;
        }
        o["rooms"] = groups;
        if (Unproven.Count > 0) o["checkOnTheSheet"] = new JArray(Unproven);
        return o;
    }

    private static string Lower(PackageStatus s) => char.ToLowerInvariant(s.ToString()[0]) + s.ToString().Substring(1);
}

/// <summary>
/// Plans a drawing package per room from learned rules: compares each room with the example,
/// lays its views out as the reference does, checks the sheet, numbers it, and says why for
/// every room it leaves alone. Makes nothing: the add-in applies approved units.
/// </summary>
public static class PackagePlanner
{
    public static PackagePlan Plan(PackageRules rules, IEnumerable<RoomInfo> rooms, PackageContext context, IReadOnlyDictionary<string, string>? choices = null)
    {
        var plan = new PackagePlan { Rules = rules.Name };
        plan.Unproven.Add("tags and dimensions in the new views are not placed by this workflow: add them by example (tag_elements exampleTagId) or by hand");
        plan.Unproven.Add("elements cut off by a crop, and annotation crops, can only be judged on the sheet: export_view_image of each new sheet");
        if (rules.NoGo.Count == 0) plan.Unproven.Add("the title block's own no-go zones (title strip, revision zone) were not given: check views stay clear of them");

        var example = rules.Example;
        var exampleShape = RoomShape.Of(example);
        var takenNumbers = new HashSet<string>(context.SheetNumbers, StringComparer.OrdinalIgnoreCase);
        var takenViews = new HashSet<string>(context.ViewNames, StringComparer.OrdinalIgnoreCase);
        var nextSeq = NextSeq(rules, takenNumbers);

        foreach (var room in rooms.OrderBy(r => r.Number, NaturalOrder.Instance).ThenBy(r => r.UniqueId, StringComparer.Ordinal))
        {
            var item = new PackageItem { Room = room };
            plan.Items.Add(item);
            if (room.UniqueId == example.UniqueId)
            {
                item.Status = PackageStatus.Reference;
                item.Reasons.Add($"drawn on the reference sheet {rules.ReferenceSheet}");
                continue;
            }
            if (context.Protected.TryGetValue(room.UniqueId, out var why))
            {
                item.Status = PackageStatus.Protected;
                item.Reasons.Add(why);
                continue;
            }
            var shape = RoomShape.Of(room);
            if (context.Records.TryGetValue(room.UniqueId, out var record) && context.RecordAlive(record))
            {
                Review(item, record, room, shape);
                continue;
            }

            var comparison = RoomMatch.Compare(example, exampleShape, room, shape);
            item.Confidence = comparison.Confidence;
            item.Map = comparison.Map?.Name;
            item.Notes.AddRange(comparison.Notes);
            item.Notes.AddRange(shape.Notes);
            foreach (var pair in comparison.Walls) item.Walls["elevation:" + pair.Key] = pair.Value;

            var gaps = Prerequisites(rules, room, shape, context);
            if (gaps.Count > 0)
            {
                item.Status = PackageStatus.Blocked;
                item.Reasons.AddRange(gaps);
                continue;
            }
            if (comparison.Kind == MatchKind.Different)
            {
                item.Status = PackageStatus.Exception;
                item.Reasons.AddRange(comparison.Differences);
                continue;
            }
            item.Variant = comparison.Kind == MatchKind.Same ? "same" : "mirrored";
            if (!rules.Approved.ContainsKey(item.Variant))
            {
                item.Status = PackageStatus.AwaitingApproval;
                item.Reasons.Add(item.Variant == "same"
                    ? $"like the example ({comparison.Map!.Name}); approve this variant to package it"
                    : $"the example's mirror image ({comparison.Map!.Name}); approve the mirrored variant to package it");
                Layout(rules, item, room, shape, comparison, null);
                continue;
            }
            choices?.TryGetValue(room.UniqueId, out var choice);
            item.Choice = choices != null && choices.TryGetValue(room.UniqueId, out var c) ? c : null;
            var fits = Layout(rules, item, room, shape, comparison, item.Choice);
            if (!fits)
            {
                item.Status = item.Options.Count > 0 ? PackageStatus.NeedsChoice : PackageStatus.Exception;
                continue;
            }
            item.Status = PackageStatus.Package;
            Number(rules, item, room, takenNumbers, ref nextSeq);
            if (item.Status != PackageStatus.Package) continue;
            foreach (var v in item.Views)
            {
                var name = v.Name;
                for (var n = 2; takenViews.Contains(name); n++) name = $"{v.Name} ({n})";
                if (name != v.Name) item.Notes.Add($"view name '{v.Name}' is taken: '{name}'");
                v.Name = name;
                takenViews.Add(name);
            }
            item.Reasons.Add(item.Variant == "same" ? $"like the example ({comparison.Map!.Name})" : $"mirrored variant ({comparison.Map!.Name})");
            item.Digest = Digest(rules, item);
        }
        return plan;
    }

    private static List<string> Prerequisites(PackageRules rules, RoomInfo room, RoomShape shape, PackageContext context)
    {
        var gaps = new List<string>();
        if (shape.Kind == ShapeKind.Unenclosed) gaps.Add("the room is not enclosed: no boundary to crop to");
        if (shape.Interior == null && shape.Kind != ShapeKind.Unenclosed) gaps.Add("no point inside the room to look from");
        if (!room.HasParentPlan) gaps.Add($"no floor plan of level {room.Level} to host the room's views");
        if (!context.TitleBlocks.Contains(rules.TitleBlockType)) gaps.Add($"title block '{rules.TitleBlockType}' is not in this model");
        foreach (var t in rules.Roles.Select(r => r.Template).Where(t => t != null).Distinct())
            if (!context.Templates.Contains(t!)) gaps.Add($"view template '{t}' is not in this model");
        return gaps;
    }

    /// <summary>A packaged room: unchanged (left alone), or the views a changed door or boundary touch.</summary>
    private static void Review(PackageItem item, PackageRecord record, RoomInfo room, RoomShape shape)
    {
        item.SheetNumbers.Add(record.SheetNumber);
        var changed = new List<RoomOpening>();
        foreach (var o in room.Openings)
            if (!record.Openings.TryGetValue(o.UniqueId, out var before) || before != o.Fingerprint) changed.Add(o);
        var gone = record.Openings.Keys.Where(k => room.Openings.All(o => o.UniqueId != k)).ToList();
        var boundary = BoundaryDigest(room);
        if (boundary == record.Boundary && changed.Count == 0 && gone.Count == 0)
        {
            item.Status = PackageStatus.Unchanged;
            item.Reasons.Add($"packaged on {record.SheetNumber}; nothing it shows changed");
            return;
        }
        item.Status = PackageStatus.Review;
        if (boundary != record.Boundary)
        {
            item.Reasons.Add("the room's boundary changed since it was packaged");
            item.Affected.AddRange(record.Views.Keys.OrderBy(k => k));
        }
        else
        {
            if (changed.Count > 0) item.Reasons.Add($"{changed.Count} door(s) moved, resized, changed type or are new");
            if (gone.Count > 0) item.Reasons.Add($"{gone.Count} door(s) removed");
            var roles = new SortedSet<string>(StringComparer.Ordinal) { "plan" };
            // An elevation is touched when a changed door sits on its wall.
            foreach (var at in changed.Select(o => o.At))
                foreach (var pair in record.Walls)
                    if (pair.Value >= 0 && pair.Value < shape.Walls.Count && Near(shape.Walls[pair.Value], at, 300)) roles.Add(pair.Key);
            if (gone.Count > 0) foreach (var key in record.Views.Keys.Where(k => k.StartsWith("elevation", StringComparison.Ordinal))) roles.Add(key);
            item.Affected.AddRange(roles.Where(r => record.Views.ContainsKey(r)));
        }
        item.Affected.Add("sheet " + record.SheetNumber);
    }

    private static bool Near(RoomWall wall, P2 p, double distance)
    {
        var ab = wall.End - wall.Start;
        var len2 = ab.X * ab.X + ab.Y * ab.Y;
        var t = len2 <= 0 ? 0 : Math.Max(0, Math.Min(1, ((p.X - wall.Start.X) * ab.X + (p.Y - wall.Start.Y) * ab.Y) / len2));
        return (p - (wall.Start + ab * t)).Length <= distance;
    }

    /// <summary>
    /// The views of one room, placed as the reference places them. False when they do not fit:
    /// then Options says what would (an alternate scale, a split), unless the scale is locked.
    /// </summary>
    private static bool Layout(PackageRules rules, PackageItem item, RoomInfo room, RoomShape shape, RoomComparison comparison, string? choice)
    {
        int? forcedScale = null;
        var split = choice == "split";
        if (choice != null && choice.StartsWith("scale:", StringComparison.Ordinal) && int.TryParse(choice.Substring(6), out var s)) forcedScale = s;

        var views = Views(rules, room, shape, comparison, forcedScale);
        if (views == null)
        {
            item.Reasons.Add("a wall of the example has no matching wall here");
            return false;
        }
        var fits = Place(rules, views, split);
        item.Views.Clear();
        item.Views.AddRange(views);
        if (forcedScale.HasValue)
            foreach (var t in views.Where(v => v.Template != null && v.Scale != rules.Roles.First(r => r.Role == v.Role).Scale).GroupBy(v => v.Template))
                item.Notes.Add($"{t.Count()} view(s) at 1:{t.First().Scale}: if template '{t.Key}' sets the scale, they take its settings but are not linked to it");
        if (fits) return true;

        item.Reasons.Add(split ? "does not fit even on two sheets" : $"does not fit on one sheet at {string.Join("/", rules.Roles.Select(r => "1:" + (forcedScale ?? r.Scale)).Distinct())}");
        if (rules.IsLocked("scale") || choice != null) return false;
        foreach (var alt in rules.AlternateScales)
        {
            var trial = Views(rules, room, shape, comparison, alt)!;
            if (Place(rules, trial, false)) { item.Options.Add("scale:" + alt); break; }
        }
        var halves = Views(rules, room, shape, comparison, null)!;
        if (Place(rules, halves, true)) item.Options.Add("split");
        return false;
    }

    private static List<PlannedView>? Views(PackageRules rules, RoomInfo room, RoomShape shape, RoomComparison comparison, int? scale)
    {
        var views = new List<PlannedView>();
        foreach (var role in rules.Roles)
        {
            var v = new PlannedView
            {
                Role = role.Role, ViewType = role.ViewType, Template = role.Template, Family = role.Family, CropMargin = role.CropMargin,
                Scale = scale.HasValue ? Math.Max(scale.Value, role.Scale) : role.Scale,
                Name = SheetRuleLearner.Fill(role.NamePattern, room)
            };
            double width, height;
            if (role.Role.StartsWith("plan", StringComparison.Ordinal))
            {
                v.Crop = Offset(shape.Outer, role.CropMargin);
                width = v.Crop.Max(p => p.X) - v.Crop.Min(p => p.X);
                height = v.Crop.Max(p => p.Y) - v.Crop.Min(p => p.Y);
            }
            else
            {
                var exampleWall = int.Parse(role.Role.Substring("elevation:".Length), CultureInfo.InvariantCulture);
                if (!comparison.Walls.TryGetValue(exampleWall, out var wallIndex) || wallIndex < 0) return null;
                var wall = shape.Walls[wallIndex];
                v.Wall = wallIndex; v.WallStart = wall.Start; v.WallEnd = wall.End; v.ViewDirection = wall.ViewDirection;
                v.Name = SheetRuleLearner.FillSide(v.Name, wall.ViewDirection);
                v.Interior = shape.Interior!.Value; v.Height = room.Height;
                width = wall.Length + 2 * role.CropMargin;
                height = room.Height + 2 * role.CropMargin;
            }
            v.Box = new Rect2(0, 0, width / v.Scale, height / v.Scale);
            views.Add(v);
        }
        return views;
    }

    /// <summary>Lays views out in the reference's rows and columns; false when one leaves the
    /// safe area or touches a no-go zone. split: plans on the first sheet, the rest on a second.</summary>
    private static bool Place(PackageRules rules, List<PlannedView> views, bool split)
    {
        var ok = true;
        var sheets = split
            ? new[] { views.Where(v => v.Role.StartsWith("plan", StringComparison.Ordinal)).ToList(), views.Where(v => !v.Role.StartsWith("plan", StringComparison.Ordinal)).ToList() }
            : new[] { views };
        for (var sheet = 0; sheet < sheets.Length; sheet++)
        {
            var on = sheets[sheet];
            if (on.Count == 0) continue;
            var roleOf = rules.Roles.ToDictionary(r => r.Role);
            var rows = on.GroupBy(v => split ? (sheet == 0 ? 0 : 1 + roleOf[v.Role].Row) : roleOf[v.Role].Row).OrderBy(g => g.Key)
                .Select(g => g.OrderBy(v => roleOf[v.Role].Column).ToList()).ToList();
            var blockWidth = rows.Max(r => r.Sum(v => W(v.Box)) + rules.ColumnGap * (r.Count - 1));
            var blockHeight = rows.Sum(r => r.Max(v => H(v.Box))) + rules.RowGap * (rows.Count - 1);
            var left = rules.AnchorRight ? rules.Safe.MaxX - rules.AnchorX - blockWidth : rules.Safe.MinX + rules.AnchorX;
            var top = rules.AnchorBottom ? rules.Safe.MinY + rules.AnchorY + blockHeight : rules.Safe.MaxY - rules.AnchorY;
            foreach (var row in rows)
            {
                var rowHeight = row.Max(v => H(v.Box));
                var rowWidth = row.Sum(v => W(v.Box)) + rules.ColumnGap * (row.Count - 1);
                var x = rules.RowJustify == "center" ? left + (blockWidth - rowWidth) / 2 : left;
                foreach (var v in row)
                {
                    var w = W(v.Box); var h = H(v.Box);
                    var minY = rules.RowAlign switch
                    {
                        "top" => top - h,
                        "center" => top - rowHeight / 2 - h / 2,
                        _ => top - rowHeight
                    };
                    v.Box = new Rect2(x, minY, x + w, minY + h);
                    v.Sheet = sheet;
                    x += w + rules.ColumnGap;
                    if (!v.Box.Inside(rules.Safe) || rules.NoGo.Any(z => z.Overlaps(v.Box))) ok = false;
                }
                top -= rowHeight + rules.RowGap;
            }
        }
        return ok;
    }

    private static double W(Rect2 r) => r.MaxX - r.MinX;
    private static double H(Rect2 r) => r.MaxY - r.MinY;

    private static void Number(PackageRules rules, PackageItem item, RoomInfo room, HashSet<string> taken, ref int nextSeq)
    {
        var sheets = item.Views.Select(v => v.Sheet).Distinct().Count();
        for (var i = 0; i < sheets; i++)
        {
            string number;
            if (rules.SheetNumber == "{Seq}")
            {
                do number = rules.SeqPrefix + (nextSeq++).ToString(new string('0', Math.Max(1, rules.SeqDigits)), CultureInfo.InvariantCulture);
                while (taken.Contains(number));
            }
            else
            {
                number = SheetRuleLearner.Fill(rules.SheetNumber, room) + (i > 0 ? "." + (i + 1) : "");
                if (taken.Contains(number))
                {
                    item.Status = PackageStatus.Blocked;
                    item.Reasons.Add($"sheet number {number} is taken by a sheet this workflow did not make");
                    return;
                }
            }
            taken.Add(number);
            item.SheetNumbers.Add(number);
            item.SheetNames.Add(SheetRuleLearner.Fill(rules.SheetName, room) + (sheets > 1 ? $" ({i + 1} of {sheets})" : ""));
        }
    }

    private static int NextSeq(PackageRules rules, HashSet<string> taken)
    {
        var max = 0;
        foreach (var n in taken)
        {
            if (!n.StartsWith(rules.SeqPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (int.TryParse(n.Substring(rules.SeqPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v > max) max = v;
        }
        return max + 1;
    }

    /// <summary>The outer loop pushed out by a distance (mitred corners), for the plan's crop.</summary>
    public static List<P2> Offset(IReadOnlyList<P2> loop, double distance)
    {
        var n = loop.Count;
        var result = new List<P2>();
        for (var i = 0; i < n; i++)
        {
            var a = loop[(i + n - 1) % n]; var b = loop[i]; var c = loop[(i + 1) % n];
            var n1 = Normal(b - a); var n2 = Normal(c - b);
            var bis = n1 + n2;
            var len = bis.Length;
            if (len < 1e-9) { result.Add(b + n1 * distance); continue; }
            var cos = (n1.X * bis.X + n1.Y * bis.Y) / len;
            result.Add(b + bis * (distance / (len * Math.Max(0.2, cos))));
        }
        return result;
    }

    /// <summary>Outward normal of an edge of a counter-clockwise loop.</summary>
    private static P2 Normal(P2 d)
    {
        var l = d.Length;
        return l < 1e-9 ? new P2(0, 0) : new P2(d.Y / l, -d.X / l);
    }

    public static string BoundaryDigest(RoomInfo room)
    {
        var shape = RoomShape.Of(room);
        var text = string.Join(";", new[] { shape.Outer }.Concat(shape.Holes).Select(l => string.Join(",", l.Select(p => string.Format(CultureInfo.InvariantCulture, "{0:0}/{1:0}", Math.Round(p.X / 5) * 5, Math.Round(p.Y / 5) * 5)))));
        return Hash(text);
    }

    private static string Digest(PackageRules rules, PackageItem item)
    {
        var sb = new StringBuilder();
        sb.Append(rules.Name).Append('|').Append(rules.Format).Append('|').Append(item.Room.UniqueId).Append('|').Append(BoundaryDigest(item.Room)).Append('|');
        foreach (var o in item.Room.Openings.OrderBy(o => o.UniqueId, StringComparer.Ordinal)) sb.Append(o.UniqueId).Append('=').Append(o.Fingerprint).Append(';');
        sb.Append(string.Join(",", item.SheetNumbers)).Append('|').Append(item.Choice);
        foreach (var v in item.Views) sb.Append('|').Append(v.Role).Append(':').Append(v.Name).Append(':').Append(v.Scale).Append(':').Append(v.Box.ToString());
        return Hash(sb.ToString());
    }

    private static string Hash(string text)
    {
        using var sha = SHA256.Create();
        return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(text)).Take(6).Select(b => b.ToString("x2")));
    }
}

/// <summary>"1.2" before "1.10"; text parts by ordinal, ignoring case.</summary>
public sealed class NaturalOrder : IComparer<string>
{
    public static readonly NaturalOrder Instance = new NaturalOrder();
    private static readonly Regex Parts = new Regex(@"\d+|\D+", RegexOptions.Compiled);

    public int Compare(string? x, string? y)
    {
        var a = Parts.Matches(x ?? ""); var b = Parts.Matches(y ?? "");
        for (var i = 0; i < Math.Min(a.Count, b.Count); i++)
        {
            var p = a[i].Value; var q = b[i].Value;
            var c = char.IsDigit(p[0]) && char.IsDigit(q[0])
                ? (p.Length > 15 || q.Length > 15 ? string.CompareOrdinal(p.PadLeft(30, '0'), q.PadLeft(30, '0')) : long.Parse(p, CultureInfo.InvariantCulture).CompareTo(long.Parse(q, CultureInfo.InvariantCulture)))
                : string.Compare(p, q, StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
        }
        return a.Count.CompareTo(b.Count);
    }
}
