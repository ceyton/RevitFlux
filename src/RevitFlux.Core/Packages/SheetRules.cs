using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using RevitFlux.Core.Workflows;

namespace RevitFlux.Core.Packages;

/// <summary>A viewport on the reference sheet, as the add-in reads it after regeneration.</summary>
public sealed class SheetViewport
{
    public long ViewId { get; set; }
    public string ViewName { get; set; } = "";
    /// <summary>FloorPlan, CeilingPlan, Section, Elevation, Detail, Legend, Schedule, ThreeD, DraftingView.</summary>
    public string ViewType { get; set; } = "";
    public int Scale { get; set; }
    /// <summary>The view's crop on the sheet (paper mm), without its label and marks.</summary>
    public Rect2 Box { get; set; }
    public string? Template { get; set; }
    /// <summary>The view's own type (ViewFamilyType name): new views of this role use it.</summary>
    public string? Family { get; set; }
    /// <summary>Sections and elevations: the direction the viewer looks, model plan (unit vector).</summary>
    public P2? ViewDirection { get; set; }
    /// <summary>How far the crop reaches beyond the room (model mm): plans beyond its extents,
    /// elevations beyond the wall's ends and the floor/ceiling.</summary>
    public double? CropMargin { get; set; }
}

/// <summary>Anything else on the reference sheet.</summary>
public sealed class SheetContent
{
    /// <summary>text, schedule, revisionSchedule, legend, image, other.</summary>
    public string Kind { get; set; } = "";
    public Rect2 Box { get; set; }
    public string? Text { get; set; }
}

public sealed class ReferenceSheet
{
    public long Id { get; set; }
    public string UniqueId { get; set; } = "";
    public string Number { get; set; } = "";
    public string Name { get; set; } = "";
    public string TitleBlockType { get; set; } = "";
    /// <summary>The title block's extents on the sheet (paper mm).</summary>
    public Rect2 Paper { get; set; }
    public List<SheetViewport> Viewports { get; set; } = new List<SheetViewport>();
    public List<SheetContent> Content { get; set; } = new List<SheetContent>();
}

/// <summary>One learned rule: what, the evidence, how sure, and whether the architect locked it.</summary>
public sealed class LearnedRule
{
    [JsonProperty("key")] public string Key { get; set; } = "";
    [JsonProperty("value")] public string Value { get; set; } = "";
    [JsonProperty("evidence")] public string Evidence { get; set; } = "";
    /// <summary>high: measured exactly; medium: one example, plausible; low: a default or a guess.</summary>
    [JsonProperty("confidence")] public string Confidence { get; set; } = "medium";
    [JsonProperty("locked", DefaultValueHandling = DefaultValueHandling.Ignore)] public bool Locked { get; set; }
}

/// <summary>A part a view plays in the package, and how it is drawn and placed.</summary>
public sealed class ViewRole
{
    /// <summary>plan, or elevation:&lt;example wall index&gt;.</summary>
    [JsonProperty("role")] public string Role { get; set; } = "";
    /// <summary>Elevations: the side of the example room the wall is on (N, E, S, W in its frame).</summary>
    [JsonProperty("side", NullValueHandling = NullValueHandling.Ignore)] public string? Side { get; set; }
    [JsonProperty("viewType")] public string ViewType { get; set; } = "";
    [JsonProperty("scale")] public int Scale { get; set; }
    [JsonProperty("template", NullValueHandling = NullValueHandling.Ignore)] public string? Template { get; set; }
    [JsonProperty("family", NullValueHandling = NullValueHandling.Ignore)] public string? Family { get; set; }
    /// <summary>The view's name with {Number} and {Name} for the room's, {Side} (North) or {S} (N) for the wall's.</summary>
    [JsonProperty("name")] public string NamePattern { get; set; } = "";
    [JsonProperty("row")] public int Row { get; set; }
    [JsonProperty("column")] public int Column { get; set; }
    [JsonProperty("cropMargin")] public double CropMargin { get; set; } = 300;
    /// <summary>The reference viewport's size on paper (mm): the example to compare against.</summary>
    [JsonProperty("width")] public double Width { get; set; }
    [JsonProperty("height")] public double Height { get; set; }
}

