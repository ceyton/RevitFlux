using System;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Tools.Utilities;

/// <summary>
/// Reads and writes OverrideGraphicSettings from a compact JSON spec, shared by the element,
/// category and filter override tools. Keys (all optional):
/// color (every line and fill), lineColor (projection and cut lines), fillColor (surface and
/// cut fill), projectionLineColor/Weight/Pattern, cutLineColor/Weight/Pattern,
/// surfaceColor/Pattern, surfaceBackgroundColor/Pattern, cutFillColor/Pattern,
/// cutBackgroundColor/Pattern, halftone, transparency (0-100).
/// Colors: "#RRGGBB", "r,g,b" or [r,g,b]. Patterns: "solid", a pattern name or an id.
/// A fill color without a pattern gets the solid fill, otherwise Revit would draw nothing.
/// </summary>
public static class GraphicsSpec
{
    public const string Keys =
        "color, lineColor, fillColor, projectionLineColor/Weight/Pattern, cutLineColor/Weight/Pattern, " +
        "surfaceColor/Pattern, surfaceBackgroundColor/Pattern, cutFillColor/Pattern, cutBackgroundColor/Pattern, " +
        "halftone, transparency";

    /// <summary>Applies the spec onto <paramref name="o"/>. Returns an error or null.</summary>
    public static string? Apply(Document doc, JObject spec, OverrideGraphicSettings o)
    {
        try
        {
            var all = Col(spec["color"]);
            var lines = Col(spec["lineColor"]) ?? all;
            var fills = Col(spec["fillColor"]) ?? all;

            var c = Col(spec["projectionLineColor"]) ?? lines;
            if (c != null) o.SetProjectionLineColor(c);
            c = Col(spec["cutLineColor"]) ?? lines;
            if (c != null) o.SetCutLineColor(c);

            if (spec["projectionLineWeight"] != null) o.SetProjectionLineWeight(spec["projectionLineWeight"]!.Value<int>());
            if (spec["cutLineWeight"] != null) o.SetCutLineWeight(spec["cutLineWeight"]!.Value<int>());
            if (spec["projectionLinePattern"] != null) o.SetProjectionLinePatternId(LinePattern(doc, spec["projectionLinePattern"]!));
            if (spec["cutLinePattern"] != null) o.SetCutLinePatternId(LinePattern(doc, spec["cutLinePattern"]!));

            Fill(doc, spec, "surfaceColor", "surfacePattern", fills,
                x => o.SetSurfaceForegroundPatternColor(x), x => o.SetSurfaceForegroundPatternId(x), x => o.SetSurfaceForegroundPatternVisible(x));
            Fill(doc, spec, "surfaceBackgroundColor", "surfaceBackgroundPattern", null,
                x => o.SetSurfaceBackgroundPatternColor(x), x => o.SetSurfaceBackgroundPatternId(x), x => o.SetSurfaceBackgroundPatternVisible(x));
            Fill(doc, spec, "cutFillColor", "cutPattern", fills,
                x => o.SetCutForegroundPatternColor(x), x => o.SetCutForegroundPatternId(x), x => o.SetCutForegroundPatternVisible(x));
            Fill(doc, spec, "cutBackgroundColor", "cutBackgroundPattern", null,
                x => o.SetCutBackgroundPatternColor(x), x => o.SetCutBackgroundPatternId(x), x => o.SetCutBackgroundPatternVisible(x));

            if (spec["halftone"] != null) o.SetHalftone(spec["halftone"]!.Value<bool>());
            if (spec["transparency"] != null) o.SetSurfaceTransparency(spec["transparency"]!.Value<int>());
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private static void Fill(Document doc, JObject spec, string colorKey, string patternKey, Color? fallback,
        Action<Color> setColor, Action<ElementId> setPattern, Action<bool> setVisible)
    {
        var color = Col(spec[colorKey]) ?? fallback;
        var pattern = spec[patternKey];
        if (color != null) setColor(color);
        if (pattern != null)
        {
            var id = FillPattern(doc, pattern);
            setPattern(id);
            setVisible(id != ElementId.InvalidElementId);
        }
        else if (color != null)
        {
            setPattern(SolidFill(doc));
            setVisible(true);
        }
    }

    /// <summary>The non-default parts of an override, in spec keys.</summary>
    public static JObject Describe(Document doc, OverrideGraphicSettings o)
    {
        var j = new JObject();
        void C(string key, Color col) { if (col.IsValid) j[key] = Hex(col); }
        void W(string key, int w) { if (w > 0) j[key] = w; }
        void P(string key, ElementId id) { if (id != ElementId.InvalidElementId) j[key] = doc.GetElement(id)?.Name ?? ToolHelpers.GetElementIdValue(id).ToString(); }

        C("projectionLineColor", o.ProjectionLineColor);
        W("projectionLineWeight", o.ProjectionLineWeight);
        P("projectionLinePattern", o.ProjectionLinePatternId);
        C("cutLineColor", o.CutLineColor);
        W("cutLineWeight", o.CutLineWeight);
        P("cutLinePattern", o.CutLinePatternId);
        C("surfaceColor", o.SurfaceForegroundPatternColor);
        P("surfacePattern", o.SurfaceForegroundPatternId);
        C("surfaceBackgroundColor", o.SurfaceBackgroundPatternColor);
        P("surfaceBackgroundPattern", o.SurfaceBackgroundPatternId);
        C("cutFillColor", o.CutForegroundPatternColor);
        P("cutPattern", o.CutForegroundPatternId);
        C("cutBackgroundColor", o.CutBackgroundPatternColor);
        P("cutBackgroundPattern", o.CutBackgroundPatternId);
        if (o.Halftone) j["halftone"] = true;
        if (o.Transparency > 0) j["transparency"] = o.Transparency;
        return j;
    }

    public static Color? Col(JToken? t)
    {
        if (t == null || t.Type == JTokenType.Null) return null;
        int[] v;
        if (t is JArray arr) v = arr.Select(x => x.Value<int>()).ToArray();
        else if (t is JObject obj) v = new[] { obj["r"]!.Value<int>(), obj["g"]!.Value<int>(), obj["b"]!.Value<int>() };
        else
        {
            var s = t.Value<string>()!.Trim();
            if (s.StartsWith("#") && s.Length == 7)
                v = new[] { 1, 3, 5 }.Select(i => int.Parse(s.Substring(i, 2), NumberStyles.HexNumber)).ToArray();
            else
                v = s.Split(',', ';', ' ').Where(x => x.Length > 0).Select(x => int.Parse(x, CultureInfo.InvariantCulture)).ToArray();
        }
        if (v.Length != 3 || v.Any(x => x < 0 || x > 255))
            throw new ArgumentException($"Color '{t}' must be #RRGGBB, \"r,g,b\" or [r,g,b] with 0-255 values.");
        return new Color((byte)v[0], (byte)v[1], (byte)v[2]);
    }

    public static string Hex(Color c) => $"#{c.Red:X2}{c.Green:X2}{c.Blue:X2}";

    public static ElementId SolidFill(Document doc) =>
        new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
            .FirstOrDefault(fp => fp.GetFillPattern().IsSolidFill)?.Id ?? ElementId.InvalidElementId;

    public static ElementId FillPattern(Document doc, JToken t)
    {
        if (t.Type == JTokenType.Integer) return ToolHelpers.ToElementId(t.Value<long>());
        var name = t.Value<string>() ?? "";
        if (name.Length == 0 || name.Equals("none", StringComparison.OrdinalIgnoreCase)) return ElementId.InvalidElementId;
        if (name.Equals("solid", StringComparison.OrdinalIgnoreCase) || name.Equals("<Solid fill>", StringComparison.OrdinalIgnoreCase))
            return SolidFill(doc);
        var all = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>().ToList();
        // Drafting patterns scale with the view, which is what overrides normally want.
        var hit = all.Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.GetFillPattern().Target == FillPatternTarget.Drafting ? 0 : 1).FirstOrDefault();
        if (hit == null)
            throw new ArgumentException($"No fill pattern '{name}'. Some: {string.Join(", ", all.Select(p => p.Name).Distinct().Take(8))}.");
        return hit.Id;
    }

    public static ElementId LinePattern(Document doc, JToken t)
    {
        if (t.Type == JTokenType.Integer) return ToolHelpers.ToElementId(t.Value<long>());
        var name = t.Value<string>() ?? "";
        if (name.Equals("solid", StringComparison.OrdinalIgnoreCase)) return LinePatternElement.GetSolidPatternId();
        var hit = LinePatternElement.GetLinePatternElementByName(doc, name);
        if (hit == null)
            throw new ArgumentException($"No line pattern '{name}'.");
        return hit.Id;
    }
}
