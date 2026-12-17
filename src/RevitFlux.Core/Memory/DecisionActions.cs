using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;

namespace RevitFlux.Core.Memory;

/// <summary>
/// The decisions tool, host-free: the architect's rules, exceptions and observed conventions for
/// one model. Recording a rule from the conversation does not approve it: only a yes in Revit
/// (a dialog Auto mode does not answer) lets a rule drive unattended work.
/// </summary>
public static class DecisionActions
{
    public const int ListLimit = 20;

    public static CortexResult<object> Execute(JObject input, CortexSession session, ProjectMemory memory, string key, string title)
    {
        var action = (input["action"]?.ToString() ?? "list").Trim().ToLowerInvariant();
        try
        {
            return action switch
            {
                "list" => List(input, memory, key),
                "add" => Add(input, memory, key, title),
                "edit" => Edit(input, memory, key),
                "approve" => Approve(input, session, memory, key),
                "pin" => Pin(input, memory, key),
                "forget" => Forget(input, memory, key),
                "conflicts" => Conflicts(memory, key),
                "applicable" => Applicable(input, memory, key),
                "export" => Export(memory, key, title),
                _ => Fail($"Unknown action '{action}'. Use list, add, edit, approve, pin, forget, conflicts, applicable or export.")
            };
        }
        catch (ArgumentException ex) { return Fail(ex.Message); }
        catch (InvalidOperationException ex) { return Fail(ex.Message); }
    }

    private static CortexResult<object> Fail(string message) => CortexResult<object>.Fail(CortexErrorCode.InvalidInput, message);

    public static JObject Describe(Decision d, bool full = false)
    {
        var o = new JObject { ["id"] = d.Id, ["topic"] = d.Topic, ["value"] = d.Value };
        if (d.Kind != DecisionKind.Rule) o["kind"] = Lower(d.Kind);
        if (d.Status != DecisionStatus.Active) o["status"] = Lower(d.Status);
        if (!d.IsSuggestion) o["approved"] = d.Approved;
        if (d.Pinned) o["pinned"] = true;
        var scope = ScopeText(d);
        if (scope != null) o["where"] = scope;
        if (d.Except is { Count: > 0 }) o["except"] = new JArray(d.Except);
        if (d.ExceptElements is { Count: > 0 }) o["exceptElements"] = d.ExceptElements.Count;
        if (d.Confidence != null) o["confidence"] = Math.Round(d.Confidence.Value, 2);
        if (full)
        {
            if (d.Reason != null) o["reason"] = d.Reason;
            o["origin"] = d.Origin;
            o["at"] = d.At.ToString("yyyy-MM-dd");
            if (d.Supersedes != null) o["supersedes"] = d.Supersedes;
            if (d.SupersededBy != null) o["supersededBy"] = d.SupersededBy;
            if (d.Sources is { Count: > 0 }) o["sources"] = d.Sources.Count;
        }
        return o;
    }

    private static string Lower(Enum e) => e.ToString().ToLowerInvariant();

