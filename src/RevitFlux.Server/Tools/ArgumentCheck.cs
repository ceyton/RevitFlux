using System.Globalization;
using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace RevitFlux.Server.Tools;

/// <summary>
/// Checks a call's arguments against the tool's schema before it runs. Without it a misspelled
/// argument is silently ignored (a "dryrun" typo would make a real change) and a wrong type only
/// gives the model "An error occurred invoking ...".
/// </summary>
public static class ArgumentCheck
{
    /// <summary>Null when the arguments fit, else a message naming every problem and the signature.</summary>
    public static string? Problems(Tool tool, IEnumerable<KeyValuePair<string, JsonElement>>? arguments)
    {
        var schema = tool.InputSchema;
        if (!schema.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object)
            return null;
        var args = (arguments ?? Enumerable.Empty<KeyValuePair<string, JsonElement>>())
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

        var known = props.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var name in args.Keys.Where(k => !known.ContainsKey(k)))
        {
            var close = Closest(name, known.Keys);
            problems.Add(close != null ? $"unknown '{name}' (did you mean '{close}'?)" : $"unknown '{name}'");
        }
        foreach (var name in Required(schema).Where(r => !args.ContainsKey(r)))
            problems.Add($"missing '{name}'");
        foreach (var pair in args)
        {
            if (!known.TryGetValue(pair.Key, out var p) || p.ValueKind != JsonValueKind.Object) continue;
            var expected = Types(p);
            if (expected.Count > 0 && !Fits(pair.Value, expected, p))
                problems.Add($"'{pair.Key}' must be {string.Join(" or ", expected.Where(t => t != "null"))}, got {Kind(pair.Value)}");
        }
        return problems.Count == 0 ? null
            : $"Invalid arguments, nothing was run: {string.Join("; ", problems)}.\n{ToolCatalog.Signature(tool)}";
    }

    internal static HashSet<string> Required(JsonElement schema) =>
        schema.TryGetProperty("required", out var r) && r.ValueKind == JsonValueKind.Array
            ? r.EnumerateArray().Select(x => x.GetString()!).ToHashSet()
            : new HashSet<string>();

    private static List<string> Types(JsonElement schema) =>
        !schema.TryGetProperty("type", out var t) ? new List<string>()
        : t.ValueKind == JsonValueKind.Array ? t.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
        : new List<string> { t.GetString() ?? "" };

    private static bool Fits(JsonElement value, List<string> types, JsonElement schema)
    {
        // An optional argument may always be null: it means "not given".
        if (value.ValueKind == JsonValueKind.Null) return true;
        foreach (var type in types)
        {
            switch (type)
            {
                case "string" when value.ValueKind == JsonValueKind.String:
                case "boolean" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                case "object" when value.ValueKind == JsonValueKind.Object:
                case "number" when value.ValueKind == JsonValueKind.Number:
                case "integer" when value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _):
                    return true;
                // The SDK reads numbers written as strings.
                case "number" when value.ValueKind == JsonValueKind.String
                                   && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out _):
                case "integer" when value.ValueKind == JsonValueKind.String
                                    && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _):
                    return true;
                case "array" when value.ValueKind == JsonValueKind.Array:
                    if (!schema.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Object) return true;
                    var itemTypes = Types(items);
                    return itemTypes.Count == 0 || value.EnumerateArray().All(v => Fits(v, itemTypes, items));
            }
        }
        return false;
    }

    private static string Kind(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => "a string",
        JsonValueKind.Number => value.TryGetInt64(out _) ? "an integer" : "a number",
        JsonValueKind.True or JsonValueKind.False => "a boolean",
        JsonValueKind.Array => "an array" + (value.EnumerateArray().Select(Kind).FirstOrDefault(k => k != "an integer") is { } inner
            ? $" with {inner}" : ""),
        JsonValueKind.Object => "an object",
        _ => value.ValueKind.ToString().ToLowerInvariant()
    };

    /// <summary>The known name a typo most likely meant: same letters ignoring case, or at most two edits.</summary>
    public static string? Closest(string name, IEnumerable<string> known)
    {
        string? best = null;
        var bestDistance = int.MaxValue;
        foreach (var k in known)
        {
            if (string.Equals(k, name, StringComparison.OrdinalIgnoreCase)) return k;
            var d = Distance(name.ToLowerInvariant(), k.ToLowerInvariant());
            if (d < bestDistance) { bestDistance = d; best = k; }
        }
        return bestDistance <= Math.Max(1, Math.Min(2, name.Length / 4)) ? best : null;
    }

    private static int Distance(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }
}