/// <summary>
/// The drawing logic learned from one reference sheet: what views a room gets, how they sit on
/// the sheet, their scale, template and names, and the sheet's own number and name. Learned from
/// one drawing, so every rule says its evidence and confidence and none becomes office policy.
/// </summary>
public sealed class PackageRules
{
    public const int CurrentFormat = 1;
    [JsonProperty("format")] public int Format { get; set; } = CurrentFormat;
    [JsonProperty("name")] public string Name { get; set; } = "";
    [JsonProperty("referenceSheet")] public string ReferenceSheet { get; set; } = "";
    [JsonProperty("referenceSheetUid")] public string ReferenceSheetUid { get; set; } = "";
    /// <summary>The model the rules were learned in (identity key).</summary>
    [JsonProperty("model")] public string Model { get; set; } = "";
    [JsonProperty("titleBlock")] public string TitleBlockType { get; set; } = "";
    [JsonProperty("paper")] public Rect2 Paper { get; set; }
    /// <summary>Where views may go (paper mm): the paper inside the printable margin.</summary>
    [JsonProperty("safe")] public Rect2 Safe { get; set; }
    /// <summary>Parts of the safe area views stay out of: the title strip, revision zone, schedules.</summary>
    [JsonProperty("noGo")] public List<Rect2> NoGo { get; set; } = new List<Rect2>();
    [JsonProperty("roles")] public List<ViewRole> Roles { get; set; } = new List<ViewRole>();
    /// <summary>bottom, top or center: how the views of a row line up.</summary>
    [JsonProperty("rowAlign")] public string RowAlign { get; set; } = "bottom";
    /// <summary>left or center: how rows line up with each other.</summary>
    [JsonProperty("rowJustify")] public string RowJustify { get; set; } = "left";
    [JsonProperty("columnGap")] public double ColumnGap { get; set; } = 20;
    [JsonProperty("rowGap")] public double RowGap { get; set; } = 20;
    /// <summary>The block's distance from the safe area's nearest edges (paper mm): from the left
    /// (or right, when <see cref="AnchorRight"/>) and from the top (or bottom). A larger room
    /// grows away from those edges, into the free part of the sheet.</summary>
    [JsonProperty("anchorX")] public double AnchorX { get; set; }
    [JsonProperty("anchorY")] public double AnchorY { get; set; }
    [JsonProperty("anchorRight", DefaultValueHandling = DefaultValueHandling.Ignore)] public bool AnchorRight { get; set; }
    [JsonProperty("anchorBottom", DefaultValueHandling = DefaultValueHandling.Ignore)] public bool AnchorBottom { get; set; }
    /// <summary>Sheet number: {Number} (room number), {Seq} (next free), or literal.</summary>
    [JsonProperty("sheetNumber")] public string SheetNumber { get; set; } = "{Seq}";
    [JsonProperty("sheetName")] public string SheetName { get; set; } = "{Number} - {Name}";
    /// <summary>For {Seq}: the prefix and the digits of the reference's number.</summary>
    [JsonProperty("seqPrefix")] public string SeqPrefix { get; set; } = "";
    [JsonProperty("seqDigits")] public int SeqDigits { get; set; } = 2;
    /// <summary>The room drawn on the reference sheet: the example every candidate is compared with.</summary>
    [JsonProperty("example")] public RoomInfo Example { get; set; } = new RoomInfo();
    /// <summary>Approved examples by variant: "same" and "mirrored" -> room UniqueId.</summary>
    [JsonProperty("approved")] public Dictionary<string, string> Approved { get; set; } = new Dictionary<string, string>();
    [JsonProperty("rules")] public List<LearnedRule> Rules { get; set; } = new List<LearnedRule>();
    /// <summary>What the reference holds that the package does not repeat, and why.</summary>
    [JsonProperty("notRepeated")] public List<string> NotRepeated { get; set; } = new List<string>();
    /// <summary>Scales a view may drop to when it does not fit (largest first); empty = the scale is locked.</summary>
    [JsonProperty("alternateScales")] public List<int> AlternateScales { get; set; } = new List<int>();

