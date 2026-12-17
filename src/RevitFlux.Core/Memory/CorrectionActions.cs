using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;

namespace RevitFlux.Core.Memory;

/// <summary>
/// The corrections tool: with the architect's permission, record how they corrected a
/// suggestion; propose a rule from the corrections of a topic, checked against every prior
/// case; promote it (asked in Revit) into a proposed decision; say which decision drove a
/// suggestion and the cases behind it; reverse it.
/// </summary>
public static class CorrectionActions
{
    public const int MaxCases = 500;

    public static CortexResult<object> Execute(JObject input, CortexSession session, ProjectMemory memory, string key)
    {
        var action = (input["action"]?.ToString() ?? "list").Trim().ToLowerInvariant();
        return action switch
        {
            "consent" => Consent(session, memory, key, true),
            "revoke" => Consent(session, memory, key, false),
            "record" => Record(input, memory, key),
            "list" => List(input, memory, key),
            "propose" => Propose(input, memory, key, promote: false, session),
            "promote" => Propose(input, memory, key, promote: true, session),
            "why" => Why(input, memory, key),
            "reverse" => Reverse(input, memory, key),
            _ => Fail($"Unknown action '{action}'. Use consent | revoke | record | list | propose | promote | why | reverse.")
        };
    }

    private static CortexResult<object> Fail(string message) => CortexResult<object>.Fail(CortexErrorCode.InvalidInput, message);

    private static CortexResult<object> Consent(CortexSession session, ProjectMemory memory, string key, bool on)
    {
        if (on && !session.RequestConfirmation("learn from your corrections", 1,
                "Record how you correct suggestions in this model (topic, place, chosen value) on this computer, to propose rules you review. Nothing is shared.", critical: true))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Not allowed: nothing is recorded.");
        memory.Update(key, d => { d.Learning = on; if (!on) d.Corrections = null; });
        return CortexResult<object>.Ok(new JObject { ["learning"] = on, ["note"] = on ? "corrections are recorded from now on" : "learning is off; recorded corrections were removed (learned rules stay until reversed)" });
    }

    private static List<string>? Words(JToken? t) => t switch
    {
        JArray a => a.Select(x => x.ToString()).Where(s => s.Length > 0).ToList(),
        JValue v when v.Type == JTokenType.String => new List<string> { v.ToString() },
        _ => null
    };

    private static CortexResult<object> Record(JObject input, ProjectMemory memory, string key)
    {
        var topic = input["topic"]?.ToString()?.Trim();
        var chosen = input["chosen"]?.ToString()?.Trim();
        if (string.IsNullOrEmpty(topic) || string.IsNullOrEmpty(chosen)) return Fail("topic and chosen are required.");
        if (topic!.Length > 120 || chosen!.Length > 200) return Fail("topic up to 120 characters, chosen up to 200.");
        var c = input["context"] as JObject ?? new JObject();
        CorrectionCase? added = null;
        var allowed = true;
        memory.Update(key, d =>
        {
            if (!d.Learning) { allowed = false; return; }
            d.Corrections ??= new List<CorrectionCase>();
            if (d.NextCase < 1) d.NextCase = 1;
            added = new CorrectionCase
            {
                Id = d.NextCase++, Topic = topic, Chosen = chosen!, Suggested = input["suggested"]?.ToString(),
                Level = c["level"]?.ToString(), View = c["view"]?.ToString(), Category = c["category"]?.ToString(),
                Element = c["element"]?.ToString(), Words = Words(c["words"]), At = DateTime.Now
            };
            d.Corrections.Add(added);
            if (d.Corrections.Count > MaxCases) d.Corrections.RemoveRange(0, d.Corrections.Count - MaxCases);
        });
        if (!allowed) return Fail("Learning is off for this model: ask the architect (consent) first. Nothing was recorded.");
        return CortexResult<object>.Ok(new JObject { ["recorded"] = added!.Id, ["where"] = CorrectionLearner.Where(added) });
    }

