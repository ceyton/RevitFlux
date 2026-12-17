using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RevitFlux.Core.Packages;

/// <summary>
/// One of the eight ways to lay a room's frame over another's (quarter turns, with or without
/// a mirror). Maps a candidate's local point into the example's local frame.
/// </summary>
public sealed class FrameMap
{
    private readonly Func<P2, double, double, P2> _map;
    private readonly Func<P2, P2> _direction;

    private FrameMap(string name, bool mirrored, bool swaps, Func<P2, double, double, P2> map, Func<P2, P2> direction)
    {
        Name = name; Mirrored = mirrored; Swaps = swaps; _map = map; _direction = direction;
    }

    public string Name { get; }
    /// <summary>A mirror image: the room is handed the other way.</summary>
    public bool Mirrored { get; }
    /// <summary>Width and depth trade places.</summary>
    public bool Swaps { get; }

    /// <summary>A candidate local point (extents w × d) in the example's frame.</summary>
    public P2 Point(P2 p, double w, double d) => _map(p, w, d);
    /// <summary>A candidate local direction in the example's frame.</summary>
    public P2 Direction(P2 v) => _direction(v);

    public static readonly FrameMap[] All =
    {
        new FrameMap("as is", false, false, (p, w, d) => p, v => v),
        new FrameMap("turned 180°", false, false, (p, w, d) => new P2(w - p.X, d - p.Y), v => new P2(-v.X, -v.Y)),
        new FrameMap("turned 90°", false, true, (p, w, d) => new P2(d - p.Y, p.X), v => new P2(-v.Y, v.X)),
        new FrameMap("turned 270°", false, true, (p, w, d) => new P2(p.Y, w - p.X), v => new P2(v.Y, -v.X)),
        new FrameMap("mirrored", true, false, (p, w, d) => new P2(w - p.X, p.Y), v => new P2(-v.X, v.Y)),
        new FrameMap("mirrored, turned 180°", true, false, (p, w, d) => new P2(p.X, d - p.Y), v => new P2(v.X, -v.Y)),
        new FrameMap("mirrored, turned 90°", true, true, (p, w, d) => new P2(p.Y, p.X), v => new P2(v.Y, v.X)),
        new FrameMap("mirrored, turned 270°", true, true, (p, w, d) => new P2(d - p.Y, w - p.X), v => new P2(-v.Y, -v.X)),
    };
}

public enum MatchKind
{
    /// <summary>The same room as the example (turned is fine).</summary>
    Same,
    /// <summary>The example's mirror image: a separate variant to approve.</summary>
    Mirrored,
    /// <summary>Comparable in kind but different: needs its own review.</summary>
    Different
}

public sealed class RoomComparison
{
    public MatchKind Kind { get; set; }
    public FrameMap? Map { get; set; }
    /// <summary>Why it is not the same (or what is uncertain about the match).</summary>
    public List<string> Differences { get; } = new List<string>();
    public List<string> Notes { get; } = new List<string>();
    /// <summary>0..1: how much of the example could be checked and agreed.</summary>
    public double Confidence { get; set; }

    /// <summary>For each example wall (by index), the candidate wall that plays its part, or -1.</summary>
    public Dictionary<int, int> Walls { get; } = new Dictionary<int, int>();
}

/// <summary>
/// Compares a room with an approved example: boundary shape, doors (position and width),
/// fixtures (the services the drawings show) and neighbours, under each of the eight frame maps.
/// The best map that agrees wins; a proper turn makes it the same room, a mirror the mirrored
/// variant. What does not agree is named.
/// </summary>
public static class RoomMatch
{
    /// <summary>Tolerances: shape corners and size, door position, door width, fixture position (mm).</summary>
    public const double ShapeTolerance = 50;
    public const double DoorTolerance = 150;
    public const double DoorWidthTolerance = 50;
    public const double FixtureTolerance = 300;

