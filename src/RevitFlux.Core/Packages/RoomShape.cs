using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RevitFlux.Core.Packages;

/// <summary>A point in plan, millimetres.</summary>
public readonly struct P2
{
    public P2(double x, double y) { X = x; Y = y; }
    public double X { get; }
    public double Y { get; }
    public static P2 operator +(P2 a, P2 b) => new P2(a.X + b.X, a.Y + b.Y);
    public static P2 operator -(P2 a, P2 b) => new P2(a.X - b.X, a.Y - b.Y);
    public static P2 operator *(P2 a, double k) => new P2(a.X * k, a.Y * k);
    public double Length => Math.Sqrt(X * X + Y * Y);
    public P2 Rotate(double radians)
    {
        var c = Math.Cos(radians); var s = Math.Sin(radians);
        return new P2(X * c - Y * s, X * s + Y * c);
    }
    public override string ToString() => string.Format(CultureInfo.InvariantCulture, "({0:0},{1:0})", X, Y);
}

/// <summary>A door or opening of a room, as read from the model.</summary>
public sealed class RoomOpening
{
    public long Id { get; set; }
    public string UniqueId { get; set; } = "";
    /// <summary>Location in plan, mm.</summary>
    public P2 At { get; set; }
    public double Width { get; set; }
    public string Family { get; set; } = "";
    /// <summary>Changes when the opening moves, resizes or changes type: a later run reviews what it touches.</summary>
    public string Fingerprint { get; set; } = "";
}

/// <summary>Something fixed in the room that its drawings show: a basin, a WC, a shower.</summary>
public sealed class RoomFixture
{
    public long Id { get; set; }
    public string Category { get; set; } = "";
    public string Family { get; set; } = "";
    public P2 At { get; set; }
}

/// <summary>A room as the package workflow sees it. Read by the add-in; everything else is computed.</summary>
public sealed class RoomInfo
{
    public long Id { get; set; }
    public string UniqueId { get; set; } = "";
    public string Number { get; set; } = "";
    public string Name { get; set; } = "";
    public string Level { get; set; } = "";
    public string Phase { get; set; } = "";
    /// <summary>Boundary loops in plan, mm (outer and holes, any order or winding). Empty = not enclosed.</summary>
    public List<List<P2>> Loops { get; set; } = new List<List<P2>>();
    /// <summary>Room height (unbounded height), mm.</summary>
    public double Height { get; set; } = 2700;
    public List<RoomOpening> Openings { get; set; } = new List<RoomOpening>();
    public List<RoomFixture> Fixtures { get; set; } = new List<RoomFixture>();
    /// <summary>Names of the rooms across its walls (a corridor, a bedroom).</summary>
    public List<string> Adjacent { get; set; } = new List<string>();
    /// <summary>A floor plan of the room's level exists to host its views.</summary>
    public bool HasParentPlan { get; set; } = true;
}

public enum ShapeKind { Rectangle, LShape, Irregular, MultiLoop, Unenclosed }

/// <summary>One wall of the room, in the room's own frame, that an interior elevation looks at.</summary>
public sealed class RoomWall
{
    public int Index { get; set; }
    /// <summary>Which side of the room in its own frame: N (+y), E (+x), S (-y), W (-x), or an angle for a slanted wall.</summary>
    public string Side { get; set; } = "";
    public P2 Start { get; set; }
    public P2 End { get; set; }
    public double Length => (End - Start).Length;
    /// <summary>Unit vector the viewer looks along, in model plan coordinates (toward the wall).</summary>
    public P2 ViewDirection { get; set; }
}

/// <summary>
/// A room's shape, in its own frame: the frame's x axis runs along the room's longest wall, so a
/// rotated copy of a room has the same local shape. Holes, slanted walls and unenclosed rooms are
/// named, never guessed.
/// </summary>
public sealed class RoomShape
{
    /// <summary>Walls shorter than this get no elevation (a nib, a reveal).</summary>
    public const double MinElevationWall = 600;

