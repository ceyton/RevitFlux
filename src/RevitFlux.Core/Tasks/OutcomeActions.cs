using System;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;

namespace RevitFlux.Core.Tasks;

/// <summary>
/// The write_outcomes tool, host-free: lists keyed writes and settles the ones whose outcome is
/// unknown. Settling as committed makes the key replay; settling as not done lets the same key
/// run again, so that always asks the user (critical: Auto mode does not answer it).
/// </summary>
public static class OutcomeActions
{
    public const int DefaultTake = 20;

    public static CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var journal = session.Journal;
        if (journal == null) return CortexResult<object>.Fail(CortexErrorCode.Unknown, "The outcome journal is not available.");
        var action = (input["action"]?.ToString() ?? "list").Trim().ToLowerInvariant();
        switch (action)
        {
            case "list":
                return List(journal, session, input["all"]?.Type == JTokenType.Boolean && input.Value<bool>("all"),
                    Math.Max(1, Math.Min(100, input["limit"]?.Type == JTokenType.Integer ? input.Value<int>("limit") : DefaultTake)));
            case "reconcile":
                return Reconcile(journal, session, input);
            default:
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'. Use list or reconcile.");
        }
    }

    private static CortexResult<object> List(OutcomeJournal journal, CortexSession session, bool all, int limit)
    {
        var open = journal.Unresolved();
        var shown = all ? journal.Recent(limit) : open.Take(limit).ToList();
        var total = all ? journal.Count : open.Count;
        var data = new JObject
        {
            ["unresolved"] = open.Count,
            ["entries"] = new JArray(shown.Select(e => Describe(e, session)))
        };
        if (total > shown.Count) data["entriesOmitted"] = total - shown.Count;
        if (open.Count > 0)
            data["next"] = "Check the model for each unresolved write, then reconcile {key, state: committed|notRun|partial, note: what you checked}.";
        return CortexResult<object>.Ok(data);
    }

    private static JObject Describe(OutcomeEntry e, CortexSession session)
    {
        var o = new JObject
        {
            ["key"] = e.Key,
            ["tool"] = e.Tool,
            ["state"] = Name(e.State),
            ["started"] = e.StartedUtc.ToString("yyyy-MM-dd HH:mm:ss") + "Z"
        };
        if (e.FinishedUtc != null) o["finished"] = e.FinishedUtc.Value.ToString("yyyy-MM-dd HH:mm:ss") + "Z";
        if (!string.IsNullOrEmpty(e.Summary)) o["summary"] = e.Summary;
        // Document tokens are per Revit session: a different one is another model or an earlier session.
        o["thisModel"] = !string.IsNullOrEmpty(e.DocumentToken) && e.DocumentToken == session.DocumentToken;
        return o;
    }

    internal static string Name(OutcomeState s) => s switch
    {
        OutcomeState.NotRun => "notRun",
        OutcomeState.RolledBack => "rolledBack",
        _ => char.ToLowerInvariant(s.ToString()[0]) + s.ToString().Substring(1)
    };

    private static CortexResult<object> Reconcile(OutcomeJournal journal, CortexSession session, JObject input)
    {
        var key = input["key"]?.ToString()?.Trim();
        if (string.IsNullOrEmpty(key)) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "key is required.");
        var note = input["note"]?.ToString()?.Trim();
        if (string.IsNullOrEmpty(note))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "note is required: say what you checked in the model.");
        OutcomeState state;
        switch ((input["state"]?.ToString() ?? "").Trim().ToLowerInvariant())
        {
            case "committed": case "done": state = OutcomeState.Committed; break;
            case "partial": state = OutcomeState.Partial; break;
            case "notrun": case "not_run": case "notdone": state = OutcomeState.NotRun; break;
            default:
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "state must be committed, partial or notRun.");
        }
        var entry = journal.Get(key!);
        if (entry == null) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"No write with key '{key}'.");
        if (entry.State == OutcomeState.Pending)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                $"'{key}' is still running (here or in another Revit); its outcome will be recorded. If that Revit closed first, it shows as unknown after RevitFlux restarts.");
        if (entry.State != OutcomeState.Unknown)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"'{key}' is already settled: {Name(entry.State)}. Nothing changed.");
        if (state == OutcomeState.NotRun &&
            !session.RequestConfirmation($"mark '{entry.Tool}' as not done, so it may run again", 1,
                $"The outcome of this write is unknown. Check the model first: if it did happen, running it again changes the model twice. Checked: {note}",
                critical: true))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Not confirmed. The write stays unresolved.");
        if (!journal.Reconcile(key!, state, note!))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"'{key}' was settled meanwhile. Nothing changed.");
        return CortexResult<object>.Ok(new JObject
        {
            ["key"] = key,
            ["state"] = Name(state),
            ["next"] = state == OutcomeState.NotRun
                ? "The same key may run again."
                : "The same key now replays this outcome; it will not run again."
        });
    }
}