    private static CortexResult<object> List(JObject input, ProjectMemory memory, string key)
    {
        var d = memory.Load(key);
        var topic = input["topic"]?.ToString();
        var cases = (d.Corrections ?? new List<CorrectionCase>()).Where(c => topic == null || string.Equals(c.Topic, topic, StringComparison.OrdinalIgnoreCase)).ToList();
        var o = new JObject
        {
            ["learning"] = d.Learning,
            ["topics"] = new JArray(cases.GroupBy(c => c.Topic, StringComparer.OrdinalIgnoreCase).Select(g => $"{g.Key}: {g.Count()} case(s)")),
            ["learned"] = new JArray((d.Learned ?? new List<LearnedRuleVersion>()).Where(l => topic == null || string.Equals(l.Topic, topic, StringComparison.OrdinalIgnoreCase))
                .Select(l => $"{l.Topic} v{l.Version} -> '{l.Value}'{(l.Decision != null ? $" (decision {l.Decision})" : "")}"))
        };
        if (topic != null) o["cases"] = new JArray(cases.Skip(Math.Max(0, cases.Count - 30)).Select(c => $"{c.Id}: {CorrectionLearner.Where(c)} -> {c.Chosen}{(c.Suggested != null ? $" (suggested {c.Suggested})" : "")}"));
        return CortexResult<object>.Ok(o);
    }

