using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Core.Tools;

/// <summary>How a call may touch the model.</summary>
public enum CallMode
{
    /// <summary>Reads only.</summary>
    Read,
    /// <summary>Reports what would change; must not change the model.</summary>
    Preview,
    /// <summary>Changes the model.</summary>
    Apply
}

/// <summary>The decision for one call: its mode, or why it may not run.</summary>
public sealed class PreviewDecision
{
    public CallMode Mode { get; }
    /// <summary>Set when the call must be refused before it reaches the tool.</summary>
    public string? Error { get; }
    /// <summary>The tool honours dryRun for this action: the router writes the decided value
    /// into the arguments so the tool's own default can never disagree.</summary>
    public bool Honoured { get; }

    internal PreviewDecision(CallMode mode, bool honoured, string? error = null)
    {
        Mode = mode;
        Honoured = honoured;
        Error = error;
    }
}

/// <summary>
/// One place that decides preview versus apply for every route (direct call, run_tool, batch,
/// graph, canvas). A tool's own dryRun default is declared here, per action, so a library node
/// that leaves dryRun out and a caller that sends it get the same meaning. A preview asked of a
/// tool or action that cannot preview is refused before anything runs: it never falls through
/// to a write.
/// </summary>
public static class PreviewPolicy
{
    /// <summary>Any action of the tool.</summary>
    private const string AnyAction = "*";

    /// <summary>tool -> action -> preview when dryRun is left out. Listed actions honour dryRun.</summary>
    private static readonly Dictionary<string, Dictionary<string, bool>> Honours =
        new Dictionary<string, Dictionary<string, bool>>(StringComparer.OrdinalIgnoreCase)
        {
            ["delete_element"] = Any(true),
            ["create_level"] = Actions(("create", true), ("set", false), ("rename", false), ("delete", false)),
            ["operate_element"] = Actions(("delete", false)),
            ["wipe_empty_tags"] = Any(true),
            ["batch_rename"] = Any(true),
            ["import_from_excel"] = Any(true),
            ["rename_families"] = Any(true),
            ["renumber_elements"] = Any(true),
            ["set_material_properties"] = Any(true),
            ["add_prefix_suffix"] = Any(true),
            ["bulk_modify_parameter_values"] = Any(true),
            ["clear_parameter_values"] = Any(true),
            ["sync_csv_parameters"] = Any(true),
            ["transfer_parameters"] = Any(true),
            ["purge_unused"] = Any(true),
            ["set_compound_structure"] = Any(true),
            ["manage_unplaced_views"] = Any(true),
            ["rename_views"] = Any(true),
            ["edit_text_notes"] = Any(false),
            ["create_detail_items"] = Any(false),
            ["create_filled_regions"] = Any(false),
            ["place_instances"] = Any(false),
            ["manage_project_parameters"] = Actions(("set_group", true)),
            ["families"] = Actions(("replace_type", true), ("unload", true)),
            ["view_sheet_sets"] = Actions(("delete", true)),
            ["audit_model"] = Actions(("fix", true)),
            ["graph"] = Actions(("delete", true)),
            ["widget"] = Actions(("import", true), ("remove", true)),
            ["tag_elements"] = Actions(("from_example", true)),
            ["drawing_package"] = Actions(("apply", true)),
            ["unit_package"] = Actions(("apply", true)),
            ["facade_fins"] = Actions(("apply", true)),
            ["fix_visibility"] = Any(true),
        };

