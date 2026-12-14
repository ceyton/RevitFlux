using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Tools.Utilities;

/// <summary>Small readers shared by the newer multi-action tools: points in mm, ids, levels.</summary>
public static class Spec
{
    public const double Mm = 304.8;

    /// <summary>A point in mm as [x, y, z] or {x, y, z}; z defaults to 0. Returns feet.</summary>
    public static XYZ? Point(JToken? token)
    {
        switch (token)
        {
            case JArray a when a.Count >= 2:
                return new XYZ(a[0].Value<double>() / Mm, a[1].Value<double>() / Mm,
                    (a.Count > 2 ? a[2].Value<double>() : 0) / Mm);
            case JObject o when o["x"] != null && o["y"] != null:
                return new XYZ(o["x"]!.Value<double>() / Mm, o["y"]!.Value<double>() / Mm,
                    (o["z"]?.Value<double>() ?? 0) / Mm);
            default:
                return null;
        }
    }

    /// <summary>A point in feet as [x, y, z] mm, rounded to 0.1 mm.</summary>
    public static double[] ToMm(XYZ p) =>
        new[] { Math.Round(p.X * Mm, 1), Math.Round(p.Y * Mm, 1), Math.Round(p.Z * Mm, 1) };

    public static long Id(ElementId? id) => ToolHelpers.GetElementIdValue(id);

    public static Element? Get(Document doc, JToken? id) =>
        id == null || id.Type == JTokenType.Null ? null : doc.GetElement(ToolHelpers.ToElementId(id.Value<long>()));

    public static List<long> Ids(JToken? token) =>
        token is JArray a ? a.Select(x => x.Value<long>()).ToList() : new List<long>();

    /// <summary>The level given by levelId or levelName, otherwise the highest level at or below z.</summary>
    public static Level? Level(Document doc, JObject input, double zFt)
    {
        var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
            .OrderBy(l => l.Elevation).ToList();
        if (input["levelId"] != null) return Get(doc, input["levelId"]) as Level;
        if (input["levelName"]?.Value<string>() is string name)
            return levels.FirstOrDefault(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));
        return levels.LastOrDefault(l => l.Elevation <= zFt + 1e-6) ?? levels.FirstOrDefault();
    }

    /// <summary>Caps a list and says so: the count stays true, the omitted number is given.</summary>
    public static JObject Capped<T>(string name, IList<T> items, int max)
    {
        var o = new JObject { [name] = JArray.FromObject(items.Take(max)), ["count"] = items.Count };
        if (items.Count > max) o["omitted"] = items.Count - max;
        return o;
    }
}