    public ShapeKind Kind { get; private set; }
    public double Area { get; private set; }
    /// <summary>The frame's rotation from model plan, radians, in [0, π/2).</summary>
    public double Angle { get; private set; }
    /// <summary>Outer loop, simplified, counter-clockwise, model mm.</summary>
    public List<P2> Outer { get; private set; } = new List<P2>();
    public List<List<P2>> Holes { get; private set; } = new List<List<P2>>();
    /// <summary>Extents in the room's frame, mm: Width along the frame's x.</summary>
    public double Width { get; private set; }
    public double Depth { get; private set; }
    /// <summary>Corner of the local extents: local = Rotate(model - Origin, -Angle).</summary>
    public P2 Origin { get; private set; }
    /// <summary>A point inside the room (not in a hole), for elevation markers and checks.</summary>
    public P2? Interior { get; private set; }
    public List<RoomWall> Walls { get; private set; } = new List<RoomWall>();
    /// <summary>Area over the area of its extents: 1 for a rectangle.</summary>
    public double Fill { get; private set; }
    /// <summary>Edge lengths (mm, rounded to 10) and turns (+1 left, -1 right) from the longest edge, counter-clockwise.</summary>
    public List<(double length, int turn)> Signature { get; private set; } = new List<(double, int)>();
    public List<string> Notes { get; } = new List<string>();

    public P2 ToLocal(P2 model) => (model - Origin).Rotate(-Angle);
    public P2 ToModel(P2 local) => local.Rotate(Angle) + Origin;

    public static RoomShape Of(RoomInfo room)
    {
        var shape = new RoomShape();
        var loops = room.Loops.Where(l => l != null && l.Count >= 3).Select(Simplify).Where(l => l.Count >= 3 && Math.Abs(SignedArea(l)) > 1).ToList();
        if (loops.Count == 0)
        {
            shape.Kind = ShapeKind.Unenclosed;
            shape.Notes.Add("No closed boundary: the room is not enclosed or not placed.");
            return shape;
        }
        var outer = loops.OrderByDescending(l => Math.Abs(SignedArea(l))).First();
        if (SignedArea(outer) < 0) outer.Reverse();
        shape.Outer = outer;
        shape.Holes = loops.Where(l => !ReferenceEquals(l, outer)).Select(l => { if (SignedArea(l) > 0) l.Reverse(); return l; }).ToList();
        shape.Area = SignedArea(outer) - shape.Holes.Sum(h => Math.Abs(SignedArea(h)));

        // Frame: along the longest edge, folded into [0, 90°) so rotations by quarter turns agree.
        var longest = Edges(outer).OrderByDescending(e => (e.b - e.a).Length).First();
        var d = longest.b - longest.a;
        var angle = Math.Atan2(d.Y, d.X);
        angle %= Math.PI / 2;
        if (angle < 0) angle += Math.PI / 2;
        if (Math.PI / 2 - angle < 1e-6) angle = 0;
        shape.Angle = angle;
        var rotated = outer.Select(p => p.Rotate(-angle)).ToList();
        var minX = rotated.Min(p => p.X); var minY = rotated.Min(p => p.Y);
        shape.Origin = new P2(minX, minY).Rotate(angle);
        var local = outer.Select(shape.ToLocal).ToList();
        shape.Width = local.Max(p => p.X) - local.Min(p => p.X);
        shape.Depth = local.Max(p => p.Y) - local.Min(p => p.Y);
        shape.Fill = shape.Width * shape.Depth > 0 ? shape.Area / (shape.Width * shape.Depth) : 0;

        var rightAngles = Corners(local).All(c => Math.Abs(Math.Abs(c) - 90) < 1);
        shape.Kind = shape.Holes.Count > 0 ? ShapeKind.MultiLoop
            : local.Count == 4 && rightAngles ? ShapeKind.Rectangle
            : local.Count == 6 && rightAngles ? ShapeKind.LShape
            : ShapeKind.Irregular;
        if (shape.Holes.Count > 0) shape.Notes.Add($"{shape.Holes.Count} hole(s) in the boundary (a column or shaft): elevations of their faces are not drawn.");
        if (!rightAngles) shape.Notes.Add("Walls that are not at right angles.");

        shape.Signature = SignatureOf(local);
        shape.Interior = InteriorPoint(shape);
        if (shape.Interior == null) shape.Notes.Add("No interior point found: elevations cannot be placed.");

        var walls = Edges(outer).Select((e, i) => (e, i)).Where(x => (x.e.b - x.e.a).Length >= MinElevationWall).ToList();
        foreach (var (e, i) in walls)
        {
            var dir = e.b - e.a;
            // Counter-clockwise loop: the interior is to the left; the viewer looks right, at the wall.
            var outward = new P2(dir.Y, -dir.X) * (1 / dir.Length);
            var localOut = outward.Rotate(-angle);
            shape.Walls.Add(new RoomWall
            {
                Index = shape.Walls.Count,
                Side = SideOf(localOut),
                Start = e.a,
                End = e.b,
                ViewDirection = outward
            });
        }
        return shape;
    }