    public static RoomComparison Compare(RoomInfo example, RoomShape exampleShape, RoomInfo candidate, RoomShape shape)
    {
        var result = new RoomComparison();
        if (shape.Kind == ShapeKind.Unenclosed)
        {
            result.Kind = MatchKind.Different;
            result.Differences.Add("not enclosed: no boundary to draw");
            return result;
        }
        if (shape.Kind != exampleShape.Kind)
        {
            result.Kind = MatchKind.Different;
            result.Differences.Add($"shape is {Describe(shape)}, the example is {Describe(exampleShape)}");
            return result;
        }

        (FrameMap map, List<string> diffs, double score, bool sized)? best = null;
        foreach (var map in FrameMap.All)
        {
            var (w, d) = map.Swaps ? (shape.Depth, shape.Width) : (shape.Width, shape.Depth);
            var diffs = new List<string>();
            if (Math.Abs(w - exampleShape.Width) > Tol(exampleShape.Width) || Math.Abs(d - exampleShape.Depth) > Tol(exampleShape.Depth))
            {
                diffs.Add(string.Format(CultureInfo.InvariantCulture, "size {0:0} × {1:0} mm, the example is {2:0} × {3:0} mm",
                    Math.Max(shape.Width, shape.Depth), Math.Min(shape.Width, shape.Depth),
                    Math.Max(exampleShape.Width, exampleShape.Depth), Math.Min(exampleShape.Width, exampleShape.Depth)));
                Consider(map, diffs, 0, false);
                continue;
            }
            var score = 1.0;
            var exCorners = exampleShape.Outer.Select(exampleShape.ToLocal).ToList();
            var corners = shape.Outer.Select(p => map.Point(shape.ToLocal(p), shape.Width, shape.Depth)).ToList();
            if (corners.Any(c => exCorners.Min(e => (e - c).Length) > Tol(Math.Max(exampleShape.Width, exampleShape.Depth))))
            {
                diffs.Add("the boundary turns differently");
                score -= 0.5;
            }
            score -= Pairs("door", example.Openings.Select(o => (exampleShape.ToLocal(o.At), o.Width, o.Family)).ToList(),
                candidate.Openings.Select(o => (map.Point(shape.ToLocal(o.At), shape.Width, shape.Depth), o.Width, o.Family)).ToList(),
                DoorTolerance, DoorWidthTolerance, diffs) * 0.3;
            score -= Pairs("fixture", example.Fixtures.Select(f => (exampleShape.ToLocal(f.At), 0.0, f.Category)).ToList(),
                candidate.Fixtures.Select(f => (map.Point(shape.ToLocal(f.At), shape.Width, shape.Depth), 0.0, f.Category)).ToList(),
                FixtureTolerance, double.MaxValue, diffs, byKind: true) * 0.2;
            Consider(map, diffs, score, true);
        }

        void Consider(FrameMap map, List<string> diffs, double score, bool sized)
        {
            // A map the room's size fits first (a turn that swaps width and depth only explains
            // a size difference); then fewest differences; then a proper turn before a mirror (a
            // room that is the same either way is the same room); then the higher score.
            if (best != null && best.Value.sized && !sized) return;
            if (best == null
                || (sized && !best.Value.sized)
                || diffs.Count < best.Value.diffs.Count
                || (diffs.Count == best.Value.diffs.Count && (!map.Mirrored && best.Value.map.Mirrored))
                || (diffs.Count == best.Value.diffs.Count && map.Mirrored == best.Value.map.Mirrored && score > best.Value.score))
                best = (map, diffs, score, sized);
        }

        var (chosen, differences, s, _) = best!.Value;
        result.Map = chosen;
        result.Differences.AddRange(differences);
        result.Kind = differences.Count > 0 ? MatchKind.Different : chosen.Mirrored ? MatchKind.Mirrored : MatchKind.Same;
        result.Confidence = Math.Max(0, Math.Min(1, s));
        if (example.Openings.Count == 0) { result.Notes.Add("the example has no doors to compare"); result.Confidence *= 0.8; }
        if (example.Fixtures.Count == 0) { result.Notes.Add("the example has no fixtures to compare"); result.Confidence *= 0.9; }
        var neighbours = new HashSet<string>(example.Adjacent, StringComparer.OrdinalIgnoreCase);
        if (neighbours.Count > 0 && !neighbours.SetEquals(candidate.Adjacent))
            result.Notes.Add($"neighbours differ: {string.Join(", ", candidate.Adjacent.DefaultIfEmpty("none"))} (example: {string.Join(", ", example.Adjacent)})");
        if (differences.Count == 0) MapWalls(exampleShape, shape, chosen, result);
        return result;
    }

    private static double Tol(double size) => Math.Max(ShapeTolerance, size * 0.02);

    /// <summary>Pairs features one to one; adds a difference per unmatched feature. Returns the share unmatched.</summary>
    private static double Pairs(string noun, List<(P2 at, double width, string kind)> example, List<(P2 at, double width, string kind)> candidate,
        double tolerance, double widthTolerance, List<string> diffs, bool byKind = false)
    {
        if (example.Count == 0 && candidate.Count == 0) return 0;
        var free = new List<(P2 at, double width, string kind)>(candidate);
        var missing = 0;
        foreach (var e in example)
        {
            var hit = free.Where(c => (c.at - e.at).Length <= tolerance && Math.Abs(c.width - e.width) <= widthTolerance
                                      && (!byKind || string.Equals(c.kind, e.kind, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(c => (c.at - e.at).Length).Take(1).ToList();
            if (hit.Count == 0) { missing++; continue; }
            free.Remove(hit[0]);
        }
        if (missing > 0) diffs.Add($"{missing} {noun}{(missing == 1 ? "" : "s")} of the example not found in the same place{(byKind ? "" : " and width")}");
        if (free.Count > 0) diffs.Add($"{free.Count} extra {noun}{(free.Count == 1 ? "" : "s")}");
        return (double)(missing + free.Count) / Math.Max(1, example.Count + candidate.Count);
    }

    /// <summary>Which candidate wall plays each example wall's part: same outward direction in
    /// the example's frame, nearest midpoint.</summary>
    private static void MapWalls(RoomShape example, RoomShape shape, FrameMap map, RoomComparison result)
    {
        var used = new HashSet<int>();
        foreach (var ew in example.Walls)
        {
            var eDir = ew.ViewDirection.Rotate(-example.Angle);
            var eMid = example.ToLocal((ew.Start + ew.End) * 0.5);
            var hit = shape.Walls
                .Where(w => !used.Contains(w.Index))
                .Select(w => (w, dir: map.Direction(w.ViewDirection.Rotate(-shape.Angle)), mid: map.Point(shape.ToLocal((w.Start + w.End) * 0.5), shape.Width, shape.Depth)))
                .Where(x => x.dir.X * eDir.X + x.dir.Y * eDir.Y > 0.99)
                .OrderBy(x => (x.mid - eMid).Length)
                .Select(x => x.w.Index)
                .DefaultIfEmpty(-1)
                .First();
            if (hit >= 0) used.Add(hit);
            result.Walls[ew.Index] = hit;
        }
    }

    public static string Describe(RoomShape s) => s.Kind switch
    {
        ShapeKind.Rectangle => "rectangular",
        ShapeKind.LShape => "L-shaped",
        ShapeKind.MultiLoop => "with holes",
        ShapeKind.Unenclosed => "not enclosed",
        _ => "irregular"
    };
}
