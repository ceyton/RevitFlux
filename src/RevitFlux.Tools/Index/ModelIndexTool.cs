using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Index;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Index;

/// <summary>
/// The model's index of elements and references: "what does a change of these affect?" and "why
/// is this element affected by that one?", answered with evidence (verified reference, geometric
/// inference or possible impact). Built on first use within a time budget; the rest continues
/// while Revit is idle, and every reply says how complete the index is.
/// </summary>
[ToolSafety(true, false)]
public class ModelIndexTool : ICortexTool
{
    public string Name => "model_index";
    public string Category => "Project";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "What a change affects and why (evidence paths), from the model's index: status | build | impact | why.";

    public const int MaxListed = 40;

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var (doc, error) = ToolHelpers.RequireDocument(session);
        if (doc == null) return error!;
        var token = session.DocumentToken;
        if (string.IsNullOrEmpty(token))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No model is bound to this session yet: activate a view and try again.");
        var action = (input["action"]?.ToString() ?? "status").Trim().ToLowerInvariant();
        var registry = ModelIndexRegistry.Shared;
        if (action == "status")
        {
            var found = registry.Find(token!);
            return CortexResult<object>.Ok(found == null
                ? new JObject { ["built"] = false, ["next"] = "model_index build (or any impact/why) builds it" }
                : IndexQueries.Status(found));
        }
        var seconds = Math.Max(0.1, Math.Min(10, input["seconds"]?.Value<double?>() ?? (action == "build" ? 3 : 1.5)));
        var index = registry.Ensure(token!, new RevitIndexReader(doc), TimeSpan.FromSeconds(seconds));
        var status = IndexQueries.Status(index);
        switch (action)
        {
            case "build":
                return CortexResult<object>.Ok(new JObject { ["index"] = status });
            case "impact":
            {
                var seeds = Ids(index, input["ids"], out var unknown);
                if (seeds.Count == 0) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "ids: element ids or UniqueIds, e.g. [3003]" + Unknown(unknown));
                var depth = Math.Max(1, Math.Min(8, input["depth"]?.Value<int?>() ?? IndexQueries.DefaultDepth));
                var weakest = ParseEvidence(input["evidence"]?.ToString()) ?? Evidence.Possible;
                var reached = IndexQueries.Impact(index, seeds, out var complete, depth, weakest: weakest);
                var affected = reached.Where(p => !seeds.Contains(p.Key)).OrderByDescending(p => p.Value.Evidence).ThenBy(p => p.Value.Steps.Count).ToList();
                var rows = new JArray(affected.Take(MaxListed).Select(p =>
                {
                    var o = p.Value.ToJson(index);
                    o.AddFirst(new JProperty("id", p.Key));
                    return o;
                }));
                var reply = new JObject
                {
                    ["affected"] = affected.Count,
                    ["byEvidence"] = new JObject(affected.GroupBy(p => p.Value.Evidence).Select(g => new JProperty(g.Key.ToString().ToLowerInvariant(), g.Count()))),
                    ["items"] = rows
                };
                if (affected.Count > MaxListed) reply["itemsOmitted"] = affected.Count - MaxListed;
                if (!complete) reply["stoppedEarly"] = $"depth {depth} or {IndexQueries.DefaultMaxNodes} elements reached: there may be more";
                AddUnknown(reply, unknown);
                reply["index"] = status;
                return CortexResult<object>.Ok(reply);
            }
            case "why":
            {
                var from = Ids(index, input["from"], out var unknownFrom);
                var to = Ids(index, input["to"], out var unknownTo);
                if (from.Count != 1 || to.Count != 1)
                    return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "why needs one 'from' (what changed) and one 'to' (what may be affected), as id or UniqueId" + Unknown(unknownFrom.Concat(unknownTo).ToList()));
                var path = IndexQueries.Why(index, from[0], to[0]);
                var reply = path == null
                    ? new JObject { ["affected"] = false, ["note"] = $"No path from {index.LabelOf(from[0])} to {index.LabelOf(to[0])} in the index" + (index.Complete ? "." : " (the index is not complete yet).") }
                    : new JObject { ["affected"] = true, ["evidence"] = path.Evidence.ToString().ToLowerInvariant(), ["path"] = path.ToJson(index)["path"] };
                reply["index"] = status;
                return CortexResult<object>.Ok(reply);
            }
            default:
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'. Use status, build, impact or why.");
        }
    }

    private static Evidence? ParseEvidence(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "verified" => Evidence.Verified,
        "geometric" => Evidence.Geometric,
        "possible" => Evidence.Possible,
        _ => null
    };

    /// <summary>Numbers are this session's ids; text is a UniqueId. Unknown ones are reported, never guessed.</summary>
    public static List<long> Ids(ModelIndex index, JToken? token, out List<string> unknown)
    {
        unknown = new List<string>();
        var ids = new List<long>();
        if (token == null) return ids;
        var items = token is JArray a ? a.ToList() : new List<JToken> { token };
        foreach (var t in items)
        {
            var text = t.ToString().Trim();
            if (long.TryParse(text, out var n))
            {
                if (index.Node(n) != null || index.Gone(n) != null) ids.Add(n);
                else unknown.Add(text);
            }
            else if (index.IdOf(text) is { } byUid) ids.Add(byUid);
            else unknown.Add(text);
        }
        return ids.Distinct().ToList();
    }

    private static string Unknown(List<string> unknown) => unknown.Count == 0 ? "" : $". Not in the index: {string.Join(", ", unknown.Take(5))}";

    private static void AddUnknown(JObject reply, List<string> unknown)
    {
        if (unknown.Count > 0) reply["notInIndex"] = new JArray(unknown.Take(10));
    }
}
