using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Autodesk.Revit.DB;

namespace RevitFlux.Tools.Utilities;

/// <summary>
/// A short hash of what makes an element "the same" for later work: its type, where it is and
/// what it hangs on (host, tagged element, link placement). Not its name or parameters such as
/// comments, so a renamed view or an edited comment does not count as a change. Lengths in
/// millimetres rounded to 1 mm, angles to 0.1°, so regeneration noise is not a change.
/// </summary>
public static class Fingerprint
{
    private const double Mm = 304.8;

    public static string? Of(Document doc, string uniqueId)
    {
        var e = doc.GetElement(uniqueId);
        return e == null ? null : Of(e);
    }

    public static string Of(Element e)
    {
        var parts = new List<string>();
        void Add(string name, object? value) => parts.Add(name + "=" + Convert.ToString(value, CultureInfo.InvariantCulture));
        try { Add("cat", e.Category?.Name); } catch (Exception) { }
        try { Add("type", TypeKey(e)); } catch (Exception) { }
        try
        {
            switch (e.Location)
            {
                case LocationPoint lp:
                    Add("at", P(lp.Point));
                    try { Add("rot", Math.Round(lp.Rotation * 180 / Math.PI, 1)); } catch (Exception) { }
                    break;
                case LocationCurve lc:
                    Add("from", P(lc.Curve.GetEndPoint(0)));
                    Add("to", P(lc.Curve.GetEndPoint(1)));
                    break;
            }
        }
        catch (Exception) { }
        switch (e)
        {
            case FamilyInstance fi:
                try { Add("host", fi.Host?.UniqueId); } catch (Exception) { }
                try { Add("mirrored", fi.Mirrored); Add("hand", fi.HandFlipped); Add("facing", fi.FacingFlipped); } catch (Exception) { }
                break;
            case IndependentTag tag:
                try { Add("head", P(tag.TagHeadPosition)); } catch (Exception) { }
                try { Add("leader", tag.HasLeader); } catch (Exception) { }
                try { Add("tags", string.Join(",", TaggedUniqueIds(tag))); } catch (Exception) { }
                break;
            case RevitLinkInstance link:
                try
                {
                    var t = link.GetTotalTransform();
                    Add("origin", P(t.Origin));
                    Add("x", D(t.BasisX));
                    Add("y", D(t.BasisY));
                }
                catch (Exception) { }
                break;
        }
        if (e.Location == null && e is not IndependentTag && e is not RevitLinkInstance)
        {
            try
            {
                var box = e.get_BoundingBox(null);
                if (box != null) Add("box", P(box.Min) + ";" + P(box.Max));
            }
            catch (Exception) { }
        }
        return Hash(string.Join("|", parts));
    }

    private static string TypeKey(Element e)
    {
        var typeId = e.GetTypeId();
        if (typeId == null || typeId == ElementId.InvalidElementId) return "";
        return e.Document.GetElement(typeId)?.UniqueId ?? "";
    }

    private static IEnumerable<string> TaggedUniqueIds(IndependentTag tag) =>
        tag.GetTaggedLocalElementIds().Select(id => tag.Document.GetElement(id)?.UniqueId ?? "").OrderBy(x => x, StringComparer.Ordinal);

    // Rounded, and never "-0": a coordinate that wobbles around zero is not a change.
    private static string N(double v, string format)
    {
        var r = Math.Round(v, format == "0" ? 0 : 3);
        if (r == 0) r = 0;
        return r.ToString(format, CultureInfo.InvariantCulture);
    }

    private static string P(XYZ p) => N(p.X * Mm, "0") + "," + N(p.Y * Mm, "0") + "," + N(p.Z * Mm, "0");

    private static string D(XYZ d) => N(d.X, "0.000") + "," + N(d.Y, "0.000") + "," + N(d.Z, "0.000");

    /// <summary>12 hex characters of SHA-256.</summary>
    public static string Hash(string text)
    {
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
        return string.Concat(bytes.Take(6).Select(b => b.ToString("x2")));
    }
}
