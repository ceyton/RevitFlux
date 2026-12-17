using System.ComponentModel;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace RevitFlux.Server.Tools;

/// <summary>
/// Only the core tools are listed to the client. The rest are found with find_tools and run
/// with run_tool, so a session does not pay for schemas it never uses.
/// </summary>
[McpServerToolType]
public static class ToolCatalog
{
    public static readonly HashSet<string> Core = new(StringComparer.Ordinal)
    {
        "find_tools", "run_tool",
        // read
        "get_project_info", "get_current_view_info", "get_current_view_elements", "get_selected_elements",
        "get_element_parameters", "get_geometry", "ai_element_filter", "filter_by_parameter_value",
        "get_linked_elements", "get_linked_file_instances", "get_elements_in_spatial_volume",
        "get_available_family_types", "measure_between_elements", "export_elements_data", "get_warnings",
        // write
        "set_element_parameters", "modify_element", "operate_element", "delete_element", "override_graphics",
        "create_detail_items", "place_instances", "create_dimensions",
        "send_code_to_revit"
    };

    [McpServerTool(Name = "find_tools", ReadOnly = true), Description("Find more Revit tools (sheets, schedules, rooms, links, materials, families, Excel, worksets, clash, walls, new families, hidden elements...). Returns signatures to use with run_tool. Empty query lists all names.")]
    public static string FindTools(
        RequestContext<CallToolRequestParams> context,
        [Description("Keywords, e.g. 'sheet viewport'")] string query = "")
    {
        var hidden = Hidden(context).ToList();
        var words = query.ToLowerInvariant().Split(new[] { ' ', ',', '_' }, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            var names = string.Join(", ", hidden.Select(t => t.ProtocolTool.Name).OrderBy(n => n, StringComparer.Ordinal));
            var saved = SavedGraphs.All();
            return saved.Count == 0 ? names
                : names + "\nsaved graphs (graph action=preview, then apply): " + string.Join(", ", saved.Take(40).Select(g => g.Name)) + (saved.Count > 40 ? $" and {saved.Count - 40} more" : "");
        }

        var hits = hidden
            .Select(t => (tool: t, score: Score(t.ProtocolTool, words)))
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score).ThenBy(x => x.tool.ProtocolTool.Name, StringComparer.Ordinal)
            .Take(5).ToList();
        // Saved graphs are workflows someone already built: offered next to the tools.
        var graphs = SavedGraphs.Search(words);
        if (hits.Count == 0 && graphs.Count == 0) return "No match. Try other keywords, or an empty query for all names.";

