using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

// Also compiled into the server (which does not reference Core), under its own namespace.
#if REVITFLUX_SERVER
namespace RevitFlux.Server.Metrics;
#else
namespace RevitFlux.Core.Metrics;
#endif

/// <summary>
/// One call, measured. Anonymized: tool and action names, counts and times only; never
/// arguments, element ids, names, paths or model titles.
/// </summary>
public sealed class CallMetric
{
    /// <summary>Where it was measured: "revit" (the Revit thread) or "server" (the MCP server,
    /// end to end without the model provider).</summary>
    [JsonProperty("src")] public string Source { get; set; } = "";
    /// <summary>UTC, to the minute.</summary>
    [JsonProperty("at")] public string At { get; set; } = "";
    [JsonProperty("tool")] public string Tool { get; set; } = "";
    [JsonProperty("action", NullValueHandling = NullValueHandling.Ignore)] public string? Action { get; set; }
    /// <summary>read | preview | apply.</summary>
    [JsonProperty("mode", NullValueHandling = NullValueHandling.Ignore)] public string? Mode { get; set; }
    [JsonProperty("ok")] public bool Ok { get; set; }
    [JsonProperty("code", NullValueHandling = NullValueHandling.Ignore)] public string? Code { get; set; }
    /// <summary>Total milliseconds where it was measured.</summary>
    [JsonProperty("ms")] public long Ms { get; set; }
    /// <summary>Named parts of <see cref="Ms"/> (queue, start, run, end, index, preview, verify ...).</summary>
    [JsonProperty("phases", NullValueHandling = NullValueHandling.Ignore)] public Dictionary<string, long>? Phases { get; set; }
    /// <summary>Reply size in UTF-8 bytes (server).</summary>
    [JsonProperty("bytes", NullValueHandling = NullValueHandling.Ignore)] public long? Bytes { get; set; }
    /// <summary>Managed memory change during the call, KiB (Revit thread; other threads add noise).</summary>
    [JsonProperty("memKb", NullValueHandling = NullValueHandling.Ignore)] public long? MemoryKb { get; set; }
    /// <summary>Elements the call added + modified + deleted, when the plugin saw changes.</summary>
    [JsonProperty("changed", NullValueHandling = NullValueHandling.Ignore)] public int? Changed { get; set; }
}

/// <summary>
/// Local, anonymized timings: ~/.revitflux/metrics/&lt;src&gt;-&lt;yyyy-MM-dd&gt;.jsonl, kept 14 days.
/// Never sent anywhere. Off with REVITFLUX_METRICS=0 or settings "CollectMetrics": false.
/// </summary>
public static class MetricsLog
{
    public const int KeepDays = 14;
    private static readonly object Gate = new object();
    private static bool _pruned;
    private static bool? _enabled;
    private static readonly Regex Identifier = new Regex("^[a-z][a-z0-9_]{0,39}$", RegexOptions.CultureInvariant);

