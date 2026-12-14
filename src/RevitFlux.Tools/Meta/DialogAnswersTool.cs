using System;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;

namespace RevitFlux.Tools.Meta;

/// <summary>
/// Declares answers for Revit dialogs the next calls may raise, so a call is not left waiting
/// on a dialog. Answers apply only during RevitFlux calls and expire; each use is reported.
/// </summary>
[ToolSafety(false, false)]
public class DialogAnswersTool : ICortexTool
{
    public string Name => "dialog_answers";
    public string Category => "Meta";
    public bool RequiresDocument => false;
    public bool IsDynamic => false;
    public string Description => "Declare answers for Revit dialogs during the next calls; list or clear them.";

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var action = (input["action"]?.Value<string>() ?? "set").ToLowerInvariant();
        var now = DateTime.UtcNow;
        switch (action)
        {
            case "clear":
                session.Dialogs.Clear();
                return CortexResult<object>.Ok(new JObject { ["cleared"] = true });
            case "list":
                return CortexResult<object>.Ok(List(session, now));
            case "set":
                var rules = (input["answers"] as JArray ?? new JArray()).OfType<JObject>()
                    .Select(a => (a["match"]?.Value<string>() ?? "", a["answer"]?.Value<string>() ?? "")).ToList();
                if (rules.Count == 0)
                    return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "answers needs [{match, answer}]");
                var error = session.Dialogs.Set(rules, input["minutes"]?.Value<double>() ?? 10, now);
                return error != null
                    ? CortexResult<object>.Fail(CortexErrorCode.InvalidInput, error)
                    : CortexResult<object>.Ok(List(session, now));
            default:
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'", suggestion: "Use set, list or clear.");
        }
    }

    private static JObject List(CortexSession session, DateTime now)
    {
        var active = session.Dialogs.Active(now);
        var o = new JObject { ["answers"] = new JArray(active.Select(r => new JObject { ["match"] = r.Match, ["answer"] = r.Answer })) };
        if (active.Count > 0) o["expiresInMinutes"] = Math.Round((active[0].ExpiresUtc - now).TotalMinutes, 1);
        return o;
    }
}