    private static string? ScopeText(Decision d)
    {
        var s = d.Scope;
        var parts = new List<string>();
        if (s.Areas is { Count: > 0 }) parts.Add(string.Join(", ", s.Areas));
        if (s.Levels is { Count: > 0 }) parts.Add("levels " + string.Join(", ", s.Levels));
        if (s.Categories is { Count: > 0 }) parts.Add(string.Join(", ", s.Categories));
        if (s.Views is { Count: > 0 }) parts.Add($"{s.Views.Count} view(s)");
        if (s.Elements is { Count: > 0 }) parts.Add($"{s.Elements.Count} element(s)");
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    private static CortexResult<object> List(JObject input, ProjectMemory memory, string key)
    {
        var data = memory.Load(key);
        var all = input["all"]?.Type == JTokenType.Boolean && input.Value<bool>("all");
        var topic = input["topic"]?.ToString();
        var items = data.Decisions
            .Where(d => all || d.Status != DecisionStatus.Superseded)
            .Where(d => string.IsNullOrWhiteSpace(topic) || d.Topic.IndexOf(topic!.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
            .OrderByDescending(d => d.Pinned).ThenBy(d => d.IsSuggestion).ThenByDescending(d => d.At).ToList();
        var shown = items.Take(ListLimit).ToList();
        var o = new JObject { ["decisions"] = new JArray(shown.Select(d => Describe(d, full: true))) };
        if (items.Count > shown.Count) o["omitted"] = items.Count - shown.Count;
        var conflicts = DecisionBook.Conflicts(data.Decisions).Count;
        if (conflicts > 0) o["conflicts"] = conflicts;
        var unapproved = data.Decisions.Count(d => d.Status == DecisionStatus.Active && !d.IsSuggestion && !d.Approved);
        if (unapproved > 0) o["notApproved"] = unapproved;
        return CortexResult<object>.Ok(o);
    }

    private static List<string>? Strings(JToken? t) => t switch
    {
        JArray a => a.Select(x => x.ToString().Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } l ? l : null,
        JValue v when v.Type == JTokenType.String && v.ToString().Trim().Length > 0 => new List<string> { v.ToString().Trim() },
        _ => null
    };

    private static DecisionScope Scope(JToken? t) => t is JObject o
        ? new DecisionScope
        {
            Levels = Strings(o["levels"]), Views = Strings(o["views"]), Areas = Strings(o["areas"]),
            Categories = Strings(o["categories"]), Elements = Strings(o["elements"])
        }
        : new DecisionScope();

    private static DecisionKind Kind(string? s) => (s ?? "rule").Trim().ToLowerInvariant() switch
    {
        "rule" => DecisionKind.Rule,
        "override" => DecisionKind.Override,
        "observed" => DecisionKind.Observed,
        "inferred" => DecisionKind.Inferred,
        _ => throw new ArgumentException("kind: rule, override, observed or inferred.")
    };

    private static string Text(JObject input, string name, int max, bool required = true)
    {
        var s = input[name]?.ToString()?.Trim() ?? "";
        if (required && s.Length == 0) throw new ArgumentException($"{name} is required.");
        if (s.Length > max) throw new ArgumentException($"{name}: at most {max} characters.");
        return s;
    }

    private static CortexResult<object> Add(JObject input, ProjectMemory memory, string key, string title)
    {
        var d = new Decision
        {
            Topic = Text(input, "topic", 120),
            Value = Text(input, "value", 500),
            Kind = Kind(input["kind"]?.ToString()),
            Reason = Text(input, "reason", 1000, required: false) is { Length: > 0 } r ? r : null,
            Scope = Scope(input["scope"]),
            Except = Strings(input["except"]),
            ExceptElements = Strings(input["exceptElements"]),
            Sources = Strings(input["sources"]),
            Origin = Text(input, "origin", 40, required: false) is { Length: > 0 } og ? og.ToLowerInvariant() : "user",
            Standard = Text(input, "standard", 120, required: false) is { Length: > 0 } st ? st : null,
            At = DateTime.Now,
        };
        if (d.Kind == DecisionKind.Override && (d.Scope.Elements == null || d.Scope.Elements.Count == 0))
            throw new ArgumentException("An override names its elements (scope.elements, UniqueIds).");
        if (d.IsSuggestion)
        {
            d.Status = DecisionStatus.Proposed;
            d.Origin = d.Origin == "user" ? "observed" : d.Origin;
            var c = input["confidence"]?.Type is JTokenType.Float or JTokenType.Integer ? input.Value<double>("confidence") : -1;
            if (c < 0 || c > 1) throw new ArgumentException("An observed or inferred decision needs confidence, 0 to 1.");
            d.Confidence = c;
        }
        var supersedes = input["supersedes"]?.Type == JTokenType.Integer ? input.Value<int>("supersedes") : (int?)null;
        string? superseded = null;
        memory.Update(key, data =>
        {
            if (data.Decisions.Count >= DecisionBook.MaxDecisions)
                throw new InvalidOperationException($"This model has {DecisionBook.MaxDecisions} decisions; forget some first.");
            data.Title = title;
            if (supersedes != null)
            {
                var old = data.Decisions.FirstOrDefault(x => x.Id == supersedes) ?? throw new ArgumentException($"No decision {supersedes}.");
                if (old.Status == DecisionStatus.Superseded) throw new ArgumentException($"Decision {supersedes} was already superseded by {old.SupersededBy}.");
                d.Supersedes = old.Id;
                d.Id = data.NextDecision++;
                old.Status = DecisionStatus.Superseded;
                old.SupersededBy = d.Id;
                superseded = $"{old.Id} \"{old.Value}\"";
            }
            else d.Id = data.NextDecision++;
            data.Decisions.Add(d);
        });
        var reply = new JObject { ["added"] = d.Id };
        if (superseded != null) reply["superseded"] = superseded;
        if (!d.IsSuggestion)
            reply["next"] = "Recorded, not approved: it guides proposals you review. To let it drive unattended work, the architect approves it in Revit (action approve).";
        var conflicts = DecisionBook.Conflicts(memory.Load(key).Decisions).Where(c => c.A.Id == d.Id || c.B.Id == d.Id).ToList();
        if (conflicts.Count > 0)
            reply["conflicts"] = new JArray(conflicts.Select(c => new JObject { ["with"] = c.A.Id == d.Id ? c.B.Id : c.A.Id, ["why"] = c.Why }));
        return CortexResult<object>.Ok(reply);
    }

    private static int Id(JObject input) =>
        input["id"]?.Type == JTokenType.Integer ? input.Value<int>("id") : throw new ArgumentException("id is required.");

    private static Decision Find(ProjectMemoryData data, int id) =>
        data.Decisions.FirstOrDefault(d => d.Id == id) ?? throw new ArgumentException($"No decision {id}.");

    private static CortexResult<object> Edit(JObject input, ProjectMemory memory, string key)
    {
        var id = Id(input);
        var wasApproved = false;
        Decision edited = null!;
        memory.Update(key, data =>
        {
            var d = Find(data, id);
            if (d.Status == DecisionStatus.Superseded) throw new ArgumentException($"Decision {id} was superseded by {d.SupersededBy}; edit that one.");
            if (input["value"] != null) d.Value = Text(input, "value", 500);
            if (input["topic"] != null) d.Topic = Text(input, "topic", 120);
            if (input["reason"] != null) d.Reason = Text(input, "reason", 1000, required: false);
            if (input["scope"] != null) d.Scope = Scope(input["scope"]);
            if (input["except"] != null) d.Except = Strings(input["except"]);
            if (input["exceptElements"] != null) d.ExceptElements = Strings(input["exceptElements"]);
            wasApproved = d.Approved;
            // What was approved is no longer what it says.
            d.Approved = false; d.ApprovedAt = null;
            d.Revision++;
            d.At = DateTime.Now;
            edited = d;
        });
        var o = new JObject { ["edited"] = id, ["revision"] = edited.Revision };
        if (wasApproved) o["next"] = "It was approved; the change needs approving again.";
        return CortexResult<object>.Ok(o);
    }

    private static CortexResult<object> Approve(JObject input, CortexSession session, ProjectMemory memory, string key)
    {
        var id = Id(input);
        var d = Find(memory.Load(key), id);
        if (d.IsSuggestion)
            return Fail($"Decision {id} is {Lower(d.Kind)}: a suggestion. Record it as a rule (add, supersedes {id}) to approve it.");
        if (d.Status != DecisionStatus.Active) return Fail($"Decision {id} is {Lower(d.Status)}.");
        if (d.Approved) return CortexResult<object>.Ok(new JObject { ["approved"] = id, ["note"] = "Already approved." });
        var revision = d.Revision;
        var text = $"{d.Topic}: {d.Value}" + (ScopeText(d) is { } w ? Environment.NewLine + "Where: " + w : "")
                   + (d.Except is { Count: > 0 } ? Environment.NewLine + "Except: " + string.Join(", ", d.Except) : "")
                   + (d.Reason != null ? Environment.NewLine + "Why: " + d.Reason : "")
                   + Environment.NewLine + Environment.NewLine + "Approved rules may drive changes without asking each time (within a delegation).";
        if (!session.RequestConfirmation("approve this rule for the model", 1, text, critical: true))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Not approved. The rule still guides proposals only.");
        var ok = false;
        memory.Update(key, data =>
        {
            var now = Find(data, id);
            // Changed while the dialog was open: what the architect saw is not what is stored.
            if (now.Revision != revision || now.Status != DecisionStatus.Active) return;
            now.Approved = true;
            now.ApprovedAt = DateTime.Now;
            ok = true;
        });
        return ok
            ? CortexResult<object>.Ok(new JObject { ["approved"] = id })
            : Fail($"Decision {id} changed while the dialog was open. Nothing was approved; ask again.");
    }

    private static CortexResult<object> Pin(JObject input, ProjectMemory memory, string key)
    {
        var id = Id(input);
        var pinned = input["pinned"]?.Type != JTokenType.Boolean || input.Value<bool>("pinned");
        memory.Update(key, data => Find(data, id).Pinned = pinned);
        return CortexResult<object>.Ok(new JObject { ["id"] = id, ["pinned"] = pinned });
    }

    private static CortexResult<object> Forget(JObject input, ProjectMemory memory, string key)
    {
        var id = Id(input);
        memory.Update(key, data =>
        {
            var d = Find(data, id);
            data.Decisions.Remove(d);
            foreach (var other in data.Decisions)
            {
                if (other.Supersedes == id) other.Supersedes = null;
                if (other.SupersededBy == id) { other.SupersededBy = null; other.Status = DecisionStatus.Active; }
            }
        });
        return CortexResult<object>.Ok(new JObject { ["forgotten"] = id });
    }

    private static CortexResult<object> Conflicts(ProjectMemory memory, string key)
    {
        var list = DecisionBook.Conflicts(memory.Load(key).Decisions);
        return CortexResult<object>.Ok(new JObject
        {
            ["conflicts"] = new JArray(list.Select(c => new JObject { ["a"] = Describe(c.A), ["b"] = Describe(c.B), ["why"] = c.Why })),
            ["next"] = list.Count == 0 ? null : "Ask the architect which applies, then supersede, narrow (edit scope) or add an exception."
        });
    }

    private static CortexResult<object> Applicable(JObject input, ProjectMemory memory, string key)
    {
        var topic = Text(input, "topic", 120);
        var c = input["context"] as JObject ?? new JObject();
        var context = new DecisionContext
        {
            Level = c["level"]?.ToString(), View = c["view"]?.ToString(), Category = c["category"]?.ToString(),
            Element = c["element"]?.ToString(), Words = Strings(c["words"]) ?? new List<string>()
        };
        var unattended = input["unattended"]?.Type == JTokenType.Boolean && input.Value<bool>("unattended");
        var list = DecisionBook.Applicable(memory.Load(key).Decisions, topic, context, unattended, withSuggestions: !unattended);
        var o = new JObject { ["topic"] = topic, ["applies"] = new JArray(list.Select(d => Describe(d))) };
        if (list.Count == 0) o["note"] = unattended ? "No approved rule applies: ask the architect." : "Nothing recorded applies here.";
        else if (!list[0].IsSuggestion) o["follow"] = list[0].Id;
        else o["note"] = "Only suggestions apply: confirm with the architect before acting.";
        return CortexResult<object>.Ok(o);
    }

    private static CortexResult<object> Export(ProjectMemory memory, string key, string title)
    {
        var data = memory.Load(key);
        var folder = Path.Combine(Security.CortexSettings.HomeFolder, "exports");
        Directory.CreateDirectory(folder);
        var safe = new string(title.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch).ToArray());
        var file = Path.Combine(folder, $"{safe}-decisions-{DateTime.Now:yyyyMMdd-HHmm}.json");
        Storage.AtomicFile.Write(file, new { model = title, exported = DateTime.Now, decisions = data.Decisions });
        return CortexResult<object>.Ok(new JObject { ["file"] = file, ["decisions"] = data.Decisions.Count });
    }
}