        var sb = new StringBuilder(hits.Count > 0 ? "! = required\n" : "");
        foreach (var hit in hits) sb.Append(Signature(hit.tool.ProtocolTool)).Append('\n');
        sb.Append(SavedGraphs.Lines(graphs));
        return sb.ToString();
    }

    [McpServerTool(Name = "run_tool", Destructive = true), Description("Run a tool returned by find_tools.")]
    public static async Task<CallToolResult> RunTool(
        RequestContext<CallToolRequestParams> context,
        [Description("Tool name")] string name,
        [Description("Arguments object for that tool; waitSeconds (any tool) returns a job id if not done by then; idempotencyKey (any write) runs it once, a resend returns the first outcome; ifRevision (any write) runs it only if the model is still at that revision (modelChanges.revision)")] JsonElement? arguments = null,
        CancellationToken ct = default)
    {
        // send_code_to_revit must be called directly, so a client rule on it cannot be bypassed
        // through run_tool. Other listed tools are simply forwarded.
        if (name == "send_code_to_revit") return Error("Call send_code_to_revit directly.");
        if (name == "run_tool" || name == "find_tools") return Error($"Call {name} directly.");
        var tool = (context.Server.ServerOptions.ToolCollection ?? Enumerable.Empty<McpServerTool>())
            .FirstOrDefault(t => t.ProtocolTool.Name == name);
        if (tool == null) return Error($"Unknown tool '{name}'. Use find_tools.");

        var args = new Dictionary<string, JsonElement>();
        if (arguments is { ValueKind: JsonValueKind.Object } obj)
        {
            foreach (var p in obj.EnumerateObject()) args[p.Name] = p.Value;
        }
        else if (arguments is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) })
        {
            return Error("arguments must be a JSON object.");
        }

        // waitSeconds works for every tool: it goes with the call instead of through the wrapper.
        double? wait = null;
        if (args.TryGetValue("waitSeconds", out var w))
        {
            if (w.ValueKind != JsonValueKind.Number || w.GetDouble() <= 0) return Error("waitSeconds must be a positive number.");
            wait = w.GetDouble();
            args.Remove("waitSeconds");
        }
        string? key = null;
        if (args.TryGetValue("idempotencyKey", out var k))
        {
            if (k.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(k.GetString()) || k.GetString()!.Length > 100)
                return Error("idempotencyKey must be a non-empty string of at most 100 characters.");
            key = k.GetString();
            args.Remove("idempotencyKey");
        }
        long? ifRevision = null;
        if (args.TryGetValue("ifRevision", out var rv))
        {
            if (rv.ValueKind != JsonValueKind.Number || !rv.TryGetInt64(out var n) || n < 0)
                return Error("ifRevision must be a model revision: a whole number from modelChanges.revision, project_brief or document state.");
            ifRevision = n;
            args.Remove("ifRevision");
        }

        // Invoking the tool directly skips the call filter, so check here too.
        if (ArgumentCheck.Problems(tool.ProtocolTool, args) is { } problems) return Error(problems);

        context.Params = new CallToolRequestParams { Name = name, Arguments = args };
        Connection.RevitConnectionManager.RequestedWait.Value = wait;
        Connection.RevitConnectionManager.RequestedKey.Value = key;
        Connection.RevitConnectionManager.RequestedRevision.Value = ifRevision;
        try
        {
            return await tool.InvokeAsync(context, ct);
        }
        finally
        {
            Connection.RevitConnectionManager.RequestedWait.Value = null;
            Connection.RevitConnectionManager.RequestedKey.Value = null;
            Connection.RevitConnectionManager.RequestedRevision.Value = null;
        }
    }

    private static IEnumerable<McpServerTool> Hidden(RequestContext<CallToolRequestParams> context) =>
        (context.Server.ServerOptions.ToolCollection ?? Enumerable.Empty<McpServerTool>())
        .Where(t => !Core.Contains(t.ProtocolTool.Name));

    private static int Score(Tool tool, string[] words)
    {
        var name = tool.Name.ToLowerInvariant();
        var text = (tool.Description ?? "").ToLowerInvariant();
        var score = 0;
        foreach (var w in words)
        {
            var stem = w.Length > 3 && w.EndsWith('s') ? w[..^1] : w;
            if (name.Contains(stem)) score += 3;
            else if (text.Contains(stem)) score += 1;
        }
        return score;
    }

    public static string Signature(Tool tool)
    {
        var required = ArgumentCheck.Required(tool.InputSchema);
        var sb = new StringBuilder(tool.Name).Append(": ").Append(tool.Description);
        if (!tool.InputSchema.TryGetProperty("properties", out var props)) return sb.ToString();
        foreach (var p in props.EnumerateObject())
        {
            sb.Append("\n  ").Append(p.Name).Append(required.Contains(p.Name) ? "!" : "");
            if (p.Value.ValueKind != JsonValueKind.Object) continue;
            if (p.Value.TryGetProperty("type", out var type)) sb.Append(' ').Append(TypeName(type, p.Value));
            if (p.Value.TryGetProperty("description", out var d)) sb.Append(" - ").Append(d.GetString());
        }
        return sb.ToString();
    }

    private static string TypeName(JsonElement type, JsonElement schema)
    {
        var name = type.ValueKind == JsonValueKind.Array
            ? type.EnumerateArray().Select(x => x.GetString()).FirstOrDefault(x => x != "null") ?? "any"
            : type.GetString() ?? "any";
        if (name != "array") return name;
        return schema.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object
               && items.TryGetProperty("type", out var t)
            ? TypeName(t, items) + "[]"
            : "array";
    }

    internal static CallToolResult Error(string message) => new()
    {
        IsError = true,
        Content = new List<ContentBlock> { new TextContentBlock { Text = message } }
    };
}
