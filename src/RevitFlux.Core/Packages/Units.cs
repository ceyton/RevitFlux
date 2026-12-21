using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using RevitFlux.Core.Workflows;

namespace RevitFlux.Core.Packages;

/// <summary>A tenant unit: outline in plan, which way its front faces, and where that came from.</summary>
public sealed class UnitInfo
{
    [JsonProperty("number")] public string Number { get; set; } = "";
    [JsonProperty("name")] public string Name { get; set; } = "";
    /// <summary>Level of this model its plans are drawn on.</summary>
    [JsonProperty("level")] public string Level { get; set; } = "";
    /// <summary>Corners in plan, mm, in this model's coordinates.</summary>
    [JsonProperty("outline")] public List<P2> Outline { get; set; } = new List<P2>();
    /// <summary>The direction the front faces (out of the unit), degrees counterclockwise from X. Null: not told yet.</summary>
    [JsonProperty("front", NullValueHandling = NullValueHandling.Ignore)] public double? Front { get; set; }
    [JsonProperty("mirrored")] public bool Mirrored { get; set; }
    /// <summary>The learned set this unit follows (corner, middle, large).</summary>
    [JsonProperty("set", NullValueHandling = NullValueHandling.Ignore)] public string? Set { get; set; }
    /// <summary>UniqueId of the room, area or filled region the outline is read from; null for corner points.</summary>
    [JsonProperty("source", NullValueHandling = NullValueHandling.Ignore)] public string? Source { get; set; }
    /// <summary>UniqueId of the link instance the source is in.</summary>
    [JsonProperty("link", NullValueHandling = NullValueHandling.Ignore)] public string? Link { get; set; }

    /// <summary>What a later change of the unit is seen by. Whole mm: reading a link again must not look like a change.</summary>
    public string State() => string.Join(";", Outline.Select(p => $"{Math.Round(p.X)},{Math.Round(p.Y)}"))
        + $"|{Level}|{(Front == null ? "" : Math.Round(Front.Value, 1).ToString(System.Globalization.CultureInfo.InvariantCulture))}|{Mirrored}|{Number}|{Name}";
}

/// <summary>
/// The unit's own directions: Y runs from the front into the unit, X along the front. A mirrored unit has
/// X the other way, so what is on the left of the sample is on the right here.
/// </summary>
public sealed class UnitFrame
{
    private UnitFrame(UnitInfo unit, P2 into) { Unit = unit; Into = into; }

    public UnitInfo Unit { get; }
    /// <summary>From the front into the unit, in the model.</summary>
    public P2 Into { get; }
    public P2 Side => RightOf(Into) * (Unit.Mirrored ? -1 : 1);

    /// <summary>Null, with the reason, when the unit has no usable outline or front.</summary>
    public static UnitFrame? Of(UnitInfo unit, out string? problem)
    {
        problem = null;
        if (unit.Outline.Count < 3) { problem = "has no outline"; return null; }
        if (unit.Front == null) { problem = "needs front: the direction its front faces"; return null; }
        var a = unit.Front.Value * Math.PI / 180;
        var want = new P2(Math.Cos(a), Math.Sin(a));
        var loop = RoomShape.SignedArea(unit.Outline) < 0 ? Enumerable.Reverse(unit.Outline).ToList() : unit.Outline;
        P2? best = null;
        double most = 0;
        for (var i = 0; i < loop.Count; i++)
        {
            var d = loop[(i + 1) % loop.Count] - loop[i];
            if (d.Length < 1) continue;
            // Counterclockwise: outside is on the right of each side.
            var outward = RightOf(d) * (1 / d.Length);
            var toward = Dot(outward, want);
            if (toward < 0.7 || toward * d.Length <= most) continue;
            most = toward * d.Length;
            best = outward;
        }
        if (best == null) { problem = "has no side that faces its front direction"; return null; }
        return new UnitFrame(unit, best.Value * -1);
    }

    public P2 ToLocal(P2 v) => new P2(Dot(v, Side), Dot(v, Into));
    public P2 ToModel(P2 v) => Side * v.X + Into * v.Y;

    /// <summary>How far the unit reaches along a direction, mm from the model origin.</summary>
    public (double Lo, double Hi) Reach(P2 along) => (Unit.Outline.Min(p => Dot(p, along)), Unit.Outline.Max(p => Dot(p, along)));

    public double Width { get { var r = Reach(Side); return r.Hi - r.Lo; } }
    public double Depth { get { var r = Reach(Into); return r.Hi - r.Lo; } }

    public static double Dot(P2 a, P2 b) => a.X * b.X + a.Y * b.Y;
    public static P2 RightOf(P2 up) => new P2(up.Y, -up.X);
}

