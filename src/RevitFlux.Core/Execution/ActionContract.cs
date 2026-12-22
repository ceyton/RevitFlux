using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tasks;
using RevitFlux.Core.Tools;

namespace RevitFlux.Core.Execution;

/// <summary>Where an action came from. Inline actions run inside another call's undo boundary.</summary>
public enum ActionOrigin
{
    /// <summary>A direct call (listed tool or run_tool), through the request queue.</summary>
    Call,
    /// <summary>One call of batch_execute.</summary>
    Batch,
    /// <summary>One tool node of a graph run.</summary>
    Graph
}

/// <summary>
/// One contract for every way a tool runs: a direct call, a batch call and a graph node get the
/// same refusals, the same preview/apply rule, the same scope checks and the same reading of a
/// tool's reply. The queue checks dependencies at the boundary of what the user asked for (the
/// call, the batch, the graph run); inline actions are not refused for changes an earlier
/// step of the same batch or graph made.
/// </summary>
public static class ActionContract
{
    /// <summary>Tools that act on the active view when no view is given.</summary>
    private static readonly HashSet<string> ViewWhenImplicit = new HashSet<string>(StringComparer.Ordinal)
    {
        "create_color_legend", "create_dimensions", "create_text_note", "create_spot_elevations",
        "tag_elements", "edit_tags", "tag_rooms", "tag_walls", "color_elements", "create_array", "create_filled_region",
        "create_filled_regions", "create_detail_items", "override_graphics", "view_graphics", "view_crop",
        "datum_extents", "sheet_layout"
    };

    private static readonly string[] ViewKeys = { "viewId", "view_id", "viewIds", "targetViewId", "view", "sheetId" };

    /// <summary>operate_element actions that change the active view.</summary>
    private static readonly HashSet<string> ViewActions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "hide", "temphide", "isolate", "unhide", "resetisolate", "setcolor", "settransparency"
    };

    /// <summary>
    /// What a write depends on beyond its model: the selection when it acts on "the selected
    /// elements", the active view when it draws in "the current view". Bound when the request is
    /// made and compared right before the write runs.
    /// </summary>
    public static ScopeDependency DependenciesOf(string tool, JObject args)
    {
        var on = ScopeDependency.Document;
        // operate_element wraps its arguments in "data".
        if (tool == "operate_element" && args["data"] is JObject data) args = data;
        var scope = args["scope"]?.Type == JTokenType.String ? args["scope"]!.ToString() : null;
        if (string.Equals(scope, "selection", StringComparison.OrdinalIgnoreCase)) on |= ScopeDependency.Selection;
        if (string.Equals(scope, "active_view", StringComparison.OrdinalIgnoreCase)) on |= ScopeDependency.View;
        if (args["useSelection"]?.Type == JTokenType.Boolean && args["useSelection"]!.Value<bool>()) on |= ScopeDependency.Selection;
        var noView = ViewKeys.All(k => args[k] == null || args[k]!.Type == JTokenType.Null);
        if (ViewWhenImplicit.Contains(tool) && noView) on |= ScopeDependency.View;
        if (tool == "operate_element" && args["action"]?.ToString() is { } action && ViewActions.Contains(action) && noView) on |= ScopeDependency.View;
        return on;
    }

    /// <summary>
    /// Takes <c>ifRevision</c> out of the arguments (like idempotencyKey: the tool never sees it).
    /// Returns an error for a value that is not a whole number.
    /// </summary>
    public static string? TakeExpectedRevision(JObject args, out long? revision)
    {
        revision = null;
        if (args["ifRevision"] is not JToken t) return null;
        args.Remove("ifRevision");
        if (t.Type == JTokenType.Integer && t.Value<long>() >= 0) { revision = t.Value<long>(); return null; }
        if (t.Type == JTokenType.String && long.TryParse(t.ToString(), out var n) && n >= 0) { revision = n; return null; }
        return "ifRevision must be the model revision a reply gave (a whole number)";
    }

    /// <summary>
    /// Why a write may no longer run; null when it may. The model, Revit and connection are
    /// always checked; the selection and view when the write depends on them; the revision when
    /// the caller said which state it planned against (ifRevision).
    /// </summary>
    public static string? ScopeProblem(ScopeToken? bound, ScopeToken? now, ScopeDependency on, long? expectedRevision, long currentRevision)
    {
        if (bound != null)
        {
            var drift = bound.Drift(now, on | ScopeDependency.Document);
            if (drift.Count > 0)
                return $"Not run: {string.Join("; ", drift)} since this change was requested. Nothing was changed; " +
                    (drift.Any(d => d.Contains("selection") || d.Contains("view")) ? "check what it should act on now, then ask again." : "ask again in the current model.");
        }
        if (expectedRevision is { } expected && expected != currentRevision)
            return $"Not run: the model changed since revision {expected} (now {currentRevision}). Nothing was changed; " +
                $"read what the change depends on again, then send it with ifRevision {currentRevision}.";
        return null;
    }

    /// <summary>
    /// Inline actions (batch calls, graph nodes): refused for tools that cannot run inside
    /// another call's undo boundary. Null when the tool may run here.
    /// </summary>
    public static string? Blocked(string tool, JObject args, ActionOrigin origin)
    {
        if (origin == ActionOrigin.Call) return null;
        if (tool == "send_code_to_revit")
            return origin == ActionOrigin.Graph ? "scripts cannot run inside a graph: call send_code_to_revit directly" : "cannot run inside a batch";
        if (tool is "batch_execute" or "get_job_result") return "cannot run inside a " + (origin == ActionOrigin.Graph ? "graph" : "batch");
        if (tool is "graph" or "widget" && origin == ActionOrigin.Graph) return "a graph cannot run another graph";
        if (tool == "document" && string.Equals(args["action"]?.ToString(), "save", StringComparison.OrdinalIgnoreCase))
            return "save cannot run inside a " + (origin == ActionOrigin.Graph ? "graph" : "batch");
        return null;
    }

    /// <summary>
    /// Runs an inline action: exceptions become failures, and a reply that says
    /// <c>success: false</c> at the top is a failure (a step must never count as done when the
    /// tool itself says it failed).
    /// </summary>
    public static CortexResult<object> Execute(ICortexTool tool, JObject args, CortexSession session)
    {
        CortexResult<object> r;
        try { r = tool.Execute(args, session); }
        catch (Exception ex) { return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"{tool.Name} failed: {ex.Message}"); }
        return Interpret(r);
    }

    public static CortexResult<object> Interpret(CortexResult<object> r)
    {
        if (!r.Success || r.Data == null) return r;
        var data = r.Data as JToken ?? JToken.FromObject(r.Data);
        if (data is JObject o && o["success"]?.Type == JTokenType.Boolean && !o["success"]!.Value<bool>())
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, o["error"]?.ToString() ?? o["message"]?.ToString() ?? "Failed",
                context: o.Properties().ToDictionary(p => p.Name, p => (object)p.Value));
        return r;
    }
}