    /// <summary>~/.revitflux/metrics; REVITFLUX_HOME moves it (tests). This file is also compiled
    /// into the server, so it reads the setting itself instead of through CortexSettings.</summary>
    public static string Folder
    {
        get
        {
            var home = Environment.GetEnvironmentVariable("REVITFLUX_HOME");
            return Path.Combine(!string.IsNullOrWhiteSpace(home) ? home! : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".revitflux"), "metrics");
        }
    }

    /// <summary>Read once per process; tests may set it.</summary>
    public static bool Enabled
    {
        get
        {
            if (_enabled is bool b) return b;
            var env = Environment.GetEnvironmentVariable("REVITFLUX_METRICS");
            if (env == "0" || string.Equals(env, "false", StringComparison.OrdinalIgnoreCase)) return (_enabled = false).Value;
            try
            {
                var file = Path.Combine(Path.GetDirectoryName(Folder)!, "settings.json");
                var setting = File.Exists(file) ? JObject.Parse(File.ReadAllText(file))["CollectMetrics"] : null;
                var on = setting?.Type != JTokenType.Boolean || setting.Value<bool>();
                return (_enabled = on).Value;
            }
            catch { return (_enabled = true).Value; }
        }
        set => _enabled = value;
    }

    /// <summary>An action name only when it looks like one (lower-case identifier); free text is never kept.</summary>
    public static string? SafeAction(JToken? action) =>
        SafeAction(action?.Type == JTokenType.String ? action.ToString() : null);

    public static string? SafeAction(string? action)
    {
        var text = action?.Trim().ToLowerInvariant();
        return text != null && Identifier.IsMatch(text) ? text : null;
    }

    public static string SafeTool(string? tool)
    {
        var text = (tool ?? "").Trim().ToLowerInvariant();
        return Identifier.IsMatch(text) ? text : "other";
    }

    /// <summary>Appends one record. Never throws: measuring must not break a call.</summary>
    public static void Record(CallMetric metric, string? folder = null)
    {
        if (!Enabled) return;
        try
        {
            folder ??= Folder;
            metric.Tool = SafeTool(metric.Tool);
            if (string.IsNullOrEmpty(metric.At)) metric.At = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mmZ", CultureInfo.InvariantCulture);
            var line = JsonConvert.SerializeObject(metric, Formatting.None) + "\n";
            var file = Path.Combine(folder, $"{SafeTool(metric.Source)}-{DateTime.UtcNow:yyyy-MM-dd}.jsonl");
            lock (Gate)
            {
                Directory.CreateDirectory(folder);
                if (!_pruned) { _pruned = true; Prune(folder, DateTime.UtcNow); }
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        using var stream = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                        var bytes = System.Text.Encoding.UTF8.GetBytes(line);
                        stream.Write(bytes, 0, bytes.Length);
                        return;
                    }
                    catch (IOException) { System.Threading.Thread.Sleep(5); }
                }
            }
        }
        catch { /* never break the call */ }
    }

    /// <summary>Deletes metric files older than <see cref="KeepDays"/>.</summary>
    public static int Prune(string folder, DateTime nowUtc)
    {
        var removed = 0;
        if (!Directory.Exists(folder)) return 0;
        foreach (var file in Directory.GetFiles(folder, "*.jsonl"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.Length < 10) continue;
            if (!DateTime.TryParseExact(name.Substring(name.Length - 10), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var day)) continue;
            if (day < nowUtc.Date.AddDays(-KeepDays))
            {
                try { File.Delete(file); removed++; } catch { }
            }
        }
        return removed;
    }

    /// <summary>Records of the last <paramref name="days"/> days; unreadable lines are skipped and counted.</summary>
    public static List<CallMetric> Read(string? folder, int days, out int skipped)
    {
        folder ??= Folder;
        skipped = 0;
        var list = new List<CallMetric>();
        if (!Directory.Exists(folder)) return list;
        var from = DateTime.UtcNow.Date.AddDays(-Math.Max(0, days - 1));
        foreach (var file in Directory.GetFiles(folder, "*.jsonl").OrderBy(f => f, StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.Length >= 10 && DateTime.TryParseExact(name.Substring(name.Length - 10), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var day) && day < from) continue;
            string[] lines;
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                lines = reader.ReadToEnd().Split('\n');
            }
            catch (IOException) { continue; }
            foreach (var line in lines)
            {
                if (line.Trim().Length == 0) continue;
                try { if (JsonConvert.DeserializeObject<CallMetric>(line) is { } m) list.Add(m); else skipped++; }
                catch (JsonException) { skipped++; }
            }
        }
        return list;
    }
}

/// <summary>Percentiles of measured calls, grouped by where, tool and phase.</summary>
public static class MetricsSummary
{
    public sealed class Row
    {
        public string Source = "", Tool = "", Phase = "";
        public int Count, Failures;
        public long P50, P95, Max;
        public long? BytesP95;
    }

    /// <summary>Nearest-rank percentile of sorted values (p in 0..100).</summary>
    public static long Percentile(IReadOnlyList<long> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        var rank = (int)Math.Ceiling(p / 100.0 * sorted.Count);
        return sorted[Math.Min(sorted.Count, Math.Max(1, rank)) - 1];
    }

    /// <summary>One row per source + tool for the total, plus one per phase when <paramref name="phases"/>.</summary>
    public static List<Row> Summarize(IEnumerable<CallMetric> metrics, bool phases, string? tool = null)
    {
        var rows = new List<Row>();
        foreach (var g in metrics.Where(m => tool == null || m.Tool == tool).GroupBy(m => (m.Source, m.Tool)))
        {
            var list = g.ToList();
            rows.Add(Make(g.Key.Source, g.Key.Tool, "total", list.Select(m => m.Ms), list.Count(m => !m.Ok),
                list.Where(m => m.Bytes != null).Select(m => m.Bytes!.Value)));
            if (!phases) continue;
            foreach (var phase in list.Where(m => m.Phases != null).SelectMany(m => m.Phases!.Keys).Distinct().OrderBy(k => k, StringComparer.Ordinal))
                rows.Add(Make(g.Key.Source, g.Key.Tool, phase, list.Where(m => m.Phases != null && m.Phases.ContainsKey(phase)).Select(m => m.Phases![phase]), 0, Enumerable.Empty<long>()));
        }
        return rows.OrderBy(r => r.Source, StringComparer.Ordinal).ThenByDescending(r => r.Phase == "total" ? r.Count : 0)
            .ThenBy(r => r.Tool, StringComparer.Ordinal).ThenBy(r => r.Phase == "total" ? "" : r.Phase, StringComparer.Ordinal).ToList();
    }

    private static Row Make(string source, string tool, string phase, IEnumerable<long> values, int failures, IEnumerable<long> bytes)
    {
        var sorted = values.OrderBy(v => v).ToList();
        var b = bytes.OrderBy(v => v).ToList();
        return new Row
        {
            Source = source, Tool = tool, Phase = phase, Count = sorted.Count, Failures = failures,
            P50 = Percentile(sorted, 50), P95 = Percentile(sorted, 95), Max = sorted.Count == 0 ? 0 : sorted[sorted.Count - 1],
            BytesP95 = b.Count == 0 ? (long?)null : Percentile(b, 95)
        };
    }
}