/// <summary>
/// A place along one direction of a unit: a distance from its near or far edge, or a part of its size
/// when it is well inside. Fits a unit of another size without a guess about walls.
/// </summary>
public sealed class Along
{
    /// <summary>Nearer than this to an edge: a distance from that edge, not a part of the size.</summary>
    private const double NearEdge = 1000;

    /// <summary>lo | hi | part</summary>
    [JsonProperty("from")] public string From { get; set; } = "lo";
    [JsonProperty("value")] public double Value { get; set; }

    public static Along Of(double at, (double Lo, double Hi) reach)
    {
        double toLo = at - reach.Lo, toHi = at - reach.Hi;
        if (toLo < 0 || (toLo <= NearEdge && toLo <= -toHi)) return new Along { From = "lo", Value = toLo };
        if (toHi > 0 || -toHi <= NearEdge) return new Along { From = "hi", Value = toHi };
        return new Along { From = "part", Value = toLo / (reach.Hi - reach.Lo) };
    }

    public double At((double Lo, double Hi) reach) => From == "lo" ? reach.Lo + Value : From == "hi" ? reach.Hi + Value : reach.Lo + Value * (reach.Hi - reach.Lo);

    /// <summary>The same place counted along the opposite direction.</summary>
    public Along Flip() => From == "part" ? new Along { From = "part", Value = 1 - Value }
        : new Along { From = From == "lo" ? "hi" : "lo", Value = -Value };
}

/// <summary>
/// Where a view is, in plan: Axis is up on a plan's drawing, or where a section looks. Left and right are
/// measured along the drawing's right; Bottom and Top along a plan's up, or as heights above the level.
/// All mm from the model origin.
/// </summary>
public sealed class ViewPlace
{
    public bool Upright { get; set; }
    public P2 Axis { get; set; }
    public P2 Right => UnitFrame.RightOf(Axis);
    public double Left { get; set; }
    public double RightEdge { get; set; }
    public double Bottom { get; set; }
    public double Top { get; set; }
    /// <summary>Sections: the cut plane and the far clip along Axis; Far null = not clipped.</summary>
    public double Plane { get; set; }
    public double? Far { get; set; }
    /// <summary>A plan's shaped crop, corners in the model.</summary>
    public List<P2>? Shape { get; set; }

    public double Wide => RightEdge - Left;
    public double High => Top - Bottom;

    /// <summary>A model point from the drawing's own measures (plans), or on the cut plane (sections).</summary>
    public P2 Point(double right, double along) => Right * right + Axis * along;
}

/// <summary>How a sample's view sits on its unit, so the same view can be put on another one.</summary>
public sealed class ViewRule
{
    [JsonProperty("upright")] public bool Upright { get; set; }
    /// <summary>Axis in the unit's own directions, or in the model when <see cref="KeepTurn"/>.</summary>
    [JsonProperty("axis")] public P2 Axis { get; set; }
    /// <summary>The view stays square to the project, however the unit is turned.</summary>
    [JsonProperty("keepTurn")] public bool KeepTurn { get; set; }
    [JsonProperty("left")] public Along Left { get; set; } = new Along();
    [JsonProperty("right")] public Along RightEdge { get; set; } = new Along();
    /// <summary>Plans only; sections keep their heights above the level.</summary>
    [JsonProperty("bottom", NullValueHandling = NullValueHandling.Ignore)] public Along? Bottom { get; set; }
    [JsonProperty("top", NullValueHandling = NullValueHandling.Ignore)] public Along? Top { get; set; }
    [JsonProperty("from", NullValueHandling = NullValueHandling.Ignore)] public double? BottomHeight { get; set; }
    [JsonProperty("to", NullValueHandling = NullValueHandling.Ignore)] public double? TopHeight { get; set; }
    [JsonProperty("plane", NullValueHandling = NullValueHandling.Ignore)] public Along? Plane { get; set; }
    [JsonProperty("far", NullValueHandling = NullValueHandling.Ignore)] public Along? Far { get; set; }
    /// <summary>The crop follows the unit's outline at this distance (mm).</summary>
    [JsonProperty("follow", NullValueHandling = NullValueHandling.Ignore)] public double? Follow { get; set; }

    public static ViewRule Learn(ViewPlace seen, UnitFrame unit)
    {
        var across = unit.Reach(seen.Right);
        var along = unit.Reach(seen.Axis);
        var rule = new ViewRule
        {
            Upright = seen.Upright, Left = Along.Of(seen.Left, across), RightEdge = Along.Of(seen.RightEdge, across),
            // Square to the project although the unit is not: whoever drew it left it that way.
            KeepTurn = !seen.Upright && SquareToProject(seen.Axis) && !SquareToProject(unit.Into)
        };
        rule.Axis = rule.KeepTurn ? seen.Axis : unit.ToLocal(seen.Axis);
        if (seen.Upright)
        {
            rule.BottomHeight = seen.Bottom; rule.TopHeight = seen.Top;
            rule.Plane = Along.Of(seen.Plane, along);
            rule.Far = seen.Far is double far ? Along.Of(far, along) : null;
        }
        else
        {
            rule.Bottom = Along.Of(seen.Bottom, along); rule.Top = Along.Of(seen.Top, along);
            if (seen.Shape != null)
                rule.Follow = Math.Round((across.Lo - seen.Left + seen.RightEdge - across.Hi + along.Lo - seen.Bottom + seen.Top - along.Hi) / 4);
        }
        // Kept as for a unit that is not mirrored.
        if (unit.Unit.Mirrored && !rule.KeepTurn) rule.Swap();
        return rule;
    }

