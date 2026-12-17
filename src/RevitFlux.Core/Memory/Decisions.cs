using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace RevitFlux.Core.Memory;

/// <summary>Where a decision comes from, which also decides what it may drive.</summary>
[JsonConverter(typeof(StringEnumConverter), true)]
public enum DecisionKind
{
    /// <summary>Seen in the model (a pattern); a suggestion only.</summary>
    Observed,
    /// <summary>Concluded from evidence (a likely convention); a suggestion only.</summary>
    Inferred,
    /// <summary>The architect's rule for a scope.</summary>
    Rule,
    /// <summary>A one-off exception for named elements; beats rules.</summary>
    Override,
}

[JsonConverter(typeof(StringEnumConverter), true)]
public enum DecisionStatus { Proposed, Active, Superseded }

/// <summary>Where a decision applies. Every list that is not empty must match; an empty list
/// does not limit. Views and elements by UniqueId, so renames do not matter.</summary>
public sealed class DecisionScope
{
    [JsonProperty("levels", NullValueHandling = NullValueHandling.Ignore)] public List<string>? Levels { get; set; }
    [JsonProperty("views", NullValueHandling = NullValueHandling.Ignore)] public List<string>? Views { get; set; }
    /// <summary>Named areas ("west wing"): matched against the words describing a place (room
    /// name, department, zone).</summary>
    [JsonProperty("areas", NullValueHandling = NullValueHandling.Ignore)] public List<string>? Areas { get; set; }
    [JsonProperty("categories", NullValueHandling = NullValueHandling.Ignore)] public List<string>? Categories { get; set; }
    [JsonProperty("elements", NullValueHandling = NullValueHandling.Ignore)] public List<string>? Elements { get; set; }

    [JsonIgnore] public bool IsEmpty => N(Levels) + N(Views) + N(Areas) + N(Categories) + N(Elements) == 0;

    /// <summary>Higher is narrower: elements, then views, then levels/areas/categories.</summary>
    [JsonIgnore] public int Specificity => (N(Elements) > 0 ? 100 : 0) + (N(Views) > 0 ? 20 : 0) + (N(Levels) > 0 ? 5 : 0) + (N(Areas) > 0 ? 5 : 0) + (N(Categories) > 0 ? 1 : 0);

    private static int N(List<string>? l) => l?.Count ?? 0;

    internal static bool AnyIn(List<string>? wanted, string? actual) =>
        wanted == null || wanted.Count == 0 || (actual != null && wanted.Any(w => string.Equals(w, actual, StringComparison.OrdinalIgnoreCase)));

    internal static bool Overlap(List<string>? a, List<string>? b) =>
        a == null || a.Count == 0 || b == null || b.Count == 0 || a.Intersect(b, StringComparer.OrdinalIgnoreCase).Any();
}

/// <summary>A place or element a decision is asked about.</summary>
public sealed class DecisionContext
{
    public string? Level { get; set; }
    public string? View { get; set; }
    public string? Category { get; set; }
    public string? Element { get; set; }
    /// <summary>Words that describe the place: room name and number, department, zone, tags.</summary>
    public List<string> Words { get; set; } = new List<string>();

    internal bool Says(string phrase)
    {
        var tokens = Tokens(phrase);
        if (tokens.Count == 0) return false;
        var mine = new HashSet<string>(Words.SelectMany(Tokens), StringComparer.OrdinalIgnoreCase);
        return tokens.All(t => mine.Contains(t) || mine.Contains(Singular(t)) || mine.Any(m => Singular(m) == Singular(t)));
    }

    private static List<string> Tokens(string s) =>
        s.Split(new[] { ' ', ',', '-', '_', '/', '.', '(', ')' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.ToLowerInvariant()).Where(t => t.Length > 1 && t != "the" && t != "rooms" && t != "room").ToList();

    private static string Singular(string t) => t.Length > 3 && t.EndsWith("s", StringComparison.Ordinal) ? t.Substring(0, t.Length - 1) : t;
}

/// <summary>
/// A decision about the project: what to do (topic and value), where, except where, why, who
/// said so and how sure. Observed and inferred ones are suggestions. A rule or override the
/// assistant recorded from the conversation is active; it drives unattended work only after the
/// architect approved it in Revit. Superseding keeps the old one for the record.
/// </summary>
public sealed class Decision
{
    [JsonProperty("id")] public int Id { get; set; }
    [JsonProperty("topic")] public string Topic { get; set; } = "";
    [JsonProperty("value")] public string Value { get; set; } = "";
    [JsonProperty("kind")] public DecisionKind Kind { get; set; } = DecisionKind.Rule;
    [JsonProperty("status")] public DecisionStatus Status { get; set; } = DecisionStatus.Active;
    [JsonProperty("approved")] public bool Approved { get; set; }
    [JsonProperty("approvedAt", NullValueHandling = NullValueHandling.Ignore)] public DateTime? ApprovedAt { get; set; }
    [JsonProperty("pinned")] public bool Pinned { get; set; }
    [JsonProperty("reason", NullValueHandling = NullValueHandling.Ignore)] public string? Reason { get; set; }
    [JsonProperty("scope")] public DecisionScope Scope { get; set; } = new DecisionScope();
    /// <summary>Where it does not apply: phrases ("accessible rooms") and elements.</summary>
    [JsonProperty("except", NullValueHandling = NullValueHandling.Ignore)] public List<string>? Except { get; set; }
    [JsonProperty("exceptElements", NullValueHandling = NullValueHandling.Ignore)] public List<string>? ExceptElements { get; set; }
    /// <summary>Elements the decision was learned from or shown on (UniqueIds).</summary>
    [JsonProperty("sources", NullValueHandling = NullValueHandling.Ignore)] public List<string>? Sources { get; set; }
    /// <summary>user (said in the conversation), assistant, observed (from the model).</summary>
    [JsonProperty("origin")] public string Origin { get; set; } = "user";
    [JsonProperty("author", NullValueHandling = NullValueHandling.Ignore)] public string? Author { get; set; }
    /// <summary>0..1 for observed and inferred ones; null for the architect's own.</summary>
    [JsonProperty("confidence", NullValueHandling = NullValueHandling.Ignore)] public double? Confidence { get; set; }
    [JsonProperty("standard", NullValueHandling = NullValueHandling.Ignore)] public string? Standard { get; set; }
    [JsonProperty("supersedes", NullValueHandling = NullValueHandling.Ignore)] public int? Supersedes { get; set; }
    [JsonProperty("supersededBy", NullValueHandling = NullValueHandling.Ignore)] public int? SupersededBy { get; set; }
    [JsonProperty("revision")] public int Revision { get; set; } = 1;
    [JsonProperty("at")] public DateTime At { get; set; }

