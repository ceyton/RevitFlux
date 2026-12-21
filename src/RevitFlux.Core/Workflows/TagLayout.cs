using System;
using System.Collections.Generic;
using System.Linq;
using RevitFlux.Core.Packages;

namespace RevitFlux.Core.Workflows;

/// <summary>A tag as drawn: the box of its head (null when it could not be measured) and its leaders.</summary>
public sealed class TagShape
{
    public long Id { get; set; }
    public Rect2? Head { get; set; }
    /// <summary>Each leader from the head to its end, over the elbow when it has one.</summary>
    public List<List<P2>> Leaders { get; } = new List<List<P2>>();
}

/// <summary>Two things that cover each other in the view.</summary>
public sealed class TagOverlap
{
    public TagOverlap(long tag, long other, string kind) { Tag = tag; Other = other; Kind = kind; }
    public long Tag { get; }
    public long Other { get; }
    /// <summary>head-head, leader-head, leader-leader or head-door.</summary>
    public string Kind { get; }
}

/// <summary>Geometry of tags in a view (mm to the right and up): straight leaders and what covers what. No Revit types.</summary>
public static class TagLayout
{
    /// <summary>
    /// Straightens a leader with a free end. horizontal and vertical line the head up with the end;
    /// elbow keeps the head and bends the leader once at a right angle. Null = unknown way.
    /// </summary>
    public static (P2 Head, P2 Elbow)? Straighten(string how, P2 head, P2 end)
    {
        switch ((how ?? "").Trim().ToLowerInvariant())
        {
            case "horizontal":
                head = new P2(head.X, end.Y);
                return (head, Middle(head, end));
            case "vertical":
                head = new P2(end.X, head.Y);
                return (head, Middle(head, end));
            case "elbow":
                return (head, new P2(end.X, head.Y));
            default:
                return null;
        }
    }

    /// <summary>Every pair that covers each other. With <paramref name="only"/>, pairs with at least one of those tags.</summary>
    public static List<TagOverlap> Overlaps(IReadOnlyList<TagShape> tags, IReadOnlyList<Occupant> doors, ICollection<long>? only = null)
    {
        var found = new List<TagOverlap>();
        for (var i = 0; i < tags.Count; i++)
        {
            var a = tags[i];
            var wanted = only == null || only.Contains(a.Id);
            if (wanted && a.Head is Rect2 head)
                found.AddRange(doors.Where(d => d.Box.Overlaps(head)).Select(d => new TagOverlap(a.Id, d.Id, "head-door")));

            for (var j = i + 1; j < tags.Count; j++)
            {
                var b = tags[j];
                if (!wanted && !only!.Contains(b.Id)) continue;
                if (a.Head is Rect2 ha && b.Head is Rect2 hb && ha.Overlaps(hb)) found.Add(new TagOverlap(a.Id, b.Id, "head-head"));
                if (Hits(a, b.Head)) found.Add(new TagOverlap(a.Id, b.Id, "leader-head"));
                if (Hits(b, a.Head)) found.Add(new TagOverlap(b.Id, a.Id, "leader-head"));
                if (Pieces(a).Any(s => Pieces(b).Any(t => Cross(s.From, s.To, t.From, t.To))))
                    found.Add(new TagOverlap(a.Id, b.Id, "leader-leader"));
            }
        }
        return found;
    }

    private static P2 Middle(P2 a, P2 b) => new P2((a.X + b.X) / 2, (a.Y + b.Y) / 2);

    private static IEnumerable<(P2 From, P2 To)> Pieces(TagShape tag) =>
        tag.Leaders.SelectMany(l => l.Skip(1).Zip(l, (to, from) => (from, to)));

    private static bool Hits(TagShape leaders, Rect2? head) =>
        head is Rect2 box && Pieces(leaders).Any(s => Touches(box, s.From, s.To));

    /// <summary>The segment runs through the inside of the box (Liang-Barsky); running along an edge does not count.</summary>
    public static bool Touches(Rect2 box, P2 a, P2 b)
    {
        double t0 = 0, t1 = 1;
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        foreach (var (p, q) in new[] { (-dx, a.X - box.MinX), (dx, box.MaxX - a.X), (-dy, a.Y - box.MinY), (dy, box.MaxY - a.Y) })
        {
            if (Math.Abs(p) < 1e-12) { if (q <= 0) return false; continue; }
            var t = q / p;
            if (p < 0) t0 = Math.Max(t0, t); else t1 = Math.Min(t1, t);
        }
        return t1 - t0 > 1e-9;
    }

    /// <summary>True when the segments cross inside both; sharing an end point does not count.</summary>
    public static bool Cross(P2 a, P2 b, P2 c, P2 d)
    {
        double Side(P2 p, P2 q, P2 r) => (q.X - p.X) * (r.Y - p.Y) - (q.Y - p.Y) * (r.X - p.X);
        const double eps = 1e-6;
        double s1 = Side(a, b, c), s2 = Side(a, b, d), s3 = Side(c, d, a), s4 = Side(c, d, b);
        return ((s1 > eps && s2 < -eps) || (s1 < -eps && s2 > eps)) && ((s3 > eps && s4 < -eps) || (s3 < -eps && s4 > eps));
    }
}
