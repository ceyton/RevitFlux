using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitFlux.Core.Workflows;

/// <summary>Something on a sheet, with its box in paper mm. A view title is a part of its viewport.</summary>
public sealed class SheetPart
{
    public SheetPart(long id, string kind, Rect2 box) { Id = id; Kind = kind; Box = box; }
    public long Id { get; }
    /// <summary>viewport, title, schedule or text.</summary>
    public string Kind { get; }
    public Rect2 Box { get; }
}

/// <summary>Two parts of a sheet that cover each other, and by how much.</summary>
public sealed class SheetOverlap
{
    public SheetOverlap(SheetPart a, SheetPart b)
    {
        A = a;
        B = b;
        Width = Math.Round(Math.Min(a.Box.MaxX, b.Box.MaxX) - Math.Max(a.Box.MinX, b.Box.MinX), 1);
        Height = Math.Round(Math.Min(a.Box.MaxY, b.Box.MaxY) - Math.Max(a.Box.MinY, b.Box.MinY), 1);
    }

    public SheetPart A { get; }
    public SheetPart B { get; }
    public double Width { get; }
    public double Height { get; }
}

/// <summary>Checks a sheet: what covers what, and what leaves the title block. No Revit types.</summary>
public static class SheetLayout
{
    /// <summary>Less than this much paper is a shared edge, not an overlap.</summary>
    private const double Edge = 0.5;

    public static List<SheetOverlap> Overlaps(IReadOnlyList<SheetPart> parts)
    {
        var found = new List<SheetOverlap>();
        for (var i = 0; i < parts.Count; i++)
            for (var j = i + 1; j < parts.Count; j++)
            {
                // A title may stand in its own viewport.
                if (parts[i].Id == parts[j].Id || !parts[i].Box.Overlaps(parts[j].Box)) continue;
                var overlap = new SheetOverlap(parts[i], parts[j]);
                if (overlap.Width > Edge && overlap.Height > Edge) found.Add(overlap);
            }
        return found;
    }

    /// <summary>Parts that stick out of the title block by more than a shared edge.</summary>
    public static List<SheetPart> Outside(IEnumerable<SheetPart> parts, Rect2 titleBlock)
    {
        var limit = new Rect2(titleBlock.MinX - Edge, titleBlock.MinY - Edge, titleBlock.MaxX + Edge, titleBlock.MaxY + Edge);
        return parts.Where(p => !p.Box.Inside(limit)).ToList();
    }

    /// <summary>How far to move a box so its centre, or its top left corner, comes to a point.</summary>
    public static (double X, double Y) Move(Rect2 box, double x, double y, bool topLeft) => topLeft
        ? (x - box.MinX, y - box.MaxY)
        : (x - (box.MinX + box.MaxX) / 2, y - (box.MinY + box.MaxY) / 2);
}
