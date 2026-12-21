using System;
using System.Collections.Generic;
using System.Linq;
using RevitFlux.Core.Packages;

namespace RevitFlux.Core.Workflows;

/// <summary>A crop region given as corner points. Checked here so the reason of a refusal is clear. No Revit types.</summary>
public static class CropShape
{
    /// <summary>Revit makes no line shorter than about 0.8 mm.</summary>
    private const double Shortest = 1;

    /// <summary>The corners without a repeated last point; null with the reason when they make no crop region.</summary>
    public static List<P2>? Corners(IReadOnlyList<P2> points, out string? problem)
    {
        problem = null;
        var p = points.ToList();
        if (p.Count > 1 && (p[p.Count - 1] - p[0]).Length < Shortest) p.RemoveAt(p.Count - 1);
        if (p.Count < 3) { problem = "a crop shape needs 3 corners or more"; return null; }
        for (var i = 0; i < p.Count; i++)
            if ((p[(i + 1) % p.Count] - p[i]).Length < Shortest)
            {
                problem = $"corners {i + 1} and {(i + 1) % p.Count + 1} are the same point";
                return null;
            }
        for (var i = 0; i < p.Count; i++)
        {
            var a = p[i];
            var b = p[(i + 1) % p.Count];
            for (var j = i + 1; j < p.Count; j++)
            {
                // Neighbours share a corner; they only clash when one runs back over the other.
                var c = p[j];
                var d = p[(j + 1) % p.Count];
                var clash = j == i + 1 ? RunsBack(a, b, d) : (j + 1) % p.Count == i ? RunsBack(c, a, b) : Meet(a, b, c, d);
                if (clash) { problem = $"sides {i + 1} and {j + 1} cross or touch"; return null; }
            }
        }
        return p;
    }

    private static double Cross(P2 a, P2 b) => a.X * b.Y - a.Y * b.X;

    private static bool RunsBack(P2 a, P2 corner, P2 b)
    {
        P2 u = a - corner, v = b - corner;
        return Math.Abs(Cross(u, v)) < 1e-6 * u.Length * v.Length && u.X * v.X + u.Y * v.Y > 0;
    }

    private static bool Meet(P2 a, P2 b, P2 c, P2 d)
    {
        double d1 = Cross(b - a, c - a), d2 = Cross(b - a, d - a), d3 = Cross(d - c, a - c), d4 = Cross(d - c, b - c);
        if (d1 * d2 < 0 && d3 * d4 < 0) return true;
        return On(a, b, c, d1) || On(a, b, d, d2) || On(c, d, a, d3) || On(c, d, b, d4);
    }

    private static bool On(P2 a, P2 b, P2 p, double cross) => Math.Abs(cross) < 1e-6 * (b - a).Length
        && p.X >= Math.Min(a.X, b.X) - 1e-6 && p.X <= Math.Max(a.X, b.X) + 1e-6
        && p.Y >= Math.Min(a.Y, b.Y) - 1e-6 && p.Y <= Math.Max(a.Y, b.Y) + 1e-6;
}

/// <summary>
/// Where a section or elevation looks, in plan. Right is what is on the right of the drawing:
/// looking north, east is right.
/// </summary>
public sealed class ViewAim
{
    private ViewAim(P2 look) => Look = look * (1 / look.Length);

    public P2 Look { get; }
    public P2 Right => new P2(Look.Y, -Look.X);

    /// <summary>Along a direction, any length. Null for no direction.</summary>
    public static ViewAim? Along(P2 look) => look.Length < 1e-9 ? null : new ViewAim(look);

    public static ViewAim? Named(string? name)
    {
        switch (name?.Trim().ToLowerInvariant())
        {
            case "north": return new ViewAim(new P2(0, 1));
            case "south": return new ViewAim(new P2(0, -1));
            case "east": return new ViewAim(new P2(1, 0));
            case "west": return new ViewAim(new P2(-1, 0));
            default: return null;
        }
    }

    /// <summary>
    /// A section line from start to end looks to its left, so start is the left side of the drawing,
    /// as in view_crop. <paramref name="toRight"/> looks the other way.
    /// </summary>
    public static ViewAim? Line(P2 start, P2 end, bool toRight)
    {
        var d = end - start;
        return Along(toRight ? new P2(d.Y, -d.X) : new P2(-d.Y, d.X));
    }

    /// <summary>Square to a wall, from a point towards it. Null when the point is on the wall's line.</summary>
    public static ViewAim? At(P2 from, P2 wallStart, P2 wallEnd)
    {
        var d = wallEnd - wallStart;
        if (d.Length < 1e-9) return null;
        var n = new P2(-d.Y / d.Length, d.X / d.Length);
        var away = (wallStart.X - from.X) * n.X + (wallStart.Y - from.Y) * n.Y;
        return Math.Abs(away) < 1 ? null : new ViewAim(away > 0 ? n : n * -1);
    }

    /// <summary>How far to turn (radians, counterclockwise) from one direction to another.</summary>
    public static double Turn(P2 from, P2 to) => Math.Atan2(from.X * to.Y - from.Y * to.X, from.X * to.X + from.Y * to.Y);

    /// <summary>Degrees between -180 (left out) and 180.</summary>
    public static double Degrees(P2 direction)
    {
        var d = Math.Round(Math.Atan2(direction.Y, direction.X) * 180 / Math.PI, 3);
        return d <= -180 ? d + 360 : d + 0.0;
    }
}