    [JsonIgnore] public bool IsSuggestion => Kind is DecisionKind.Observed or DecisionKind.Inferred;

    public bool Applies(DecisionContext c)
    {
        if (Status != DecisionStatus.Active) return false;
        if (c.Element != null && ExceptElements?.Contains(c.Element, StringComparer.OrdinalIgnoreCase) == true) return false;
        if (Except != null && Except.Any(c.Says)) return false;
        return DecisionScope.AnyIn(Scope.Levels, c.Level)
               && DecisionScope.AnyIn(Scope.Views, c.View)
               && DecisionScope.AnyIn(Scope.Categories, c.Category)
               && DecisionScope.AnyIn(Scope.Elements, c.Element)
               && (Scope.Areas == null || Scope.Areas.Count == 0 || Scope.Areas.Any(c.Says));
    }
}

public sealed class DecisionConflict
{
    public DecisionConflict(Decision a, Decision b, string why) { A = a; B = b; Why = why; }
    public Decision A { get; }
    public Decision B { get; }
    public string Why { get; }
}

/// <summary>The rules for one model: what applies where, and which disagree.</summary>
public static class DecisionBook
{
    public const int MaxDecisions = 300;

    /// <summary>
    /// Decisions on <paramref name="topic"/> that apply in <paramref name="context"/>, the one to
    /// follow first: overrides before rules, the narrowest scope, then the newest. Suggestions
    /// (observed, inferred) only when asked for, and last. <paramref name="unattended"/>: only
    /// rules the architect approved. Never decided by how many agree.
    /// </summary>
    public static List<Decision> Applicable(IEnumerable<Decision> decisions, string topic, DecisionContext context,
        bool unattended = false, bool withSuggestions = false) =>
        decisions
            .Where(d => Same(d.Topic, topic) && d.Applies(context))
            .Where(d => withSuggestions || !d.IsSuggestion)
            .Where(d => !unattended || (d.Approved && !d.IsSuggestion))
            .OrderBy(d => d.IsSuggestion ? 1 : 0)
            .ThenByDescending(d => d.Kind == DecisionKind.Override ? 1 : 0)
            .ThenByDescending(d => d.Scope.Specificity)
            .ThenByDescending(d => d.At)
            .ToList();

    /// <summary>Active rules (or overrides) on one topic whose scopes overlap and whose values
    /// differ at the same specificity: nothing says which wins, so the architect must.</summary>
    public static List<DecisionConflict> Conflicts(IEnumerable<Decision> decisions)
    {
        var active = decisions.Where(d => d.Status == DecisionStatus.Active && !d.IsSuggestion).ToList();
        var list = new List<DecisionConflict>();
        for (var i = 0; i < active.Count; i++)
        for (var j = i + 1; j < active.Count; j++)
        {
            var a = active[i]; var b = active[j];
            if (!Same(a.Topic, b.Topic) || Same(a.Value, b.Value)) continue;
            if (a.Kind != b.Kind || a.Scope.Specificity != b.Scope.Specificity) continue;
            if (!Overlaps(a.Scope, b.Scope)) continue;
            // One excludes the other's place by name: an intended exception, not a conflict.
            if (Excludes(a, b) || Excludes(b, a)) continue;
            list.Add(new DecisionConflict(a, b, $"both say what to do for \"{a.Topic}\" in overlapping places: \"{a.Value}\" vs \"{b.Value}\""));
        }
        return list;
    }

    private static bool Overlaps(DecisionScope a, DecisionScope b) =>
        DecisionScope.Overlap(a.Levels, b.Levels) && DecisionScope.Overlap(a.Views, b.Views)
        && DecisionScope.Overlap(a.Categories, b.Categories) && DecisionScope.Overlap(a.Elements, b.Elements)
        && DecisionScope.Overlap(a.Areas, b.Areas);

    private static bool Excludes(Decision a, Decision b) =>
        a.Except != null && b.Scope.Areas != null && b.Scope.Areas.Any(area => a.Except.Any(x => Same(x, area)))
        || a.ExceptElements != null && b.Scope.Elements != null && b.Scope.Elements.Count > 0 && b.Scope.Elements.All(e => a.ExceptElements.Contains(e, StringComparer.OrdinalIgnoreCase));

    internal static bool Same(string? a, string? b) =>
        string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
}
