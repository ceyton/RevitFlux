using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using RevitFlux.Core.Workflows;

namespace RevitFlux.Core.Packages;

/// <summary>What the model holds that a plan must respect.</summary>
public sealed class UnitContext
{
    public string Model { get; set; } = "";
    public HashSet<string> SheetNumbers { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ViewNames { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Levels { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    /// <summary>An element with this UniqueId still exists.</summary>
    public Func<string, bool> Exists { get; set; } = _ => true;
    /// <summary>How a made sheet is now, in the same words as <see cref="MadeSheet.LeftAs"/>; null when it is gone.</summary>
    public Func<MadeSheet, string?> StateOf { get; set; } = m => m.LeftAs;
    /// <summary>Why a unit's outline could not be read again (link not loaded, room deleted).</summary>
    public Dictionary<string, string> Unread { get; set; } = new Dictionary<string, string>();
}

public static class UnitStatus
{
    public const string Ready = "ready";
    /// <summary>Can be made, but something does not fit: only when the user names it.</summary>
    public const string Look = "needsALook";
    public const string Blocked = "blocked";
    public const string Made = "made";
    /// <summary>Made before, the unit changed since: its sheets nobody edited can be updated.</summary>
    public const string Changed = "changed";
    /// <summary>The finished unit a set was learned from.</summary>
    public const string Sample = "sample";
}

public sealed class PlannedItem
{
    [JsonIgnore] public UnitItem Item { get; set; } = null!;
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public Rect2 Box { get; set; }
    public ViewPlace? Place { get; set; }
}

public sealed class PlannedSheet
{
    [JsonIgnore] public UnitSheet Sheet { get; set; } = null!;
    public string Number { get; set; } = "";
    public string Name { get; set; } = "";
    public List<PlannedItem> Items { get; } = new List<PlannedItem>();
    /// <summary>For a unit made before: the sheet that is there.</summary>
    [JsonIgnore] public MadeSheet? Made { get; set; }
    /// <summary>Somebody worked on the made sheet: it is left as it is.</summary>
    public bool Edited { get; set; }
}

public sealed class PlannedUnit
{
    [JsonIgnore] public UnitInfo Unit { get; set; } = null!;
    public string Number { get; set; } = "";
    public string State { get; set; } = "";
    public string Status { get; set; } = UnitStatus.Ready;
    /// <summary>Why it is blocked, or what does not fit.</summary>
    public List<string> Why { get; } = new List<string>();
    public List<string> Notes { get; } = new List<string>();
    public List<PlannedSheet> Sheets { get; } = new List<PlannedSheet>();
}

/// <summary>One line of what a person still has to do.</summary>
public sealed class CheckLine
{
    [JsonProperty("sheet")] public string Sheet { get; set; } = "";
    /// <summary>look: made, check it; person: not made.</summary>
    [JsonProperty("todo")] public string Todo { get; set; } = "look";
    [JsonProperty("what")] public string What { get; set; } = "";
    [JsonProperty("why")] public string Why { get; set; } = "";
}

public static class UnitPlanner
{
    public static PlannedUnit Plan(UnitSet set, UnitInfo unit, UnitRecord? record, UnitContext context, ISet<string>? numbersTaken = null)
    {
        var plan = new PlannedUnit { Unit = unit, Number = unit.Number, State = unit.State() };
        void Block(string why) { plan.Status = UnitStatus.Blocked; plan.Why.Add(why); }

        if (string.Equals(unit.Number, set.Sample.Number, StringComparison.OrdinalIgnoreCase)) { plan.Status = UnitStatus.Sample; return plan; }
        if (context.Unread.TryGetValue(unit.Number, out var unread)) { Block(unread); return plan; }
        var frame = UnitFrame.Of(unit, out var problem);
        if (frame == null) { Block(problem!); return plan; }
        var sample = UnitFrame.Of(set.Sample, out problem);
        if (sample == null) { Block("the sample " + problem); return plan; }
        if (!context.Levels.Contains(unit.Level)) { Block($"level '{unit.Level}' is not in this model"); return plan; }

        // Undone in Revit, or every sheet deleted: made again as if for the first time.
        if (record != null && record.Sheets.Values.All(s => context.StateOf(s) == null)) record = null;
        var before = record != null && record.Set == set.Name ? record : null;
        if (record != null && before == null) { Block($"was made with the set '{record.Set}'"); return plan; }
        if (before != null)
        {
            plan.Status = before.UnitState == plan.State ? UnitStatus.Made : UnitStatus.Changed;
            // Plans belong to a level for good.
            if (before.UnitState.Split('|').ElementAtOrDefault(1) != unit.Level) Block("moved to another level: its sheets have to be made again");
            if (before.UnitState.Split('|').ElementAtOrDefault(4) != unit.Number || before.UnitState.Split('|').ElementAtOrDefault(5) != unit.Name)
                plan.Notes.Add("its name changed: names on sheets and views are not changed");
        }

        if (Math.Abs(frame.Width - sample.Width) > 50 || Math.Abs(frame.Depth - sample.Depth) > 50)
            plan.Notes.Add($"{Metres(frame)}; the sample is {Metres(sample)}");
        if (RoomShape.Simplify(unit.Outline).Count != RoomShape.Simplify(set.Sample.Outline).Count) plan.Notes.Add("another outline than the sample");

        var numbers = numbersTaken ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Name -> the sample's view: one schedule may be on several sheets.
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var look = new List<string>();
        if (before == null && unit.Name.Trim().Length == 0 && set.Sheets.Any(s => s.NamePattern.Contains("{name}") || s.Items.Any(i => i.NamePattern.Contains("{name}"))))
            look.Add("has no name, but the sample's names hold one");
        foreach (var sheet in set.Sheets)
        {
            var planned = new PlannedSheet { Sheet = sheet, Number = UnitNames.Fill(sheet.NumberPattern, unit), Name = UnitNames.Fill(sheet.NamePattern, unit) };
            MadeSheet? made = null;
            if (before != null && before.Sheets.TryGetValue(sheet.Uid, out made))
            {
                planned.Made = made;
                var now = context.StateOf(made);
                if (now == null) plan.Notes.Add($"sheet {made.Number} is gone");
                planned.Edited = now == null || now != made.LeftAs;
            }
            else if (before != null) plan.Notes.Add($"sheet {planned.Number} was added to the set after this unit was made");
            else
            {
                if (!sheet.NumberPattern.Contains("{unit}")) Block($"sheet {sheet.Number}: its number does not hold the unit's number; give numberPattern with {{unit}}");
                else if (context.SheetNumbers.Contains(planned.Number)) Block($"sheet number {planned.Number} is taken");
                else if (!numbers.Add(planned.Number)) Block($"sheet number {planned.Number} would be used twice");
                if (!context.Exists(sheet.Uid)) Block($"the sample sheet {sheet.Number} is gone");
            }

            foreach (var item in sheet.Items.Where(i => i.Kind != UnitKinds.Manual))
            {
                var p = new PlannedItem { Item = item, Key = item.Key, Box = item.Box };
                planned.Items.Add(p);
                if (before == null && (item.ViewUid.Length > 0 ? !context.Exists(item.ViewUid) : item.Uids.Any(u => !context.Exists(u))))
                    Block($"{sheet.Number}: '{item.Name}' of the sample is gone; learn the set again");
                if (item.Kind != UnitKinds.Shared || item.What == "drafting")
                {
                    p.Name = UnitNames.Fill(item.NamePattern, unit);
                    if (before == null && context.ViewNames.Contains(p.Name)) Block($"a view named '{p.Name}' exists");
                    if (!names.TryGetValue(p.Name, out var first)) names[p.Name] = item.ViewUid;
                    else if (first != item.ViewUid) Block($"two views would be named '{p.Name}'");
                }
                if (item.Kind != UnitKinds.Moved) continue;
                if (item.Rule == null || item.Scale <= 0) { Block($"{sheet.Number}: '{item.Name}' has no learned place; learn the set again"); continue; }
                p.Place = item.Rule.On(frame, out var note);
                if (note != null) plan.Notes.Add($"{p.Name}: {note}");
                if (p.Place.Wide < 1 || p.Place.High < 1 || (p.Place.Far is double far && far - p.Place.Plane < 1)) { Block($"{p.Name}: nothing of the unit is left in it"); continue; }
                double w = p.Place.Wide / item.Scale, h = p.Place.High / item.Scale;
                if (item.Turned) (w, h) = (h, w);
                p.Box = Rect2.Around((item.Box.MinX + item.Box.MaxX) / 2, (item.Box.MinY + item.Box.MaxY) / 2, w, h);
                if (!p.Box.Inside(sheet.Paper) && item.Box.Inside(sheet.Paper)) look.Add($"{planned.Number}: '{p.Name}' is larger than the sheet at 1:{item.Scale}");
            }
            // Only overlaps the sample does not have.
            for (var i = 0; i < planned.Items.Count; i++)
                for (var j = i + 1; j < planned.Items.Count; j++)
                    if (planned.Items[i].Box.Overlaps(planned.Items[j].Box) && !planned.Items[i].Item.Box.Overlaps(planned.Items[j].Item.Box))
                        look.Add($"{planned.Number}: '{Label(planned.Items[i])}' would overlap '{Label(planned.Items[j])}'");
            plan.Sheets.Add(planned);
        }
        if (plan.Status == UnitStatus.Changed && plan.Sheets.All(s => s.Made == null || s.Edited)) plan.Notes.Add("every sheet was edited by hand: nothing to update");
        plan.Why.AddRange(look);
        if (plan.Status == UnitStatus.Ready && look.Count > 0) plan.Status = UnitStatus.Look;
        return plan;
    }

    /// <summary>What is left for a person after the unit is made, from what the sample shows.</summary>
    public static List<CheckLine> CheckList(PlannedUnit unit)
    {
        var lines = new List<CheckLine>();
        foreach (var sheet in unit.Sheets)
        {
            var number = sheet.Made?.Number ?? sheet.Number;
            if (sheet.Made != null && sheet.Edited)
            {
                lines.Add(new CheckLine { Sheet = number, Todo = "person", What = "whole sheet", Why = "edited by hand since it was made: not updated" });
                continue;
            }
            foreach (var item in sheet.Sheet.Items)
            {
                if (item.Kind == UnitKinds.Manual) { lines.Add(new CheckLine { Sheet = number, Todo = "person", What = item.Name, Why = item.Why }); continue; }
                if (item.Drawn is { Count: > 0 } && item.What != "drafting")
                    lines.Add(new CheckLine { Sheet = number, Todo = "person", What = UnitNames.Fill(item.NamePattern, unit.Unit), Why = "the sample has " + string.Join(", ", item.Drawn.Select(d => $"{d.Value} {d.Key}")) + " here: not made" });
                if (item.Look != null) lines.Add(new CheckLine { Sheet = number, What = UnitNames.Fill(item.NamePattern, unit.Unit), Why = item.Look });
            }
        }
        return lines;
    }

    public static string Digest(IEnumerable<PlannedUnit> units, UnitSet set, string model) =>
        UnitStore.Hash(JsonConvert.SerializeObject(units) + "|" + set.Digest() + "|" + model);

    private static string Label(PlannedItem p) => p.Name.Length > 0 ? p.Name : p.Item.Name;
    private static string Metres(UnitFrame f) => FormattableString.Invariant($"{f.Width / 1000:0.0} m wide, {f.Depth / 1000:0.0} m deep");
}
