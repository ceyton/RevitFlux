using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitFlux.Core.Results;

/// <summary>One parameter as listed: two built-in parameters often share one display name.</summary>
public sealed class ParameterLabel
{
    public string Name = "";
    public string? BuiltIn;
    public bool IsShared;
    public long Id;
    /// <summary>The value as text; null = empty.</summary>
    public string? Value;
}

/// <summary>
/// Tells parameters with one name apart. Equal values keep the plain name (the rows say the same),
/// different values get the built-in name, "shared" or the id behind it.
/// </summary>
public static class ParameterLabels
{
    public static List<string> For(IReadOnlyList<ParameterLabel> rows)
    {
        var labels = rows.Select(r => r.Name).ToList();
        foreach (var group in Enumerable.Range(0, rows.Count).GroupBy(i => rows[i].Name, StringComparer.Ordinal))
        {
            var same = group.ToList();
            if (same.Count < 2 || same.Select(i => rows[i].Value).Distinct().Count() < 2) continue;

            foreach (var i in same) labels[i] = $"{rows[i].Name} ({Origin(rows[i])})";
            foreach (var clash in same.GroupBy(i => labels[i]).Where(g => g.Count() > 1).ToList())
                foreach (var i in clash) labels[i] = $"{rows[i].Name} ({Origin(rows[i])}, id {rows[i].Id})";
        }
        return labels;
    }

    private static string Origin(ParameterLabel row) =>
        row.BuiltIn ?? (row.IsShared ? "shared" : "id " + row.Id);
}
