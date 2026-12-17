using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace RevitFlux.Core.Memory;

/// <summary>
/// One correction the architect made to a suggestion: in this context the assistant proposed
/// one value and the architect chose another (or confirmed it). Recorded only with permission.
/// </summary>
public sealed class CorrectionCase
{
    [JsonProperty("id")] public int Id { get; set; }
    [JsonProperty("topic")] public string Topic { get; set; } = "";
    [JsonProperty("level", NullValueHandling = NullValueHandling.Ignore)] public string? Level { get; set; }
    [JsonProperty("view", NullValueHandling = NullValueHandling.Ignore)] public string? View { get; set; }
    [JsonProperty("category", NullValueHandling = NullValueHandling.Ignore)] public string? Category { get; set; }
    /// <summary>Words that describe the place: room name, department, area.</summary>
    [JsonProperty("words", NullValueHandling = NullValueHandling.Ignore)] public List<string>? Words { get; set; }
    [JsonProperty("element", NullValueHandling = NullValueHandling.Ignore)] public string? Element { get; set; }
    [JsonProperty("suggested", NullValueHandling = NullValueHandling.Ignore)] public string? Suggested { get; set; }
    [JsonProperty("chosen")] public string Chosen { get; set; } = "";
    [JsonProperty("at")] public DateTime At { get; set; }

    public DecisionContext Context() => new DecisionContext { Level = Level, View = View, Category = Category, Element = Element, Words = Words ?? new List<string>() };
}

/// <summary>A rule generalized from reviewed corrections, before and after promotion.</summary>
public sealed class LearnedRuleVersion
{
    [JsonProperty("topic")] public string Topic { get; set; } = "";
    [JsonProperty("version")] public int Version { get; set; }
    [JsonProperty("value")] public string Value { get; set; } = "";
    [JsonProperty("scope")] public DecisionScope Scope { get; set; } = new DecisionScope();
    /// <summary>Cases it must reproduce (chosen == value, inside the scope).</summary>
    [JsonProperty("positive")] public List<int> Positive { get; set; } = new List<int>();
    /// <summary>Cases it must leave alone (another value was chosen there).</summary>
    [JsonProperty("negative")] public List<int> Negative { get; set; } = new List<int>();
    [JsonProperty("decision", NullValueHandling = NullValueHandling.Ignore)] public int? Decision { get; set; }
    [JsonProperty("at")] public DateTime At { get; set; }
}

public sealed class LearningProposal
{
    public LearnedRuleVersion? Rule { get; set; }
    /// <summary>Why no rule could be made, or what it does not cover.</summary>
    public List<string> Notes { get; } = new List<string>();
    /// <summary>Cases a candidate gets wrong: it is not promoted while there are any.</summary>
    public List<string> Failures { get; } = new List<string>();
}

/// <summary>
/// Generalizes only what the corrections show: the value chosen most in a topic, in the narrowest
/// shared scope of those cases (level, view, category, a shared word), checked against every
/// prior case of the topic. A rule that would get one of them wrong is not promoted.
/// </summary>
public static class CorrectionLearner
{
    public const int MinPositive = 2;

    public static LearningProposal Propose(string topic, IReadOnlyList<CorrectionCase> all, IReadOnlyList<LearnedRuleVersion> history)
    {
        var result = new LearningProposal();
        var cases = all.Where(c => string.Equals(c.Topic, topic, StringComparison.OrdinalIgnoreCase)).ToList();
        var corrections = cases.Where(c => c.Suggested == null || !string.Equals(c.Suggested, c.Chosen, StringComparison.Ordinal)).ToList();
        if (corrections.Count == 0) { result.Notes.Add($"no corrections recorded for '{topic}'"); return result; }
        var top = corrections.GroupBy(c => c.Chosen).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First();
        var positives = cases.Where(c => c.Chosen == top.Key).ToList();
        if (top.Count() < MinPositive)
        {
            result.Notes.Add($"'{top.Key}' was chosen {top.Count()} time(s): a rule needs at least {MinPositive} corrections that agree");
            return result;
        }
        var scope = new DecisionScope();
        string? Shared(Func<CorrectionCase, string?> f) =>
            positives.Select(f).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1 ? f(positives[0]) : null;
        if (Shared(c => c.Level) is string level) scope.Levels = new List<string> { level };
        if (Shared(c => c.View) is string view) scope.Views = new List<string> { view };
        if (Shared(c => c.Category) is string category) scope.Categories = new List<string> { category };
        var words = positives.Select(c => new HashSet<string>(c.Words ?? new List<string>(), StringComparer.OrdinalIgnoreCase))
            .Aggregate((a, b) => { a.IntersectWith(b); return a; });
        if (words.Count > 0) scope.Areas = words.OrderBy(w => w, StringComparer.OrdinalIgnoreCase).Take(1).ToList();

        var negatives = cases.Where(c => c.Chosen != top.Key).ToList();
        var rule = new LearnedRuleVersion
        {
            Topic = topic, Value = top.Key, Scope = scope, At = DateTime.Now,
            Version = history.Where(h => string.Equals(h.Topic, topic, StringComparison.OrdinalIgnoreCase)).Select(h => h.Version).DefaultIfEmpty(0).Max() + 1,
            Positive = positives.Select(c => c.Id).ToList(), Negative = negatives.Select(c => c.Id).ToList()
        };
        result.Rule = rule;
        Validate(rule, cases, result.Failures);
        if (scope.IsEmpty) result.Notes.Add("the corrections share no level, view, category or word: the rule would apply everywhere in the model");
        return result;
    }

    /// <summary>Runs a rule against every prior case of its topic. Failures name the case.</summary>
    public static void Validate(LearnedRuleVersion rule, IEnumerable<CorrectionCase> cases, List<string> failures)
    {
        var decision = AsDecision(rule);
        foreach (var c in cases.Where(c => string.Equals(c.Topic, rule.Topic, StringComparison.OrdinalIgnoreCase)))
        {
            var applies = decision.Applies(c.Context());
            if (c.Chosen == rule.Value && !applies && rule.Positive.Contains(c.Id))
                failures.Add($"case {c.Id} ({Where(c)}) chose '{c.Chosen}' but the rule would not apply there");
            if (c.Chosen != rule.Value && applies)
                failures.Add($"case {c.Id} ({Where(c)}) chose '{c.Chosen}': the rule would suggest '{rule.Value}' there");
        }
    }

    /// <summary>The decision a promoted rule becomes: a proposed rule, not approved (approval is the architect's, in Revit).</summary>
    public static Decision AsDecision(LearnedRuleVersion rule) => new Decision
    {
        Topic = rule.Topic, Value = rule.Value, Kind = DecisionKind.Rule, Status = DecisionStatus.Active, Approved = false,
        Scope = rule.Scope, Origin = "learned", At = rule.At,
        Reason = $"learned v{rule.Version} from {rule.Positive.Count} correction(s); {rule.Negative.Count} counter-example(s) left out"
    };

    public static string Where(CorrectionCase c) =>
        string.Join(", ", new[] { c.Level, c.View, c.Category }.Concat(c.Words ?? new List<string>()).Where(s => !string.IsNullOrEmpty(s))) is { Length: > 0 } s ? s : "anywhere";
}