    public bool IsLocked(string key) => Rules.Any(r => r.Key == key && r.Locked);
}

/// <summary>Learns <see cref="PackageRules"/> from a reference sheet and the room it draws.</summary>
public static class SheetRuleLearner
{
    /// <summary>Paper margin when nothing says otherwise (mm).</summary>
    public const double DefaultMargin = 10;
    private static readonly int[] StandardScales = { 5, 10, 20, 25, 50, 100, 200 };

    public static PackageRules Learn(string name, ReferenceSheet sheet, RoomInfo room, IEnumerable<Rect2>? noGo = null, double margin = DefaultMargin)
    {
        var shape = RoomShape.Of(room);
        var rules = new PackageRules
        {
            Name = name, ReferenceSheet = sheet.Number, ReferenceSheetUid = sheet.UniqueId, TitleBlockType = sheet.TitleBlockType,
            Paper = sheet.Paper, Example = room
        };
        void Rule(string key, string value, string evidence, string confidence) =>
            rules.Rules.Add(new LearnedRule { Key = key, Value = value, Evidence = evidence, Confidence = confidence });

        rules.Safe = new Rect2(sheet.Paper.MinX + margin, sheet.Paper.MinY + margin, sheet.Paper.MaxX - margin, sheet.Paper.MaxY - margin);
        Rule("titleBlock", sheet.TitleBlockType, $"the title block of {sheet.Number}", "high");
        Rule("margin", F(margin) + " mm", margin == DefaultMargin ? "a default: printable margins cannot be read from the model" : "given", margin == DefaultMargin ? "low" : "high");
        // Schedules and revision tables already on the sheet hold their place on every sheet.
        foreach (var c in sheet.Content.Where(c => c.Kind is "schedule" or "revisionSchedule"))
            rules.NoGo.Add(c.Box);
        if (noGo != null) rules.NoGo.AddRange(noGo);
        Rule("noGo", $"{rules.NoGo.Count} zone(s)", rules.NoGo.Count == 0
            ? "none found: the title strip and revision zone of a title block are not readable from the model; give them as noGo if views could reach them"
            : "schedules on the reference sheet" + (noGo != null && noGo.Any() ? " and zones given" : ""), rules.NoGo.Count == 0 ? "low" : "medium");

        // Roles.
        var placed = new List<(SheetViewport vp, ViewRole role)>();
        var planCount = 0;
        foreach (var vp in sheet.Viewports)
        {
            ViewRole? role = null;
            if (vp.ViewType is "FloorPlan" or "CeilingPlan" or "AreaPlan" or "EngineeringPlan")
            {
                role = new ViewRole { Role = planCount == 0 ? "plan" : "plan" + (planCount + 1), ViewType = vp.ViewType };
                planCount++;
            }
            else if (vp.ViewType is "Section" or "Elevation" or "Detail" && vp.ViewDirection is P2 dir)
            {
                var wall = shape.Walls.FirstOrDefault(w => w.ViewDirection.X * dir.X + w.ViewDirection.Y * dir.Y > 0.99
                                                           && FacesWall(shape, w, vp));
                if (wall != null && placed.All(p => p.role.Role != "elevation:" + wall.Index))
                    role = new ViewRole { Role = "elevation:" + wall.Index, Side = wall.Side, ViewType = vp.ViewType };
                else rules.NotRepeated.Add($"{vp.ViewName}: looks at no wall of the room (or one already drawn)");
            }
            else rules.NotRepeated.Add($"{vp.ViewName}: a {Words(vp.ViewType)} is not drawn per room");
            if (role == null) continue;
            role.Scale = vp.Scale;
            role.Template = vp.Template;
            role.Family = vp.Family;
            role.NamePattern = Pattern(vp.ViewName, room);
            if (role.Side != null && vp.ViewDirection is P2 looks) role.NamePattern = SidePattern(role.NamePattern, looks);
            role.Width = vp.Box.MaxX - vp.Box.MinX;
            role.Height = vp.Box.MaxY - vp.Box.MinY;
            if (vp.CropMargin is double m) role.CropMargin = m;
            placed.Add((vp, role));
        }
        foreach (var c in sheet.Content.Where(c => c.Kind is "text" or "image" or "legend"))
            rules.NotRepeated.Add(c.Kind == "text" ? "a text note: notes are project-specific and never copied" : $"a {c.Kind}: placed by hand, not per room");
        if (placed.Count == 0) return rules;

        // Rows (top to bottom) and columns (left to right).
        var rows = new List<List<(SheetViewport vp, ViewRole role)>>();
        foreach (var p in placed.OrderByDescending(p => Mid(p.vp.Box).Y))
        {
            var row = rows.FirstOrDefault(r => r.Any(q => SameRow(q.vp.Box, p.vp.Box)));
            if (row == null) rows.Add(row = new List<(SheetViewport, ViewRole)>());
            row.Add(p);
        }
        for (var r = 0; r < rows.Count; r++)
        {
            var ordered = rows[r].OrderBy(p => p.vp.Box.MinX).ToList();
            for (var c = 0; c < ordered.Count; c++) { ordered[c].role.Row = r; ordered[c].role.Column = c; }
            rows[r] = ordered;
        }
        rules.Roles = placed.Select(p => p.role).OrderBy(r => r.Row).ThenBy(r => r.Column).ToList();

        // How a row lines up: measured on the rows with two or more views.
        var multi = rows.Where(r => r.Count > 1).ToList();
        string align = "bottom"; var alignConfidence = "low"; var alignEvidence = "a single view per row: nothing to line up";
        if (multi.Count > 0)
        {
            double Spread(Func<Rect2, double> f) => multi.Max(r => r.Max(p => f(p.vp.Box)) - r.Min(p => f(p.vp.Box)));
            var bottom = Spread(b => b.MinY); var top = Spread(b => b.MaxY); var center = Spread(b => (b.MinY + b.MaxY) / 2);
            var bestSpread = Math.Min(bottom, Math.Min(top, center));
            align = bestSpread == bottom ? "bottom" : bestSpread == top ? "top" : "center";
            alignConfidence = bestSpread <= 1 ? "high" : bestSpread <= 5 ? "medium" : "low";
            alignEvidence = $"{align} edges within {F(bestSpread)} mm across {multi.Sum(r => r.Count)} views";
        }
        rules.RowAlign = align;
        Rule("rowAlign", align, alignEvidence, alignConfidence);

        var gaps = rows.SelectMany(r => r.Zip(r.Skip(1), (a, b) => b.vp.Box.MinX - a.vp.Box.MaxX)).Where(g => g >= 0).ToList();
        if (gaps.Count > 0) rules.ColumnGap = Math.Round(Median(gaps), 1);
        Rule("columnGap", F(rules.ColumnGap) + " mm", gaps.Count > 0 ? $"median of {gaps.Count} gap(s): {string.Join(", ", gaps.Select(F))} mm" : "a default", gaps.Count > 1 && gaps.Max() - gaps.Min() <= 2 ? "high" : gaps.Count > 0 ? "medium" : "low");
        var rowGaps = rows.Zip(rows.Skip(1), (a, b) => a.Min(p => p.vp.Box.MinY) - b.Max(p => p.vp.Box.MaxY)).Where(g => g >= 0).ToList();
        if (rowGaps.Count > 0) rules.RowGap = Math.Round(Median(rowGaps), 1);
        Rule("rowGap", F(rules.RowGap) + " mm", rowGaps.Count > 0 ? $"between {rows.Count} rows" : "a default", rowGaps.Count > 0 ? "medium" : "low");

        var lefts = rows.Select(r => r.Min(p => p.vp.Box.MinX)).ToList();
        var centers = rows.Select(r => (r.Min(p => p.vp.Box.MinX) + r.Max(p => p.vp.Box.MaxX)) / 2).ToList();
        rules.RowJustify = rows.Count < 2 || lefts.Max() - lefts.Min() <= centers.Max() - centers.Min() ? "left" : "center";
        Rule("rowJustify", rules.RowJustify, rows.Count < 2 ? "one row" : $"row left edges within {F(lefts.Max() - lefts.Min())} mm, centres within {F(centers.Max() - centers.Min())} mm", rows.Count < 2 ? "low" : "medium");

        var block = Bounds(placed.Select(p => p.vp.Box));
        var fromLeft = block.MinX - rules.Safe.MinX; var fromRight = rules.Safe.MaxX - block.MaxX;
        var fromTop = rules.Safe.MaxY - block.MaxY; var fromBottom = block.MinY - rules.Safe.MinY;
        rules.AnchorRight = fromRight < fromLeft;
        rules.AnchorBottom = fromBottom < fromTop;
        rules.AnchorX = Math.Round(rules.AnchorRight ? fromRight : fromLeft, 1);
        rules.AnchorY = Math.Round(rules.AnchorBottom ? fromBottom : fromTop, 1);
        Rule("anchor", $"{F(rules.AnchorX)} mm from the {(rules.AnchorRight ? "right" : "left")}, {F(rules.AnchorY)} mm from the {(rules.AnchorBottom ? "bottom" : "top")} of the safe area",
            "the reference's views keep to these edges; a larger room grows away from them", "medium");

        foreach (var role in rules.Roles)
        {
            Rule($"{role.Role}.scale", "1:" + role.Scale, $"{Label(role)} on {sheet.Number}", "high");
            Rule($"{role.Role}.template", role.Template ?? "none", role.Template == null ? "no template on the reference view" : $"{Label(role)} uses it", role.Template == null ? "medium" : "high");
            Rule($"{role.Role}.name", role.NamePattern, role.NamePattern.Contains("{") ? "the room's number or name found in the view's name" : "the room's number and name are not in the view's name: every room's view would get this name; it gets a number added", role.NamePattern.Contains("{") ? "high" : "low");
            Rule($"{role.Role}.cropMargin", F(role.CropMargin) + " mm", "measured from the reference view's crop", "medium");
        }

        // Sheet number and name.
        var number = Pattern(sheet.Number, room);
        if (number.Contains("{Number}")) rules.SheetNumber = number;
        else
        {
            var m = Regex.Match(sheet.Number, @"^(.*?)(\d+)$");
            rules.SheetNumber = "{Seq}";
            rules.SeqPrefix = m.Success ? m.Groups[1].Value : sheet.Number + "-";
            rules.SeqDigits = m.Success ? m.Groups[2].Value.Length : 2;
        }
        Rule("sheetNumber", rules.SheetNumber == "{Seq}" ? $"{rules.SeqPrefix} + next free number ({rules.SeqDigits} digits)" : rules.SheetNumber,
            rules.SheetNumber == "{Seq}" ? $"{sheet.Number} holds no room number: the next free number after the highest {rules.SeqPrefix}…" : "the room number is in the sheet number",
            rules.SheetNumber == "{Seq}" ? "medium" : "high");
        rules.SheetName = Pattern(sheet.Name, room);
        Rule("sheetName", rules.SheetName, rules.SheetName.Contains("{") ? "the room's number or name found in the sheet name" : "no room in the sheet name: every sheet would get this name", rules.SheetName.Contains("{") ? "high" : "low");

        var largest = rules.Roles.Max(r => r.Scale);
        rules.AlternateScales = StandardScales.Where(s => s > largest).Take(2).ToList();
        Rule("alternateScales", string.Join(", ", rules.AlternateScales.Select(s => "1:" + s)), "the next standard scales, offered only when a room does not fit", "low");
        return rules;
    }