    private static string SideOf(P2 v)
    {
        if (v.Y > 0.999) return "N";
        if (v.X > 0.999) return "E";
        if (v.Y < -0.999) return "S";
        if (v.X < -0.999) return "W";
        return ((int)Math.Round(Math.Atan2(v.Y, v.X) * 180 / Math.PI)).ToString(CultureInfo.InvariantCulture) + "°";
    }

    public static double SignedArea(IReadOnlyList<P2> loop)
    {
        double a = 0;
        for (var i = 0; i < loop.Count; i++)
        {
            var p = loop[i]; var q = loop[(i + 1) % loop.Count];
            a += p.X * q.Y - q.X * p.Y;
        }
        return a / 2;
    }

    private static IEnumerable<(P2 a, P2 b)> Edges(IReadOnlyList<P2> loop)
    {
        for (var i = 0; i < loop.Count; i++) yield return (loop[i], loop[(i + 1) % loop.Count]);
    }

    /// <summary>Turn at each vertex, degrees (+ left, - right).</summary>
    private static IEnumerable<double> Corners(IReadOnlyList<P2> loop)
    {
        for (var i = 0; i < loop.Count; i++)
        {
            var a = loop[(i + loop.Count - 1) % loop.Count]; var b = loop[i]; var c = loop[(i + 1) % loop.Count];
            var u = b - a; var v = c - b;
            yield return Math.Atan2(u.X * v.Y - u.Y * v.X, u.X * v.X + u.Y * v.Y) * 180 / Math.PI;
        }
    }

    /// <summary>Drops repeated points, points on a straight run and slivers under 5 mm.</summary>
    public static List<P2> Simplify(List<P2> loop)
    {
        var pts = new List<P2>();
        foreach (var p in loop)
            if (pts.Count == 0 || (p - pts[pts.Count - 1]).Length > 5) pts.Add(p);
        if (pts.Count > 1 && (pts[0] - pts[pts.Count - 1]).Length <= 5) pts.RemoveAt(pts.Count - 1);
        var changed = true;
        while (changed && pts.Count > 3)
        {
            changed = false;
            for (var i = 0; i < pts.Count; i++)
            {
                var a = pts[(i + pts.Count - 1) % pts.Count]; var b = pts[i]; var c = pts[(i + 1) % pts.Count];
                var u = b - a; var v = c - b;
                var cross = Math.Abs(u.X * v.Y - u.Y * v.X) / Math.Max(1e-9, u.Length * v.Length);
                if (cross < 0.0035 && u.X * v.X + u.Y * v.Y > 0) // under 0.2°, same direction
                {
                    pts.RemoveAt(i);
                    changed = true;
                    break;
                }
            }
        }
        return pts;
    }

