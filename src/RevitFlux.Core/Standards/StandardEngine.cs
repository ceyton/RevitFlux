using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Core.Standards;

/// <summary>One element as an audit sees it: what the add-in read from the model.</summary>
public sealed class ModelItem
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    /// <summary>Views: the view type (FloorPlan, Section, ...).</summary>
    public string? ViewType { get; set; }
    /// <summary>Views: the view template's name, or null.</summary>
    public string? Template { get; set; }
    /// <summary>The parameters a rule asked for, by name (null: the element has no such parameter).</summary>
    public Dictionary<string, string?> Params { get; set; } = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>What the add-in read for one audit: items per target, and measures.</summary>
public sealed class ModelSnapshot
{
    public Dictionary<string, List<ModelItem>> Items { get; } = new Dictionary<string, List<ModelItem>>(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> Measures { get; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    /// <summary>The elements behind a measure, where it has any (warnings: the failing elements).</summary>
    public Dictionary<string, List<long>> MeasureIds { get; } = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>What a standard needs read from the model: targets, their parameters, measures.</summary>
public sealed class SnapshotNeeds
{
    public Dictionary<string, HashSet<string>> Targets { get; } = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Measures { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public bool ViewTemplates { get; set; }
}

public sealed class AuditFinding
{
    public string Rule { get; set; } = "";
    public string Title { get; set; } = "";
    public string Severity { get; set; } = "warning";
    public string Message { get; set; } = "";
    public int Count { get; set; }
    public List<long> Ids { get; set; } = new List<long>();
    /// <summary>Ids left out of <see cref="Ids"/> to keep the reply short; never hidden silently.</summary>
    public int IdsOmitted { get; set; }
    /// <summary>A few names of the elements, to read without another call.</summary>
    public List<string> Examples { get; set; } = new List<string>();
    public bool Fixable { get; set; }
}

public sealed class AuditReport
{
    public string Standard { get; set; } = "";
    public int Score { get; set; }
    public string Grade { get; set; } = "";
    public int RulesChecked { get; set; }
    public List<AuditFinding> Findings { get; } = new List<AuditFinding>();
    public List<string> Passed { get; } = new List<string>();
    /// <summary>Rules that could not be checked, with why (bad regex, unknown measure).</summary>
    public List<string> Skipped { get; } = new List<string>();
}

/// <summary>One change a fix would make.</summary>
public sealed class FixAction
{
    public string Rule { get; set; } = "";
    public long Id { get; set; }
    /// <summary>rename, set (a parameter), template.</summary>
    public string Kind { get; set; } = "";
    public string? Parameter { get; set; }
    public string Before { get; set; } = "";
    public string After { get; set; } = "";
}

/// <summary>
/// Checks a model snapshot against an office standard and plans fixes. Pure: no Revit here, so
/// every rule can be tested; the add-in only reads the model and applies the planned changes.
/// Regular expressions run with a timeout, so a bad rule cannot hang Revit.
/// </summary>
public static class StandardEngine
{
    public static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    public static readonly string[] KnownTargets = { "views", "sheets", "levels", "grids", "rooms", "families", "types", "materials", "filters", "worksets" };

    public static readonly string[] KnownMeasures =
        { "warnings", "in_place_families", "cad_imports", "unplaced_rooms", "unplaced_views", "sheets_without_views", "unused_families", "groups", "imported_line_patterns" };

    /// <summary>Problems that make a rule unusable: unknown check, missing target or measure, bad regex.</summary>
    public static List<string> Validate(OfficeStandard standard)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(standard.Name)) problems.Add("The standard needs a name.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in standard.Rules)
        {
            var label = string.IsNullOrEmpty(rule.Id) ? "(a rule without id)" : rule.Id;
            if (string.IsNullOrWhiteSpace(rule.Id)) problems.Add("Every rule needs an id.");
            else if (!ids.Add(rule.Id)) problems.Add($"Two rules have the id '{rule.Id}'.");
            if (!RuleCheck.All.Contains(rule.Check)) problems.Add($"{label}: check must be one of {string.Join(", ", RuleCheck.All)}.");
            if (rule.Severity is not ("error" or "warning" or "info")) problems.Add($"{label}: severity must be error, warning or info.");
            switch (rule.Check)
            {
                case RuleCheck.Naming:
                    if (string.IsNullOrWhiteSpace(rule.Target)) problems.Add($"{label}: naming needs a target (views, sheets, levels...).");
                    if (rule.Pattern == null && rule.Forbid == null) problems.Add($"{label}: naming needs pattern or forbid.");
                    break;
                case RuleCheck.Required:
                case RuleCheck.Value:
                    if (string.IsNullOrWhiteSpace(rule.Target)) problems.Add($"{label}: needs a target or a category.");
                    if (string.IsNullOrWhiteSpace(rule.Parameter)) problems.Add($"{label}: needs a parameter.");
                    if (rule.Check == RuleCheck.Value && rule.Pattern == null && (rule.Allowed == null || rule.Allowed.Count == 0))
                        problems.Add($"{label}: value needs pattern or allowed.");
                    break;
                case RuleCheck.Max:
                    if (rule.Measure == null || !KnownMeasures.Contains(rule.Measure)) problems.Add($"{label}: measure must be one of {string.Join(", ", KnownMeasures)}.");
                    if (rule.Max == null || rule.Max < 0) problems.Add($"{label}: max must be 0 or more.");
                    break;
            }
            foreach (var regex in new[] { rule.Pattern, rule.Forbid, rule.Fix?["find"]?.ToString() })
            {
                if (regex == null) continue;
                try { _ = new Regex(regex, RegexOptions.None, RegexTimeout); }
                catch (ArgumentException ex) { problems.Add($"{label}: bad regex '{regex}': {ex.Message}"); }
            }
        }
        return problems;
    }

    /// <summary>What to read from the model for these rules, and nothing more.</summary>
    public static SnapshotNeeds Needs(OfficeStandard standard, ICollection<string>? only = null)
    {
        var needs = new SnapshotNeeds();
        foreach (var rule in Active(standard, only))
        {
            switch (rule.Check)
            {
                case RuleCheck.Naming:
                    Target(needs, rule.Target!);
                    break;
                case RuleCheck.Required:
                case RuleCheck.Value:
                    Target(needs, rule.Target!).Add(rule.Parameter!);
                    break;
                case RuleCheck.Template:
                    Target(needs, "views");
                    needs.ViewTemplates = true;
                    break;
                case RuleCheck.Max:
                    needs.Measures.Add(rule.Measure!);
                    break;
            }
        }
        return needs;
    }

    private static HashSet<string> Target(SnapshotNeeds needs, string target)
    {
        if (!needs.Targets.TryGetValue(target, out var set)) needs.Targets[target] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return set;
    }

    private static IEnumerable<StandardRule> Active(OfficeStandard standard, ICollection<string>? only) =>
        standard.Rules.Where(r => r.Enabled && (only == null || only.Count == 0 || only.Contains(r.Id, StringComparer.OrdinalIgnoreCase)));

    private static bool Matches(string? regex, string text) =>
        regex != null && Regex.IsMatch(text, regex, RegexOptions.None, RegexTimeout);

    /// <summary>The elements a rule fails on (and for max: the measure), or null when it cannot be checked.</summary>
    private static List<ModelItem>? Failing(StandardRule rule, ModelSnapshot snapshot, out string? skip)
    {
        skip = null;
        List<ModelItem> Items(string target) => snapshot.Items.TryGetValue(target, out var list) ? list : new List<ModelItem>();
        switch (rule.Check)
        {
            case RuleCheck.Naming:
                return Items(rule.Target!).Where(i =>
                    (rule.ViewType == null || string.Equals(i.ViewType, rule.ViewType, StringComparison.OrdinalIgnoreCase)) &&
                    ((rule.Pattern != null && !Matches(rule.Pattern, i.Name)) || Matches(rule.Forbid, i.Name))).ToList();
            case RuleCheck.Required:
                return Items(rule.Target!).Where(i => !i.Params.TryGetValue(rule.Parameter!, out var v) || string.IsNullOrWhiteSpace(v)).ToList();
            case RuleCheck.Value:
                return Items(rule.Target!).Where(i =>
                {
                    if (!i.Params.TryGetValue(rule.Parameter!, out var v) || string.IsNullOrWhiteSpace(v)) return false;
                    if (rule.Allowed != null && rule.Allowed.Count > 0 && !rule.Allowed.Contains(v!, StringComparer.OrdinalIgnoreCase)) return true;
                    return rule.Pattern != null && !Matches(rule.Pattern, v!);
                }).ToList();
            case RuleCheck.Template:
                return Items("views").Where(i => i.Template == null &&
                    (rule.ViewType == null || string.Equals(i.ViewType, rule.ViewType, StringComparison.OrdinalIgnoreCase))).ToList();
            default:
                skip = $"{rule.Id}: unknown check '{rule.Check}'";
                return null;
        }
    }

    /// <summary>Checks the snapshot; ids per finding are capped at <paramref name="maxIds"/> and the rest counted.</summary>
    public static AuditReport Audit(OfficeStandard standard, ModelSnapshot snapshot, ICollection<string>? only = null, int maxIds = 50)
    {
        var report = new AuditReport { Standard = standard.Name };
        double penalty = 0;
        foreach (var rule in Active(standard, only))
        {
            report.RulesChecked++;
            AuditFinding? finding;
            try
            {
                finding = rule.Check == RuleCheck.Max ? MaxFinding(rule, snapshot, maxIds, out var skip) : ItemFinding(rule, snapshot, maxIds, out skip);
                if (skip != null)
                {
                    report.Skipped.Add(skip);
                    report.RulesChecked--;
                    continue;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                report.Skipped.Add($"{rule.Id}: its regex took too long; simplify it");
                report.RulesChecked--;
                continue;
            }
            if (finding == null)
            {
                report.Passed.Add(rule.Id);
                continue;
            }
            report.Findings.Add(finding);
            // A failing rule costs by severity, more when it fails often (log scale, capped).
            var weight = rule.Severity == "error" ? 12 : rule.Severity == "warning" ? 5 : 1.5;
            penalty += weight * Math.Min(2, 1 + Math.Log10(Math.Max(1, finding.Count)) / 2);
        }
        report.Findings.Sort((a, b) => Rank(a.Severity).CompareTo(Rank(b.Severity)) is var c && c != 0 ? c : b.Count.CompareTo(a.Count));
        report.Score = (int)Math.Round(Math.Max(0, 100 - penalty));
        report.Grade = report.Score >= 90 ? "A" : report.Score >= 80 ? "B" : report.Score >= 70 ? "C" : report.Score >= 60 ? "D" : "F";
        return report;
    }

    private static int Rank(string severity) => severity == "error" ? 0 : severity == "warning" ? 1 : 2;

    private static AuditFinding? MaxFinding(StandardRule rule, ModelSnapshot snapshot, int maxIds, out string? skip)
    {
        skip = null;
        if (!snapshot.Measures.TryGetValue(rule.Measure!, out var value))
        {
            skip = $"{rule.Id}: the add-in did not measure '{rule.Measure}'";
            return null;
        }
        if (value <= (rule.Max ?? 0)) return null;
        var ids = snapshot.MeasureIds.TryGetValue(rule.Measure!, out var list) ? list : new List<long>();
        return new AuditFinding
        {
            Rule = rule.Id,
            Title = rule.DisplayTitle,
            Severity = rule.Severity,
            Count = value,
            Message = $"{value} (at most {rule.Max})",
            Ids = ids.Take(maxIds).ToList(),
            IdsOmitted = Math.Max(0, ids.Count - maxIds)
        };
    }

    private static AuditFinding? ItemFinding(StandardRule rule, ModelSnapshot snapshot, int maxIds, out string? skip)
    {
        var failing = Failing(rule, snapshot, out skip);
        if (failing == null || failing.Count == 0) return null;
        var what = rule.Check switch
        {
            RuleCheck.Naming => rule.Pattern != null ? $"names that do not match {rule.Pattern}" + (rule.Forbid != null ? $" or match {rule.Forbid}" : "") : $"names that match {rule.Forbid}",
            RuleCheck.Required => $"'{rule.Parameter}' empty",
            RuleCheck.Value => $"'{rule.Parameter}' not " + (rule.Allowed is { Count: > 0 } ? "one of " + string.Join(", ", rule.Allowed) : $"matching {rule.Pattern}"),
            _ => rule.ViewType != null ? $"{rule.ViewType} views without a template" : "views without a template"
        };
        return new AuditFinding
        {
            Rule = rule.Id,
            Title = rule.DisplayTitle,
            Severity = rule.Severity,
            Count = failing.Count,
            Message = $"{failing.Count} {(rule.Check == RuleCheck.Template ? "" : rule.Target + ": ")}{what}".Replace("  ", " "),
            Ids = failing.Take(maxIds).Select(i => i.Id).ToList(),
            IdsOmitted = Math.Max(0, failing.Count - maxIds),
            Examples = failing.Take(5).Select(i => i.Name).ToList(),
            Fixable = rule.Fix != null && rule.Check is RuleCheck.Naming or RuleCheck.Required or RuleCheck.Template
        };
    }

    /// <summary>
    /// The changes the rules' fixes would make. Renames stay unique among the target's names
    /// (" 2", " 3"... added); a rename that would still break the rule is left out and reported.
    /// </summary>
    public static List<FixAction> PlanFixes(OfficeStandard standard, ModelSnapshot snapshot, ICollection<string>? only, List<string> notes)
    {
        var actions = new List<FixAction>();
        foreach (var rule in Active(standard, only).Where(r => r.Fix != null))
        {
            var failing = Failing(rule, snapshot, out _);
            if (failing == null || failing.Count == 0) continue;
            switch (rule.Check)
            {
                case RuleCheck.Naming:
                {
                    var find = rule.Fix!["find"]?.ToString();
                    var replace = rule.Fix["replace"]?.ToString() ?? "";
                    var prefix = rule.Fix["prefix"]?.ToString() ?? "";
                    if (find == null && prefix.Length == 0)
                    {
                        notes.Add($"{rule.Id}: its fix needs find (and replace) or prefix");
                        continue;
                    }
                    var taken = new HashSet<string>(snapshot.Items[rule.Target!].Select(i => i.Name), StringComparer.OrdinalIgnoreCase);
                    var stillBad = 0;
                    foreach (var item in failing)
                    {
                        var name = find != null ? Regex.Replace(item.Name, find, replace, RegexOptions.None, RegexTimeout).Trim() : item.Name;
                        if (prefix.Length > 0 && !name.StartsWith(prefix, StringComparison.Ordinal)) name = prefix + name;
                        if (name.Length == 0 || name == item.Name) { stillBad++; continue; }
                        if ((rule.Pattern != null && !Matches(rule.Pattern, name)) || Matches(rule.Forbid, name)) { stillBad++; continue; }
                        taken.Remove(item.Name);
                        name = Unique(name, taken);
                        taken.Add(name);
                        actions.Add(new FixAction { Rule = rule.Id, Id = item.Id, Kind = "rename", Before = item.Name, After = name });
                    }
                    if (stillBad > 0) notes.Add($"{rule.Id}: {stillBad} name{(stillBad == 1 ? "" : "s")} cannot be fixed by the rule's fix; rename them by hand");
                    break;
                }
                case RuleCheck.Required:
                {
                    var value = rule.Fix!["value"]?.ToString();
                    if (string.IsNullOrEmpty(value))
                    {
                        notes.Add($"{rule.Id}: its fix needs a value");
                        continue;
                    }
                    actions.AddRange(failing.Where(i => i.Params.ContainsKey(rule.Parameter!)).Select(i => new FixAction
                    { Rule = rule.Id, Id = i.Id, Kind = "set", Parameter = rule.Parameter, Before = "", After = value! }));
                    var missing = failing.Count(i => !i.Params.ContainsKey(rule.Parameter!));
                    if (missing > 0) notes.Add($"{rule.Id}: {missing} element{(missing == 1 ? " has" : "s have")} no '{rule.Parameter}' parameter to fill");
                    break;
                }
                case RuleCheck.Template:
                {
                    var template = rule.Fix!["template"]?.ToString();
                    if (string.IsNullOrEmpty(template))
                    {
                        notes.Add($"{rule.Id}: its fix needs a template name");
                        continue;
                    }
                    actions.AddRange(failing.Select(i => new FixAction { Rule = rule.Id, Id = i.Id, Kind = "template", Before = "", After = template! }));
                    break;
                }
                default:
                    notes.Add($"{rule.Id}: {rule.Check} rules have no automatic fix");
                    break;
            }
        }
        return actions;
    }

    public static string Unique(string name, ICollection<string> taken)
    {
        if (!taken.Contains(name)) return name;
        for (var i = 2; ; i++)
        {
            var candidate = $"{name} {i}";
            if (!taken.Contains(candidate)) return candidate;
        }
    }

    // ---------- Learning a standard from a model ----------

    /// <summary>
    /// The naming pattern most names share, as an anchored regex: letters, digits and the
    /// separators between them; parts every name has the same are kept literally ("A-1\d{2}"
    /// style). Null when no shape covers at least <paramref name="minShare"/> of the names.
    /// </summary>
    public static (string pattern, double share, List<string> outliers)? LearnPattern(IReadOnlyCollection<string> names, double minShare = 0.6)
    {
        var clean = names.Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
        if (clean.Count < 3) return null;
        var tokenized = clean.Select(n => (name: n, tokens: Tokens(n))).ToList();
        var groups = tokenized.GroupBy(t => string.Join("|", t.tokens.Select(k => k.kind))).OrderByDescending(g => g.Count()).ToList();
        var best = groups[0].ToList();
        var share = (double)best.Count / clean.Count;
        if (share < minShare) return null;

        var sb = new StringBuilder("^");
        var count = best[0].tokens.Count;
        for (var i = 0; i < count; i++)
        {
            var texts = best.Select(t => t.tokens[i].text).ToList();
            var kind = best[0].tokens[i].kind;
            if (texts.Distinct(StringComparer.Ordinal).Count() == 1)
            {
                sb.Append(Regex.Escape(texts[0]).Replace("\\ ", " "));
                continue;
            }
            if (kind == 'd')
            {
                int min = texts.Min(t => t.Length), max = texts.Max(t => t.Length);
                sb.Append(min == max ? $@"\d{{{min}}}" : $@"\d{{{min},{max}}}");
            }
            else if (kind == 'L')
            {
                // Words: capitals only, one word, or several words.
                if (texts.All(t => t.All(char.IsUpper))) sb.Append(@"\p{Lu}+");
                else if (texts.All(t => t.IndexOf(' ') < 0)) sb.Append(@"\p{L}+");
                else sb.Append(@"\p{L}[\p{L}' ]*");
            }
            else sb.Append(Regex.Escape(texts[0]).Replace("\\ ", " "));
        }
        sb.Append('$');
        var pattern = sb.ToString();
        var outliers = clean.Where(n => !Regex.IsMatch(n, pattern, RegexOptions.None, RegexTimeout)).ToList();
        return (pattern, Math.Round(1 - (double)outliers.Count / clean.Count, 3), outliers);
    }

    /// <summary>Runs of digits (d), runs of words with single spaces between them (L), and each other character (s).</summary>
    private static List<(char kind, string text)> Tokens(string name)
    {
        var tokens = new List<(char kind, string text)>();
        var i = 0;
        while (i < name.Length)
        {
            var c = name[i];
            var j = i + 1;
            if (char.IsDigit(c))
            {
                while (j < name.Length && char.IsDigit(name[j])) j++;
                tokens.Add(('d', name.Substring(i, j - i)));
            }
            else if (char.IsLetter(c))
            {
                // Words joined by single spaces are one token: "Ground Floor" has the shape of "Roof".
                while (j < name.Length && (char.IsLetter(name[j]) || name[j] == '\'' ||
                       (name[j] == ' ' && j + 1 < name.Length && char.IsLetter(name[j + 1])))) j++;
                tokens.Add(('L', name.Substring(i, j - i)));
            }
            else tokens.Add(('s', c.ToString()));
            i = j;
        }
        return tokens;
    }
}
