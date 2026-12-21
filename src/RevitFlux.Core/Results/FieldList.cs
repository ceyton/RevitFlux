using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitFlux.Core.Results;

/// <summary>
/// The fields a caller asks a list tool for. Known fields get one spelling, any other name is a
/// parameter. Every row carries the same keys, so the reply stays one compact table.
/// </summary>
public static class FieldList
{
    /// <summary>Fields that are not parameters. Coordinates and lengths are in mm.</summary>
    public static readonly IReadOnlyList<string> Known = new[]
    {
        "uniqueId", "name", "category", "typeName", "familyName", "location",
        "LocationX", "LocationY", "LocationZ",
        "StartX", "StartY", "StartZ", "EndX", "EndY", "EndZ", "Length"
    };

    /// <summary>Trimmed, without repeats and without the id, which every row has anyway.</summary>
    public static List<string> Normalize(IEnumerable<string?>? fields)
    {
        var result = new List<string>();
        foreach (var raw in fields ?? Enumerable.Empty<string?>())
        {
            var name = (raw ?? "").Trim();
            if (name.Length == 0 || Same(name, "id") || Same(name, "ElementId")) continue;
            name = Known.FirstOrDefault(k => Same(k, name)) ?? name;
            if (!result.Any(r => Same(r, name))) result.Add(name);
        }
        return result;
    }

    /// <summary>Asked-for names that are no known field and that no row had: most likely a typing error.</summary>
    public static List<string> Unknown(IEnumerable<string> fields, ICollection<string> found) =>
        fields.Where(f => !Known.Contains(f) && !found.Contains(f)).ToList();

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