    private static List<(double, int)> SignatureOf(List<P2> local)
    {
        var n = local.Count;
        var edges = Enumerable.Range(0, n).Select(i => (local[(i + 1) % n] - local[i]).Length).ToList();
        var turns = Corners(local).ToList(); // turn at vertex i = between edge i-1 and edge i
        var start = edges.IndexOf(edges.Max());
        var sig = new List<(double, int)>();
        for (var k = 0; k < n; k++)
        {
            var i = (start + k) % n;
            sig.Add((Math.Round(edges[i] / 10) * 10, Math.Sign(Math.Round(turns[(i + 1) % n]))));
        }
        return sig;
    }

    public static bool Inside(IReadOnlyList<P2> loop, P2 p)
    {
        var inside = false;
        for (int i = 0, j = loop.Count - 1; i < loop.Count; j = i++)
        {
            var a = loop[i]; var b = loop[j];
            if ((a.Y > p.Y) != (b.Y > p.Y) && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
        }
        return inside;
    }

    public bool Contains(P2 p) => Outer.Count > 0 && Inside(Outer, p) && !Holes.Any(h => Inside(h, p));

    /// <summary>
    /// A point well inside: the centroid when it is in the room (and 300 mm clear of its walls),
    /// otherwise the middle of the widest run across the room at a few heights of its frame.
    /// </summary>
    private static P2? InteriorPoint(RoomShape s)
    {
        double cx = 0, cy = 0, a6 = 0;
        for (var i = 0; i < s.Outer.Count; i++)
        {
            var p = s.Outer[i]; var q = s.Outer[(i + 1) % s.Outer.Count];
            var cross = p.X * q.Y - q.X * p.Y;
            cx += (p.X + q.X) * cross; cy += (p.Y + q.Y) * cross; a6 += cross * 3;
        }
        if (Math.Abs(a6) > 1e-9)
        {
            var c = new P2(cx / a6, cy / a6);
            if (s.Contains(c) && Clearance(s, c) >= Math.Min(300, Math.Min(s.Width, s.Depth) / 4)) return c;
        }
        P2? best = null;
        double bestRun = 0;
        foreach (var f in new[] { 0.5, 0.25, 0.75, 0.375, 0.625, 0.125, 0.875 })
        {
            var y = s.Depth * f;
            var xs = new List<double>();
            foreach (var loop in new[] { s.Outer }.Concat(s.Holes))
            {
                var local = loop.Select(s.ToLocal).ToList();
                for (var i = 0; i < local.Count; i++)
                {
                    var a = local[i]; var b = local[(i + 1) % local.Count];
                    if ((a.Y > y) != (b.Y > y)) xs.Add(a.X + (y - a.Y) * (b.X - a.X) / (b.Y - a.Y));
                }
            }
            xs.Sort();
            for (var i = 0; i + 1 < xs.Count; i += 2)
            {
                var run = xs[i + 1] - xs[i];
                if (run > bestRun)
                {
                    bestRun = run;
                    best = s.ToModel(new P2((xs[i] + xs[i + 1]) / 2, y));
                }
            }
        }
        return best;
    }

    private static double Clearance(RoomShape s, P2 p)
    {
        var min = double.MaxValue;
        foreach (var loop in new[] { s.Outer }.Concat(s.Holes))
            foreach (var (a, b) in Edges(loop))
                min = Math.Min(min, DistanceToSegment(p, a, b));
        return min;
    }

    private static double DistanceToSegment(P2 p, P2 a, P2 b)
    {
        var ab = b - a; var len2 = ab.X * ab.X + ab.Y * ab.Y;
        var t = len2 <= 0 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * ab.X + (p.Y - a.Y) * ab.Y) / len2));
        return (p - (a + ab * t)).Length;
    }
}
