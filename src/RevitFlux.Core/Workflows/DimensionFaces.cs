using System;
using System.Collections.Generic;
using System.Linq;
using RevitFlux.Core.Packages;

namespace RevitFlux.Core.Workflows;

/// <summary>
/// Chooses what a dimension measures: a direction every element has a face across, and the face of
/// each element. A dimension between faces that are not parallel is refused by Revit. No Revit types.
/// </summary>
public static class DimensionFaces
{
    private const double Parallel = 1e-3;

    public static readonly string[] Names = { "near", "far", "both", "center", "exterior", "interior" };

    /// <summary>
    /// The face normal all elements share that runs most along <paramref name="across"/> (from the
    /// first element to the last). Null when they have no parallel faces in the view.
    /// </summary>
    public static P2? Direction(P2 across, IReadOnlyList<IReadOnlyList<P2>> normals)
    {
        if (normals.Count == 0 || normals.Any(n => n.Count == 0)) return null;
        P2? best = null;
        var bestScore = -1.0;
        foreach (var raw in normals.OrderBy(n => n.Count).First())
        {
            if (raw.Length < 1e-9) continue;
            var n = raw * (1 / raw.Length);
            if (!normals.All(all => all.Any(o => IsParallel(n, o)))) continue;
            var along = n.X * across.X + n.Y * across.Y;
            if (Math.Abs(along) <= bestScore) continue;
            bestScore = Math.Abs(along);
            best = along < 0 ? n * -1 : n;
        }
        return best;
    }

    public static bool IsParallel(P2 a, P2 b)
    {
        var size = a.Length * b.Length;
        return size > 1e-12 && Math.Abs(a.X * b.Y - a.Y * b.X) / size < Parallel;
    }

    /// <summary>
    /// The offsets to dimension to, as indexes: near = facing <paramref name="towards"/> (the other
    /// end of the chain), far = the other side, both = the outermost two.
    /// </summary>
    public static List<int> Pick(IReadOnlyList<double> offsets, double towards, string face)
    {
        var order = Enumerable.Range(0, offsets.Count).OrderBy(i => Math.Abs(offsets[i] - towards)).ToList();
        if (order.Count == 0) return order;
        switch (face)
        {
            case "far": return new List<int> { order[order.Count - 1] };
            case "both":
                var min = order.OrderBy(i => offsets[i]).First();
                var max = order.OrderBy(i => offsets[i]).Last();
                return offsets[max] - offsets[min] < 0.5 ? new List<int> { min } : new List<int> { min, max };
            default: return new List<int> { order[0] };
        }
    }

    /// <summary>
    /// The text form of a reference into a link, changed so Revit accepts it for a dimension.
    /// The form CreateLinkReference gives names the link in a way NewDimension refuses in several
    /// Revit versions. Null when the text is no link reference.
    /// </summary>
    public static string? LinkReference(string stable)
    {
        var parts = (stable ?? "").Split(':');
        var result = parts[0];
        var found = false;
        foreach (var part in parts.Skip(1))
        {
            var text = part;
            if (part.IndexOf("RVTLINK", StringComparison.Ordinal) >= 0)
            {
                found = true;
                text = result.EndsWith(":0", StringComparison.Ordinal) ? "RVTLINK" : "0:RVTLINK";
            }
            result += ":" + text;
        }
        return found ? result : null;
    }
}