    public ViewPlace On(UnitFrame unit, out string? note)
    {
        note = null;
        var place = new ViewPlace { Upright = Upright, Axis = KeepTurn ? Axis : unit.ToModel(Axis) };
        var across = unit.Reach(place.Right);
        var along = unit.Reach(place.Axis);
        var (left, right) = unit.Unit.Mirrored && !KeepTurn ? (RightEdge.Flip(), Left.Flip()) : (Left, RightEdge);
        place.Left = left.At(across); place.RightEdge = right.At(across);
        if (Upright)
        {
            place.Bottom = BottomHeight ?? 0; place.Top = TopHeight ?? 3000;
            place.Plane = Plane!.At(along);
            place.Far = Far?.At(along);
        }
        else
        {
            place.Bottom = Bottom!.At(along); place.Top = Top!.At(along);
            if (Follow is double margin)
            {
                place.Shape = Outline.Grow(unit.Unit.Outline, margin);
                if (place.Shape == null) note = "the sample's crop follows the unit; this outline could not be followed, so the crop is a rectangle";
                else
                {
                    place.Left = place.Shape.Min(p => UnitFrame.Dot(p, place.Right)); place.RightEdge = place.Shape.Max(p => UnitFrame.Dot(p, place.Right));
                    place.Bottom = place.Shape.Min(p => UnitFrame.Dot(p, place.Axis)); place.Top = place.Shape.Max(p => UnitFrame.Dot(p, place.Axis));
                }
            }
        }
        return place;
    }

    private void Swap() { var l = Left; Left = RightEdge.Flip(); RightEdge = l.Flip(); }

    private static bool SquareToProject(P2 v) => Math.Abs(v.X * v.Y) < 1e-4;
}

public static class Outline
{
    /// <summary>The outline moved outward by a distance; null when the result crosses itself.</summary>
    public static List<P2>? Grow(IReadOnlyList<P2> outline, double by)
    {
        var p = RoomShape.Simplify(outline.ToList());
        if (p.Count < 3) return null;
        if (RoomShape.SignedArea(p) < 0) p.Reverse();
        var grown = new List<P2>();
        for (var i = 0; i < p.Count; i++)
        {
            P2 a = p[(i + p.Count - 1) % p.Count], b = p[i], c = p[(i + 1) % p.Count];
            P2 u = (b - a) * (1 / (b - a).Length), v = (c - b) * (1 / (c - b).Length);
            var cross = u.X * v.Y - u.Y * v.X;
            P2 n1 = UnitFrame.RightOf(u) * by, n2 = UnitFrame.RightOf(v) * by;
            if (Math.Abs(cross) < 1e-6) { grown.Add(b + n1); continue; }
            // Where the two moved sides meet.
            var start = b + n1;
            var d = b + n2 - start;
            grown.Add(start + u * ((d.X * v.Y - d.Y * v.X) / cross));
        }
        var ok = CropShape.Corners(grown, out _);
        return ok != null && RoomShape.SignedArea(ok) > 0 ? ok : null;
    }
}

/// <summary>Sheet and view names that carry a unit's number and name.</summary>
public static class UnitNames
{
    /// <summary>Added to a view name that does not hold the number, because Revit allows a name once.</summary>
    public const string Added = " - {unit}";

    /// <summary>The text with the unit's number and name replaced by {unit} and {name}.</summary>
    public static string Pattern(string text, UnitInfo unit)
    {
        var t = Swap(text, unit.Number, "{unit}");
        return unit.Name.Trim().Length >= 3 ? Swap(t, unit.Name, "{name}") : t;
    }

    public static string Fill(string pattern, UnitInfo unit) => pattern.Replace("{unit}", unit.Number).Replace("{name}", unit.Name);

    public static bool Carries(string text, UnitInfo unit) => Pattern(text, unit) != text;

    private static string Swap(string text, string word, string by) => string.IsNullOrWhiteSpace(word) ? text
        : Regex.Replace(text, "(?<![A-Za-z0-9])" + Regex.Escape(word.Trim()) + "(?![A-Za-z0-9])", by.Replace("$", "$$"), RegexOptions.IgnoreCase);
}