    /// <summary>Whether a section looks at this wall: its box on the sheet is about as wide as the wall at its scale.</summary>
    private static bool FacesWall(RoomShape shape, RoomWall wall, SheetViewport vp)
    {
        if (shape.Walls.Count(w => w.ViewDirection.X * wall.ViewDirection.X + w.ViewDirection.Y * wall.ViewDirection.Y > 0.99) == 1) return true;
        var width = (vp.Box.MaxX - vp.Box.MinX) * vp.Scale;
        return Math.Abs(width - wall.Length - 2 * (vp.CropMargin ?? 0)) <= Math.Max(200, wall.Length * 0.15);
    }

    /// <summary>A name with the room's number and name replaced by {Number} and {Name}.</summary>
    public static string Pattern(string text, RoomInfo room)
    {
        var result = text;
        if (!string.IsNullOrWhiteSpace(room.Number) && result.IndexOf(room.Number, StringComparison.Ordinal) >= 0)
            result = result.Replace(room.Number, "{Number}");
        if (!string.IsNullOrWhiteSpace(room.Name) && result.IndexOf(room.Name, StringComparison.OrdinalIgnoreCase) >= 0)
            result = Regex.Replace(result, Regex.Escape(room.Name), "{Name}", RegexOptions.IgnoreCase);
        return result;
    }

