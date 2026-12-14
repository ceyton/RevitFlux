using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using RevitFlux.Server.Connection;

namespace RevitFlux.Server.Tools;

/// <summary>
/// batch_execute runs each call's wrapper here, so arguments are checked and translated as
/// for a direct call, but records the Revit request instead of sending it. The add-in then
/// runs all of them in one pass and one undo step.
/// </summary>
[McpServerToolType]
public static class BatchTools
{
    private static readonly HashSet<string> NotBatchable = new(StringComparer.Ordinal)
    {
        "batch_execute", "run_tool", "find_tools", "send_code_to_revit", "get_job_result", "log_issue"
    };

    [McpServerTool(Name = "batch_execute", Destructive = true), Description("Run several tool calls in one Revit pass and one undo step; stops at the first failure. atomic=true rolls all back on a failure. Each call is checked before any runs. Not for scripts or saves.")]
    public static async Task<CallToolResult> BatchExecute(
        RequestContext<CallToolRequestParams> context,
        RevitConnectionManager revit,
        [Description("Calls in order: [{tool, arguments}], at most 50")] JsonElement calls,
        [Description("Roll everything back if a call fails. Default false: keep the calls that succeeded")] bool atomic = false,
        CancellationToken ct = default)
    {
        if (calls.ValueKind != JsonValueKind.Array) return ToolCatalog.Error("calls must be an array of {tool, arguments}.");
        var items = calls.EnumerateArray().ToList();
        if (items.Count == 0 || items.Count > 50) return ToolCatalog.Error("calls needs 1 to 50 entries.");

        var tools = context.Server.ServerOptions.ToolCollection ?? Enumerable.Empty<McpServerTool>();
        var requests = new JArray();
        var original = context.Params;
        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var name = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("tool", out var n) && n.ValueKind == JsonValueKind.String
                    ? n.GetString()! : "";
                if (name.Length == 0) return ToolCatalog.Error($"Call {i + 1}: needs tool. Nothing was run.");
                if (NotBatchable.Contains(name)) return ToolCatalog.Error($"Call {i + 1}: {name} cannot run inside a batch. Nothing was run.");
                var tool = tools.FirstOrDefault(t => t.ProtocolTool.Name == name);
                if (tool == null) return ToolCatalog.Error($"Call {i + 1}: unknown tool '{name}'. Nothing was run.");

                var args = new Dictionary<string, JsonElement>();
                if (item.TryGetProperty("arguments", out var a))
                {
                    if (a.ValueKind != JsonValueKind.Object) return ToolCatalog.Error($"Call {i + 1}: arguments must be an object. Nothing was run.");
                    foreach (var p in a.EnumerateObject()) if (p.Name != "waitSeconds") args[p.Name] = p.Value;
                }
                if (ArgumentCheck.Problems(tool.ProtocolTool, args) is { } problems)
                    return ToolCatalog.Error($"Call {i + 1} ({name}): {problems}");

                var collected = new List<JObject>();
                RevitConnectionManager.Collect.Value = collected;
                CallToolResult wrapperResult;
                try
                {
                    context.Params = new CallToolRequestParams { Name = name, Arguments = args };
                    wrapperResult = await tool.InvokeAsync(context, ct);
                }
                finally
                {
                    RevitConnectionManager.Collect.Value = null;
                }
                // A wrapper that answers without Revit, or needs Revit's reply to build its
                // next request, cannot be replayed later.
                if (collected.Count != 1)
                    return ToolCatalog.Error(collected.Count == 0
                        ? $"Call {i + 1} ({name}): {FirstText(wrapperResult) ?? "it does not run in Revit"}. Nothing was run."
                        : $"Call {i + 1} ({name}) cannot run inside a batch. Nothing was run.");
                requests.Add(collected[0]);
            }
        }
        finally
        {
            context.Params = original;
        }

        var result = await revit.ExecuteAsync("batch_execute", new JObject { ["calls"] = requests, ["atomic"] = atomic }, 600, ct);
        return new CallToolResult { Content = [new TextContentBlock { Text = result.ToLean() }] };
    }

    private static string? FirstText(CallToolResult result) =>
        result.Content?.OfType<TextContentBlock>().FirstOrDefault()?.Text is { Length: > 0 } t
            ? (t.Length > 300 ? t[..300] : t) : null;
}
