using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;

namespace RevitFlux.Core.Packages;

/// <summary>A picture of the units to check before anything is made: outlines, numbers and which way each front faces.</summary>
public static class UnitMap
{
    public static string Svg(IReadOnlyList<UnitInfo> units)
    {
        var drawn = units.Where(u => u.Outline.Count >= 3).ToList();
        var svg = new StringBuilder();
        if (drawn.Count == 0) return "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 100 100\"/>";
        var all = drawn.SelectMany(u => u.Outline).ToList();
        double minX = all.Min(p => p.X), maxX = all.Max(p => p.X), minY = all.Min(p => p.Y), maxY = all.Max(p => p.Y);
        var k = 1400 / Math.Max(1, Math.Max(maxX - minX, maxY - minY));
        string N(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);
        string At(P2 p) => N((p.X - minX) * k + 50) + "," + N((maxY - p.Y) * k + 50);
        svg.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {N((maxX - minX) * k + 100)} {N((maxY - minY) * k + 100)}\" font-family=\"Segoe UI, sans-serif\" text-anchor=\"middle\">");
        svg.Append("<rect width=\"100%\" height=\"100%\" fill=\"#fff\"/>");
        foreach (var unit in drawn)
        {
            var frame = UnitFrame.Of(unit, out _);
            svg.Append($"<polygon points=\"{string.Join(" ", unit.Outline.Select(At))}\" fill=\"{(frame == null ? "#fde2e2" : "#e8f1fb")}\" stroke=\"#333\" stroke-width=\"1.5\"/>");
            var middle = new P2(unit.Outline.Average(p => p.X), unit.Outline.Average(p => p.Y));
            double x = (middle.X - minX) * k + 50, y = (maxY - middle.Y) * k + 50;
            if (frame != null)
            {
                // The thick line is the front.
                var front = frame.Reach(frame.Into).Lo;
                var across = frame.Reach(frame.Side);
                svg.Append($"<line x1=\"{At(frame.Side * across.Lo + frame.Into * front).Replace(",", "\" y1=\"")}\" x2=\"{At(frame.Side * across.Hi + frame.Into * front).Replace(",", "\" y2=\"")}\" stroke=\"#c0392b\" stroke-width=\"5\"/>");
            }
            var size = Math.Max(7, Math.Min(22, Math.Min(frame?.Width ?? 5000, frame?.Depth ?? 5000) * k / 5));
            var under = string.Join(" ", new[] { unit.Set, unit.Mirrored ? "mirrored" : null, frame == null ? "no front" : null }.Where(s => s != null));
            svg.Append($"<text x=\"{N(x)}\" y=\"{N(y)}\" font-size=\"{N(size)}\" font-weight=\"600\">{WebUtility.HtmlEncode(unit.Number)}</text>");
            if (under.Length > 0) svg.Append($"<text x=\"{N(x)}\" y=\"{N(y + size)}\" font-size=\"{N(size * 0.7)}\" fill=\"#555\">{WebUtility.HtmlEncode(under)}</text>");
        }
        return svg.Append("</svg>").ToString();
    }
}