    /// <summary>The compass side a view looks at (model plan, north is up).</summary>
    public static string SideOf(P2 looks) =>
        Math.Abs(looks.Y) >= Math.Abs(looks.X) ? (looks.Y >= 0 ? "North" : "South") : (looks.X >= 0 ? "East" : "West");

    /// <summary>The side a view's name says, when it is the side the view looks at, becomes a
    /// placeholder: a turned room's views are then named after the walls they show.</summary>
    public static string SidePattern(string pattern, P2 looks)
    {
        var side = SideOf(looks);
        var word = new Regex($@"\b{side}\b", RegexOptions.IgnoreCase);
        if (word.IsMatch(pattern)) return word.Replace(pattern, "{Side}");
        return Regex.Replace(pattern, $@"\b{side[0]}\b", "{S}");
    }

    public static string FillSide(string pattern, P2 looks) =>
        pattern.Replace("{Side}", SideOf(looks)).Replace("{S}", SideOf(looks).Substring(0, 1));

    public static string Fill(string pattern, RoomInfo room) => pattern.Replace("{Number}", room.Number).Replace("{Name}", room.Name);

    private static bool SameRow(Rect2 a, Rect2 b)
    {
        var overlap = Math.Min(a.MaxY, b.MaxY) - Math.Max(a.MinY, b.MinY);
        return overlap > 0.5 * Math.Min(a.MaxY - a.MinY, b.MaxY - b.MinY);
    }

    private static P2 Mid(Rect2 r) => new P2((r.MinX + r.MaxX) / 2, (r.MinY + r.MaxY) / 2);
    public static Rect2 Bounds(IEnumerable<Rect2> boxes)
    {
        var list = boxes.ToList();
        return new Rect2(list.Min(b => b.MinX), list.Min(b => b.MinY), list.Max(b => b.MaxX), list.Max(b => b.MaxY));
    }

    private static double Median(List<double> values)
    {
        var s = values.OrderBy(v => v).ToList();
        return s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
    }

    private static string Label(ViewRole r) => r.Role.StartsWith("elevation", StringComparison.Ordinal) ? $"the {r.Side} elevation" : "the plan";
    private static string Words(string viewType) => Regex.Replace(viewType, "([a-z])([A-Z])", "$1 $2").ToLowerInvariant();
    internal static string F(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);
}
