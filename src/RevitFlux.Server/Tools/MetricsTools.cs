using System.ComponentModel;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using RevitFlux.Server.Metrics;

namespace RevitFlux.Server.Tools;

[McpServerToolType]
public static class MetricsTools
{
    [McpServerTool(Name = "metrics", ReadOnly = true), Description("How fast RevitFlux has been on this computer: p50/p95/max ms per tool, failures and reply size, from local anonymized timings (no Revit needed). src revit = Revit thread (phases queue/start/run/end + the tool's own), server = end to end without the model provider.")]
    public static string Metrics(
        [Description("Days back, 1-14. Default 7")] int? days = null,
        [Description("Only this tool")] string? tool = null,
        [Description("Also each phase. Default false")] bool? phases = null,
        [Description("Rows to list. Default 30")] int? take = null)
    {
        var span = Math.Max(1, Math.Min(MetricsLog.KeepDays, days ?? 7));
        var records = MetricsLog.Read(null, span, out var skipped);
        var rows = MetricsSummary.Summarize(records, phases == true, tool == null ? null : MetricsLog.SafeTool(tool));
        var limit = Math.Max(1, Math.Min(200, take ?? 30));
        var o = new JObject
        {
            ["days"] = span,
            ["calls"] = records.Count,
            ["collecting"] = MetricsLog.Enabled,
            ["rows"] = new JArray(rows.Take(limit).Select(r =>
            {
                var row = new JObject { ["src"] = r.Source, ["tool"] = r.Tool, ["phase"] = r.Phase, ["n"] = r.Count, ["p50"] = r.P50, ["p95"] = r.P95, ["max"] = r.Max };
                if (r.Failures > 0) row["failed"] = r.Failures;
                if (r.BytesP95 != null) row["bytesP95"] = r.BytesP95;
                return row;
            }))
        };
        if (rows.Count > limit) o["omitted"] = rows.Count - limit;
        if (skipped > 0) o["unreadable"] = skipped;
        if (records.Count == 0) o["note"] = MetricsLog.Enabled ? "No calls measured yet." : "Collection is off (REVITFLUX_METRICS=0 or settings CollectMetrics false).";
        return o.ToLean();
    }
}
