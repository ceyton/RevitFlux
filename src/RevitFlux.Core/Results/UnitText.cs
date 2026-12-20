using System;
using System.Globalization;

namespace RevitFlux.Core.Results;

/// <summary>A number with its unit, as "297 mm": never a bare number in a unit the reader has to guess.</summary>
public static class UnitText
{
    public static string Format(double value, string? symbol)
    {
        var text = Number(value);
        if (string.IsNullOrWhiteSpace(symbol)) return text;
        return symbol == "°" || symbol == "%" ? text + symbol : text + " " + symbol!.Trim();
    }

    /// <summary>Four decimals from 1 up, six significant digits below, so small values do not become 0.</summary>
    public static string Number(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return value.ToString(CultureInfo.InvariantCulture);
        if (Math.Abs(value) < 1e-9) return "0";
        if (Math.Abs(value) >= 1) return Math.Round(value, 4).ToString("0.####", CultureInfo.InvariantCulture);
        return value.ToString("G6", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Units Revit has no symbol for because it writes them in a special way (feet and inches), while
    /// the converted number is a plain decimal. Null = not special; empty = a number without a unit.
    /// </summary>
    public static string? SpecialSymbol(string? unitTypeId)
    {
        var id = unitTypeId ?? "";
        var colon = id.LastIndexOf(':');
        if (colon >= 0) id = id.Substring(colon + 1);
        var dash = id.IndexOf('-');
        if (dash >= 0) id = id.Substring(0, dash);
        switch (id)
        {
            case "general":
            case "fixed":
                return "";
            case "feetFractionalInches": return "ft";
            case "fractionalInches": return "in";
            case "metersCentimeters": return "m";
            case "degreesMinutes": return "°";
            default: return null;
        }
    }
}
