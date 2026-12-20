using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;

namespace RevitFlux.Core.Tasks;

/// <summary>
/// The delegation tool, host-free. The assistant may ask for a delegation; only the user grants
/// it, in a Revit dialog that Auto mode does not answer. Stopping one never asks. Deletes,
/// type-wide edits, collateral changes, broad replaces and external effects still ask.
/// </summary>
public static class DelegationActions
{
    public const int DefaultMinutes = 30;
    public const int DefaultPerChange = 50;
    public const int DefaultTotal = 200;

    public static CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var action = (input["action"]?.ToString() ?? "status").Trim().ToLowerInvariant();
        return action switch
        {
            "status" => CortexResult<object>.Ok(Status(session)),
            "request" => Request(input, session),
            "stop" => Stop(input, session),
            _ => CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'. Use status, request or stop.")
        };
    }

    public static JObject Status(CortexSession session)
    {
        var authority = session.Authority;
        var active = authority.Active();
        var data = new JObject
        {
            ["mode"] = authority.Mode.ToString().ToLowerInvariant(),
            ["active"] = new JArray(active.Select(p => Describe(p, session)))
        };
        if (authority.LastEnded() is { } ended)
            data["lastEnded"] = new JObject { ["id"] = ended.Id, ["because"] = ended.RevokedBecause };
        data["delegable"] = new JArray(Authority.Delegable.Keys);
        return data;
    }

    private static JObject Describe(DelegatedPolicy p, CortexSession session)
    {
        var o = new JObject
        {
            ["id"] = p.Id,
            ["operations"] = new JArray(p.Operations.OrderBy(x => x, StringComparer.Ordinal)),
            ["until"] = p.ExpiresUtc.ToLocalTime().ToString("HH:mm"),
            ["elementsUsed"] = p.ElementsUsed,
            ["maxTotal"] = p.MaxElementsTotal,
            ["maxPerChange"] = p.MaxElementsPerChange,
            ["where"] = p.SameViewOnly ? "one view" : "any view of the model"
        };
        if (p.Scope.DocumentToken != session.DocumentToken) o["note"] = "bound to another model: it does not apply here";
        return o;
    }

    private static CortexResult<object> Request(JObject input, CortexSession session)
    {
        var authority = session.Authority;
        if (authority.Mode == AuthorityMode.Inspect)
            return CortexResult<object>.Fail(CortexErrorCode.PermissionDenied, "Inspect mode allows reads only: nothing can be delegated.");
        var ops = Names(input["operations"]);
        if (ops.Count == 0)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Name the operations: {string.Join(", ", Authority.Delegable.Keys)}.");
        var unknown = ops.Where(o => !Authority.Delegable.ContainsKey(o)).ToList();
        if (unknown.Count > 0)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                $"Cannot be delegated: {string.Join(", ", unknown)}. Delegable: {string.Join(", ", Authority.Delegable.Keys)}. Other changes keep asking.");
        var minutes = Int(input["minutes"], DefaultMinutes);
        if (minutes < 1 || minutes > Authority.MaxDelegation.TotalMinutes)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"minutes: 1 to {Authority.MaxDelegation.TotalMinutes:0}.");
        var perChange = Int(input["maxPerChange"], DefaultPerChange);
        var total = Int(input["maxTotal"], Math.Max(DefaultTotal, perChange));
        if (perChange < 1 || total < perChange || total > 5000)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "Limits: maxPerChange at least 1, maxTotal at least maxPerChange and at most 5000.");
        var sameView = input["sameView"]?.Type == JTokenType.Boolean ? input.Value<bool>("sameView") : true;
        var scope = session.CurrentScope();
        if (scope == null) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "Open a model first: a delegation belongs to one model.");
        if (sameView && scope.ViewId == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No active view to bind to: open a view, or ask with sameView false.");

        var names = string.Join(", ", ops.Select(o => Authority.Delegable[o]));
        var reason = input["reason"]?.ToString()?.Trim();
        var model = ModelName(scope.ModelIdentity);
        var description =
            $"Without asking, for {minutes} minutes: {names}." + Environment.NewLine +
            $"In {(model == null ? "this model" : "\"" + model + "\"")}{(sameView ? ", in the active view only" : "")}; at most {perChange} per change." + Environment.NewLine +
            "Deletes, type-wide edits and anything outside the model still ask. A new warning ends it; so do switching models and Turn off." +
            (string.IsNullOrEmpty(reason) ? "" : Environment.NewLine + Environment.NewLine + "Why: " + reason) +
            Environment.NewLine + Environment.NewLine + "Stop it any time with Stop in the RevitFlux status panel.";
        if (!session.RequestConfirmation($"make changes without asking for {minutes} minutes, up to", total, description, critical: true))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Not granted. Each change keeps asking.");
        // The answer counts for the model it was asked in (RequestConfirmation checks), and the
        // policy binds to the scope as it was when the user said yes.
        var policy = authority.Delegate(ops, session.CurrentScope() ?? scope, TimeSpan.FromMinutes(minutes), perChange, total, sameView);
        var reply = Describe(policy, session);
        reply["next"] = "Changes inside these limits now run without a dialog; the reply says 'delegated'. Stop: delegation stop.";
        return CortexResult<object>.Ok(reply);
    }

    private static CortexResult<object> Stop(JObject input, CortexSession session)
    {
        var id = input["id"]?.ToString()?.Trim();
        if (string.IsNullOrEmpty(id))
        {
            var count = session.Authority.Active().Count;
            session.Authority.RevokeAll("stopped by the assistant");
            return CortexResult<object>.Ok(new JObject { ["stopped"] = count, ["mode"] = session.Authority.Mode.ToString().ToLowerInvariant() });
        }
        return session.Authority.Revoke(id!, "stopped by the assistant")
            ? CortexResult<object>.Ok(new JObject { ["stopped"] = 1, ["mode"] = session.Authority.Mode.ToString().ToLowerInvariant() })
            : CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"No active delegation '{id}'.");
    }

    /// <summary>The status panel's banner: null when nothing is delegated.</summary>
    public static (string Title, string Detail)? Banner(Authority authority)
    {
        var active = authority.Active();
        if (active.Count == 0) return null;
        var ops = string.Join(", ", active.SelectMany(p => p.Operations).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(o => Authority.DelegableLabel.TryGetValue(o, out var label) ? label : o).OrderBy(x => x, StringComparer.Ordinal));
        var used = active.Sum(p => p.ElementsUsed);
        var total = active.Sum(p => p.MaxElementsTotal);
        var until = active.Max(p => p.ExpiresUtc).ToLocalTime();
        var where = active.All(p => p.SameViewOnly) ? "one view" : "this model";
        return ($"Allowed without asking: {ops}", $"{used} of {total} elements · {where} · until {until:HH:mm}");
    }

    /// <summary>A readable model name from its identity (path:/central:/unsaved:).</summary>
    public static string? ModelName(string? identity)
    {
        if (string.IsNullOrEmpty(identity)) return null;
        identity = Graphs.ModelKey.Readable(identity!);
        var i = identity.IndexOf(':');
        var rest = i >= 0 ? identity.Substring(i + 1) : identity;
        if (identity.StartsWith("central:", StringComparison.Ordinal)) return null; // a GUID says nothing
        try { return Path.GetFileNameWithoutExtension(rest); } catch (ArgumentException) { return rest; }
    }

    private static List<string> Names(JToken? t) => t switch
    {
        JArray a => a.Select(x => x.ToString().Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        JValue v when v.Type == JTokenType.String => v.ToString().Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        _ => new List<string>()
    };

    private static int Int(JToken? t, int fallback) => t?.Type == JTokenType.Integer ? t.Value<int>() : fallback;
}