    private static CortexResult<object> Propose(JObject input, ProjectMemory memory, string key, bool promote, CortexSession session)
    {
        var topic = input["topic"]?.ToString()?.Trim();
        if (string.IsNullOrEmpty(topic)) return Fail("topic is required.");
        var d = memory.Load(key);
        var learned = d.Learned ?? new List<LearnedRuleVersion>();
        var proposal = CorrectionLearner.Propose(topic!, d.Corrections ?? new List<CorrectionCase>(), learned);
        var o = new JObject();
        if (proposal.Rule != null)
        {
            var r = proposal.Rule;
            o["rule"] = $"{r.Topic} -> '{r.Value}' v{r.Version}";
            o["where"] = Scope(r.Scope);
            o["positive"] = new JArray(r.Positive);
            o["negative"] = new JArray(r.Negative);
        }
        if (proposal.Notes.Count > 0) o["notes"] = new JArray(proposal.Notes);
        if (proposal.Failures.Count > 0) o["failures"] = new JArray(proposal.Failures);
        if (!promote)
        {
            o["next"] = proposal.Rule != null && proposal.Failures.Count == 0
                ? "Show the architect the rule and its cases; promote turns it into a proposed decision (they approve it in Revit)."
                : "No rule to promote yet.";
            return CortexResult<object>.Ok(o);
        }
        if (proposal.Rule == null) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "Nothing to promote: " + string.Join("; ", proposal.Notes), context: new Dictionary<string, object> { ["proposal"] = o });
        if (proposal.Failures.Count > 0)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"The rule gets {proposal.Failures.Count} prior case(s) wrong: not promoted. Narrow it with the architect (decisions add with a scope) or record more corrections.",
                context: new Dictionary<string, object> { ["proposal"] = o });
        var rule = proposal.Rule;
        if (!session.RequestConfirmation($"make '{rule.Value}' a rule for {rule.Topic}", 1,
                $"Learned from {rule.Positive.Count} of your corrections ({Scope(rule.Scope)}), right on all {rule.Positive.Count + rule.Negative.Count} prior cases. It becomes a proposed rule; unattended work uses it only after you approve it.", critical: true))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Not promoted.");
        var decisionId = 0;
        memory.Update(key, data =>
        {
            var decision = CorrectionLearner.AsDecision(rule);
            decision.Id = data.NextDecision++;
            decision.Sources = (data.Corrections ?? new List<CorrectionCase>()).Where(c => rule.Positive.Contains(c.Id) && c.Element != null).Select(c => c.Element!).Distinct().Take(20).ToList();
            // A newer version of a learned rule replaces the older one.
            var previous = (data.Learned ?? new List<LearnedRuleVersion>()).Where(l => string.Equals(l.Topic, rule.Topic, StringComparison.OrdinalIgnoreCase) && l.Decision != null)
                .Select(l => data.Decisions.FirstOrDefault(x => x.Id == l.Decision)).Where(x => x != null && x.Status == DecisionStatus.Active).ToList();
            foreach (var p in previous) { p!.Status = DecisionStatus.Superseded; p.SupersededBy = decision.Id; decision.Supersedes = p.Id; }
            data.Decisions.Add(decision);
            rule.Decision = decision.Id;
            (data.Learned ??= new List<LearnedRuleVersion>()).Add(rule);
            decisionId = decision.Id;
        });
        o["decision"] = decisionId;
        o["next"] = "It is a proposed rule: the architect approves it with decisions approve before unattended work follows it.";
        return CortexResult<object>.Ok(o);
    }

    private static CortexResult<object> Why(JObject input, ProjectMemory memory, string key)
    {
        var topic = input["topic"]?.ToString()?.Trim();
        if (string.IsNullOrEmpty(topic)) return Fail("topic is required.");
        var c = input["context"] as JObject ?? new JObject();
        var context = new DecisionContext { Level = c["level"]?.ToString(), View = c["view"]?.ToString(), Category = c["category"]?.ToString(), Element = c["element"]?.ToString(), Words = Words(c["words"]) ?? new List<string>() };
        var d = memory.Load(key);
        var list = DecisionBook.Applicable(d.Decisions, topic!, context, unattended: false, withSuggestions: true);
        if (list.Count == 0) return CortexResult<object>.Ok(new JObject { ["topic"] = topic, ["drivenBy"] = null, ["note"] = "no decision applies here: a suggestion would be a guess" });
        var top = list[0];
        var o = new JObject { ["topic"] = topic, ["suggests"] = top.Value, ["drivenBy"] = DecisionActions.Describe(top, full: true) };
        var version = (d.Learned ?? new List<LearnedRuleVersion>()).FirstOrDefault(l => l.Decision == top.Id);
        if (version != null)
        {
            var cases = (d.Corrections ?? new List<CorrectionCase>()).ToDictionary(x => x.Id);
            o["learnedFrom"] = new JArray(version.Positive.Where(cases.ContainsKey).Take(10).Select(id => $"case {id}: {CorrectionLearner.Where(cases[id])} -> {cases[id].Chosen}"));
            if (version.Negative.Count > 0) o["notWhere"] = new JArray(version.Negative.Where(cases.ContainsKey).Take(10).Select(id => $"case {id}: {CorrectionLearner.Where(cases[id])} -> {cases[id].Chosen}"));
            o["version"] = version.Version;
        }
        if (list.Count > 1) o["alsoApplies"] = new JArray(list.Skip(1).Take(3).Select(x => $"{x.Id}: {x.Value}"));
        o["reverse"] = $"corrections reverse id {top.Id}";
        return CortexResult<object>.Ok(o);
    }

    private static CortexResult<object> Reverse(JObject input, ProjectMemory memory, string key)
    {
        var id = input["id"]?.Value<int?>() ?? 0;
        var found = false;
        memory.Update(key, data =>
        {
            var d = data.Decisions.FirstOrDefault(x => x.Id == id);
            if (d == null) return;
            found = true;
            d.Status = DecisionStatus.Superseded;
            d.Reason = (d.Reason ?? "") + $" (reversed by the architect {DateTime.Now:yyyy-MM-dd})";
            // The rule it replaced comes back.
            if (d.Supersedes is int older && data.Decisions.FirstOrDefault(x => x.Id == older) is { } back) { back.Status = DecisionStatus.Active; back.SupersededBy = null; }
        });
        return found ? CortexResult<object>.Ok(new JObject { ["reversed"] = id, ["note"] = "it no longer drives suggestions; the corrections stay recorded" })
            : Fail($"No decision {id}.");
    }

    private static string Scope(DecisionScope s)
    {
        var parts = new List<string>();
        if (s.Levels?.Count > 0) parts.Add("level " + string.Join("/", s.Levels));
        if (s.Views?.Count > 0) parts.Add("view " + string.Join("/", s.Views));
        if (s.Categories?.Count > 0) parts.Add(string.Join("/", s.Categories));
        if (s.Areas?.Count > 0) parts.Add("'" + string.Join("/", s.Areas) + "'");
        return parts.Count == 0 ? "everywhere" : string.Join(", ", parts);
    }
}
