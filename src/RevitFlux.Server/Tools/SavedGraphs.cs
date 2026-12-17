using System.Globalization;
using System.Text;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Server.Tools;

/// <summary>
/// Saved canvas graphs, offered by find_tools as ready-made workflows: a graph someone built
/// once (in any project) is found by its name, description, parameters and the tools it uses,
/// and runs with graph run + set. Read straight from ~/.revitflux/graphs; nothing is listed
/// up front, so they cost no tokens until searched.
/// </summary>
public static class SavedGraphs
{
    public sealed record Saved(string Name, string? Description, List<string> Parameters, List<string> Tools);

    public static string Folder =>
        Path.Combine(Environment.GetEnvironmentVariable("REVITFLUX_HOME") is { Length: > 0 } home ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".revitflux"), "graphs");

    public static List<Saved> All(string? folder = null)
    {
        folder ??= Folder;
        var list = new List<Saved>();
        if (!Directory.Exists(folder)) return list;
        foreach (var file in Directory.GetFiles(folder, "*.graph.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Take(500))
        {
            try
            {
                var o = JObject.Parse(File.ReadAllText(file));
                var nodes = o["nodes"] as JArray ?? new JArray();
                var parameters = new List<string>();
                foreach (var n in nodes.OfType<JObject>())
                {
                    var kind = n["kind"]?.ToString().ToLowerInvariant();
                    var name = n["name"]?.ToString();
                    if (string.IsNullOrWhiteSpace(name) || kind is not ("number" or "toggle" or "text")) continue;
                    parameters.Add(kind switch
                    {
                        "number" => $"{name}={Num(n["value"])}" + (n["min"] != null && n["max"] != null ? $" [{Num(n["min"])}..{Num(n["max"])}]" : ""),
                        "toggle" => $"{name}={(Num(n["value"]) == "0" ? "false" : "true")}",
                        _ => $"{name}='{n["text"]}'"
                    });
                }
                var tools = nodes.OfType<JObject>().Select(n => n["tool"]?.ToString()).Where(t => !string.IsNullOrEmpty(t)).Distinct().Select(t => t!).ToList();
                list.Add(new Saved(o["name"]?.ToString() ?? Path.GetFileName(file).Replace(".graph.json", ""), o["description"]?.ToString(), parameters, tools));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException) { /* skipped */ }
        }
        return list;
    }

    private static string Num(JToken? t) =>
        t == null ? "0" : t.Type is JTokenType.Float or JTokenType.Integer
            ? Math.Round(t.Value<double>(), 3).ToString("0.###", CultureInfo.InvariantCulture) : t.ToString();

    /// <summary>Graphs that match every word somewhere (name, description, parameter, tool), best first.</summary>
    public static List<Saved> Search(string[] words, string? folder = null)
    {
        if (words.Length == 0) return new List<Saved>();
        return All(folder)
            .Select(g => (g, score: Score(g, words)))
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score).ThenBy(x => x.g.Name, StringComparer.OrdinalIgnoreCase)
            .Take(3).Select(x => x.g).ToList();
    }

    private static int Score(Saved g, string[] words)
    {
        var name = g.Name.ToLowerInvariant();
        var rest = ((g.Description ?? "") + " " + string.Join(" ", g.Parameters) + " " + string.Join(" ", g.Tools).Replace('_', ' ')).ToLowerInvariant();
        var score = 0;
        foreach (var w in words)
        {
            if (Has(name, w)) score += 3;
            else if (Has(rest, w)) score += 1;
            else return 0;
        }
        return score;
    }

    /// <summary>Plain contains, also for a plural word ("walls" finds "Wall").</summary>
    private static bool Has(string text, string word) =>
        text.Contains(word) || (word.Length > 3 && word.EndsWith("s") && text.Contains(word.Substring(0, word.Length - 1)));

    /// <summary>One line per graph: how to run it and what can be set.</summary>
    public static string Lines(IEnumerable<Saved> graphs)
    {
        var sb = new StringBuilder();
        foreach (var g in graphs)
        {
            sb.Append("saved graph '").Append(g.Name).Append('\'');
            if (!string.IsNullOrWhiteSpace(g.Description)) sb.Append(": ").Append(g.Description!.Length > 120 ? g.Description.Substring(0, 117) + "..." : g.Description);
            sb.Append(" | preview, then apply: graph action=apply name='").Append(g.Name).Append('\'');
            if (g.Parameters.Count > 0) sb.Append(" set={").Append(string.Join(", ", g.Parameters.Take(8))).Append(g.Parameters.Count > 8 ? $", +{g.Parameters.Count - 8} more" : "").Append('}');
            sb.Append('\n');
        }
        return sb.ToString();
    }
}
