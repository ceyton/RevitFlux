using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Plugin.Graphs;

/// <summary>
/// The fields of an element a workflow binding compares and writes: its type, where it is, and
/// its editable instance parameters (by name, in Revit's internal units so a value written back
/// is exactly the value read). Lengths of the location are millimetres, rounded to 0.01 mm.
/// </summary>
internal static class ElementFields
{
    public const string Type = "type";
    public const string Location = "location";
    public const string Rotation = "rotation";
    public const string ParamPrefix = "p:";
    public const int MaxParameters = 80;
    private const double Mm = 304.8;

    /// <summary>Change on their own (numbering) or never set by a graph: not predicted, so never written.</summary>
    private static readonly HashSet<string> Volatile = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Mark" };

    public static Dictionary<string, JToken> Read(Element e, bool forPrediction = false)
    {
        var fields = new Dictionary<string, JToken>(StringComparer.Ordinal);
        try
        {
            var typeId = e.GetTypeId();
            if (typeId != ElementId.InvalidElementId && e.Document.GetElement(typeId) is ElementType type)
                fields[Type] = (type.FamilyName + ": " + type.Name).Trim(' ', ':');
        }
        catch (Exception) { /* no type */ }
        try
        {
            switch (e.Location)
            {
                case LocationPoint lp:
                    fields[Location] = P(lp.Point);
                    try { fields[Rotation] = Math.Round(lp.Rotation * 180 / Math.PI, 3); } catch (Exception) { }
                    break;
                case LocationCurve lc when lc.Curve is Line line:
                    fields[Location] = new JArray(P(line.GetEndPoint(0)), P(line.GetEndPoint(1)));
                    break;
            }
        }
        catch (Exception) { /* no location */ }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var twice = new HashSet<string>(StringComparer.Ordinal);
        var values = new List<(string name, JToken value)>();
        foreach (Parameter p in e.Parameters)
        {
            try
            {
                if (p.IsReadOnly || p.StorageType is StorageType.None or StorageType.ElementId) continue;
                var name = p.Definition?.Name;
                if (string.IsNullOrEmpty(name)) continue;
                if (!seen.Add(name!)) { twice.Add(name!); continue; }
                if (forPrediction && Volatile.Contains(name!)) continue;
                JToken? value = p.StorageType switch
                {
                    StorageType.Double => p.HasValue ? p.AsDouble() : JValue.CreateNull(),
                    StorageType.Integer => p.HasValue ? p.AsInteger() : JValue.CreateNull(),
                    StorageType.String => p.AsString() ?? "",
                    _ => null
                };
                if (value != null) values.Add((name!, value));
            }
            catch (Exception) { /* a parameter Revit cannot read */ }
        }
        // Two parameters with one name cannot be told apart by name: left out.
        foreach (var (name, value) in values.Where(v => !twice.Contains(v.name)).OrderBy(v => v.name, StringComparer.Ordinal).Take(MaxParameters))
            fields[ParamPrefix + name] = value;
        return fields;
    }

    /// <summary>A field's value for people: lengths in mm, other quantities in the project's unit.</summary>
    public static JToken? Display(Element e, string field, JToken? value)
    {
        if (value is not { Type: JTokenType.Float or JTokenType.Integer } || !field.StartsWith(ParamPrefix, StringComparison.Ordinal)) return value;
        try
        {
            var p = e.LookupParameter(field.Substring(ParamPrefix.Length));
            if (p == null || p.StorageType != StorageType.Double) return value;
            var spec = p.Definition.GetDataType();
            if (!UnitUtils.IsMeasurableSpec(spec)) return value;
            var unit = spec == SpecTypeId.Length ? UnitTypeId.Millimeters : p.GetUnitTypeId();
            var shown = Math.Round(UnitUtils.ConvertFromInternalUnits(value.Value<double>(), unit), 3)
                .ToString(System.Globalization.CultureInfo.InvariantCulture);
            return shown + " " + (unit == UnitTypeId.Millimeters ? "mm" : LabelUtils.GetLabelForUnit(unit).ToLowerInvariant());
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or ArgumentException)
        {
            return value;
        }
    }

    /// <summary>Writes one field; returns why it could not, or null. Must run in a transaction.</summary>
    public static string? Write(Element e, string field, JToken value)
    {
        try
        {
            if (field == Type) return WriteType(e, value.ToString());
            if (field == Location) return WriteLocation(e, value);
            if (field == Rotation)
            {
                if (e.Location is not LocationPoint lp) return "no point location";
                var delta = value.Value<double>() * Math.PI / 180 - lp.Rotation;
                if (Math.Abs(delta) < 1e-9) return null;
                var axis = Line.CreateBound(lp.Point, lp.Point + XYZ.BasisZ);
                return lp.Rotate(axis, delta) ? null : "Revit refused the rotation";
            }
            if (!field.StartsWith(ParamPrefix, StringComparison.Ordinal)) return "unknown field";
            var p = e.LookupParameter(field.Substring(ParamPrefix.Length));
            if (p == null || p.IsReadOnly) return "parameter not found or read-only";
            var ok = p.StorageType switch
            {
                StorageType.Double when value.Type != JTokenType.Null => p.Set(value.Value<double>()),
                StorageType.Integer when value.Type != JTokenType.Null => p.Set(value.Value<int>()),
                StorageType.String => p.Set(value.Type == JTokenType.Null ? "" : value.ToString()),
                _ => false
            };
            return ok ? null : "Revit refused the value";
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or ArgumentException or InvalidOperationException or FormatException)
        {
            return ex.Message;
        }
    }

    private static string? WriteType(Element e, string name)
    {
        foreach (var id in e.GetValidTypes())
        {
            if (e.Document.GetElement(id) is ElementType t && (t.FamilyName + ": " + t.Name).Trim(' ', ':') == name)
            {
                if (e.GetTypeId() != id) e.ChangeTypeId(id);
                return null;
            }
        }
        return $"no type '{name}' fits this element";
    }

    private static string? WriteLocation(Element e, JToken value)
    {
        switch (e.Location)
        {
            case LocationPoint lp when value is JArray { Count: 3 } p:
                lp.Point = X(p);
                return null;
            case LocationCurve lc when value is JArray { Count: 2 } ends && ends[0] is JArray a && ends[1] is JArray b:
                lc.Curve = Line.CreateBound(X(a), X(b));
                return null;
            default:
                return "the location cannot take this value";
        }
    }

    private static JArray P(XYZ p) => new JArray(Math.Round(p.X * Mm, 2), Math.Round(p.Y * Mm, 2), Math.Round(p.Z * Mm, 2));
    private static XYZ X(JToken p) => new XYZ(p[0]!.Value<double>() / Mm, p[1]!.Value<double>() / Mm, p[2]!.Value<double>() / Mm);
}