    /// <summary>Actions of a write tool that only read: dryRun is meaningless and harmless there.</summary>
    private static readonly Dictionary<string, HashSet<string>> ReadActions =
        new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["families"] = Set("types"),
            ["audit_model"] = Set("run", "learn", "standards", "get"),
            ["manage_project_parameters"] = Set("list"),
            ["operate_element"] = Set("select", "selectionbox"),
            ["edit_tags"] = Set("get"),
            ["datum_extents"] = Set("get"),
            ["sheet_layout"] = Set("get"),
            ["graph"] = Set("history", "get", "list", "show"),
            ["widget"] = Set("get", "list"),
            // Only apply changes the model; the rest read it or keep rules on this computer.
            ["drawing_package"] = Set("learn", "rules", "list", "lock", "unlock", "approve", "protect", "unprotect", "plan", "review", "delete"),
            ["unit_package"] = Set("list", "units", "remove", "learn", "set", "change", "approve", "plan", "review", "check", "delete"),
            ["facade_fins"] = Set("resolve", "study", "lock", "unlock", "override"),
        };

    /// <summary>Default action when the arguments name none.</summary>
    private static readonly Dictionary<string, string> DefaultActions =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["create_level"] = "create",
            ["audit_model"] = "run",
            ["families"] = "types",
            ["edit_tags"] = "get",
            ["datum_extents"] = "get",
            ["sheet_layout"] = "get",
            ["manage_project_parameters"] = "list",
            ["drawing_package"] = "plan",
            ["unit_package"] = "plan",
            ["facade_fins"] = "study",
            ["widget"] = "list",
        };

    /// <summary>The action a call names, lower case; the tool's default when it names none.</summary>
    public static string ActionOf(string tool, JObject? args)
    {
        // Tagging like an example is its own action: it previews by default.
        if (tool.Equals("tag_elements", StringComparison.OrdinalIgnoreCase) && args?["exampleTagId"] != null) return "from_example";
        // operate_element takes its arguments from "data" when it is there, whatever stands beside
        // it. Read the action where the tool reads it, or a call could show one and do another.
        var holder = tool.Equals("operate_element", StringComparison.OrdinalIgnoreCase) ? args?["data"] as JObject ?? args : args;
        var action = holder?["action"]?.Type == JTokenType.String ? holder["action"]!.Value<string>() : null;
        if (string.IsNullOrWhiteSpace(action)) return DefaultActions.TryGetValue(tool, out var d) ? d : "";
        return action!.Trim().ToLowerInvariant();
    }

    /// <summary>True when the tool honours dryRun for this action.</summary>
    public static bool CanPreview(string tool, string action) =>
        Honours.TryGetValue(tool, out var actions) && (actions.ContainsKey(action) || actions.ContainsKey(AnyAction));

    /// <summary>
    /// Decides the mode of a call. <paramref name="readOnlyTool"/> comes from the registered
    /// tool's declared safety, never from its name alone.
    /// </summary>
    public static PreviewDecision Resolve(string tool, JObject? args, bool readOnlyTool)
    {
        if (readOnlyTool) return new PreviewDecision(CallMode.Read, honoured: false);
        var action = ActionOf(tool, args);
        if (ReadActions.TryGetValue(tool, out var reads) && reads.Contains(action))
            return new PreviewDecision(CallMode.Read, honoured: false);

        var asked = DryRunFlag(args?["dryRun"], out var invalid);
        if (invalid)
            return new PreviewDecision(CallMode.Preview, false, "dryRun must be true or false; nothing was run");

        if (Honours.TryGetValue(tool, out var actions) &&
            (actions.TryGetValue(action, out var preview) || actions.TryGetValue(AnyAction, out preview)))
        {
            var mode = (asked ?? preview) ? CallMode.Preview : CallMode.Apply;
            return new PreviewDecision(mode, honoured: true);
        }

        if (asked == true)
        {
            var what = action.Length > 0 ? $"{tool} {action}" : tool;
            return new PreviewDecision(CallMode.Preview, false,
                $"{what} cannot preview its changes, so nothing was run. Leave dryRun out to apply it, after showing the user what it will change.");
        }
        return new PreviewDecision(CallMode.Apply, honoured: false);
    }

    /// <summary>
    /// Writes the decided mode into the arguments when the tool honours dryRun, so the tool sees
    /// exactly what was decided. Returns the decision; a call with an Error must not run.
    /// </summary>
    public static PreviewDecision Normalize(string tool, JObject args, bool readOnlyTool)
    {
        var decision = Resolve(tool, args, readOnlyTool);
        if (decision.Error == null && decision.Honoured) args["dryRun"] = decision.Mode == CallMode.Preview;
        return decision;
    }

    /// <summary>
    /// A copy of the arguments for a stated mode, used by graph runs: a node's recorded dryRun
    /// never decides whether a graph applies. Error when the node cannot preview.
    /// </summary>
    public static JObject ForMode(string tool, JObject args, bool readOnlyTool, CallMode mode, out string? error)
    {
        error = null;
        var copy = (JObject)args.DeepClone();
        copy.Remove("dryRun");
        if (mode == CallMode.Preview) copy["dryRun"] = true;
        var decision = Normalize(tool, copy, readOnlyTool);
        if (decision.Error != null) error = decision.Error;
        else if (mode == CallMode.Apply && decision.Mode == CallMode.Preview) copy["dryRun"] = false;
        return copy;
    }

    private static bool? DryRunFlag(JToken? token, out bool invalid)
    {
        invalid = false;
        if (token == null || token.Type == JTokenType.Null) return null;
        switch (token.Type)
        {
            case JTokenType.Boolean: return token.Value<bool>();
            case JTokenType.String:
                var s = token.Value<string>()!.Trim();
                if (s.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
                if (s.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
                break;
            case JTokenType.Integer:
                var n = token.Value<long>();
                if (n == 0 || n == 1) return n == 1;
                break;
        }
        invalid = true;
        return null;
    }

    private static Dictionary<string, bool> Any(bool preview) =>
        new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { [AnyAction] = preview };

    private static Dictionary<string, bool> Actions(params (string action, bool preview)[] list)
    {
        var d = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var (action, preview) in list) d[action] = preview;
        return d;
    }

    private static HashSet<string> Set(params string[] items) => new HashSet<string>(items, StringComparer.OrdinalIgnoreCase);
}
