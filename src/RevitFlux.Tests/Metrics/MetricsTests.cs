using Newtonsoft.Json.Linq;
using RevitFlux.Core.Metrics;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Threading;
using RevitFlux.Core.Tools;
using Xunit;

namespace RevitFlux.Tests.Metrics;

public class MetricsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rf-metrics-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    private sealed class Tool : ICortexTool
    {
        private readonly Func<CortexResult<object>> _run;
        public Tool(string name, Func<CortexResult<object>> run) { Name = name; _run = run; }
        public string Name { get; }
        public string Category => "Test";
        public bool RequiresDocument => false;
        public bool IsDynamic => false;
        public string Description => "";
        public CortexResult<object> Execute(JObject input, CortexSession session) => _run();
    }

    [Fact]
    public void Records_AreAnonymized_AndReadBack()
    {
        MetricsLog.Record(new CallMetric { Source = "server", Tool = "rename_views", Action = MetricsLog.SafeAction("Level 3 - Dr. Smith's office"), Ok = true, Ms = 12, Bytes = 300 }, _dir);
        MetricsLog.Record(new CallMetric { Source = "server", Tool = "C:\\Users\\someone\\x.rvt", Action = MetricsLog.SafeAction("plan"), Ok = false, Code = "Timeout", Ms = 40 }, _dir);
        File.AppendAllText(Directory.GetFiles(_dir).Single(), "not json\n");
        var read = MetricsLog.Read(_dir, 1, out var skipped);
        Assert.Equal(2, read.Count);
        Assert.Equal(1, skipped);
        Assert.Null(read[0].Action);                  // free text is never kept
        Assert.Equal("other", read[1].Tool);           // nor a path pretending to be a tool
        Assert.Equal("plan", read[1].Action);
        var text = File.ReadAllText(Directory.GetFiles(_dir).Single());
        Assert.DoesNotContain("Smith", text);
        Assert.DoesNotContain("Users", text);
    }

    [Fact]
    public void Prune_KeepsTwoWeeks()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "revit-2026-11-01.jsonl"), "");
        File.WriteAllText(Path.Combine(_dir, "revit-2026-12-10.jsonl"), "");
        Assert.Equal(1, MetricsLog.Prune(_dir, new DateTime(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Summary_GivesNearestRankPercentiles_PerSourceToolAndPhase()
    {
        var calls = Enumerable.Range(1, 100).Select(i => new CallMetric
        {
            Source = "revit", Tool = "tag_elements", Ok = i != 50, Ms = i,
            Phases = new Dictionary<string, long> { ["queue"] = i % 10, ["run"] = i - i % 10 }
        }).ToList();
        calls.Add(new CallMetric { Source = "server", Tool = "tag_elements", Ok = true, Ms = 130, Bytes = 2048 });
        var rows = MetricsSummary.Summarize(calls, phases: true);
        var total = rows.Single(r => r.Source == "revit" && r.Phase == "total");
        Assert.Equal((100, 1, 50L, 95L, 100L), (total.Count, total.Failures, total.P50, total.P95, total.Max));
        Assert.Contains(rows, r => r.Phase == "queue" && r.P95 == 9);
        Assert.Equal(2048, rows.Single(r => r.Source == "server").BytesP95);
        Assert.Equal(0, MetricsSummary.Percentile(new List<long>(), 95));
    }

    [Fact]
    public void Queue_MeasuresEachCall_WithItsPhases()
    {
        var measured = new List<CallMetric>();
        var q = new ToolRequestQueue { Measured = m => measured.Add(m), IsWrite = _ => false };
        var session = new CortexSession(new SessionStore());
        q.Enqueue(new Tool("model_index", () =>
        {
            using (Phase.Time("index")) Thread.Sleep(5);
            return CortexResult<object>.Ok("done");
        }), new JObject { ["action"] = "brief" }, session);
        q.Drain();
        var m = Assert.Single(measured);
        Assert.Equal(("revit", "model_index", "brief", "read", true), (m.Source, m.Tool, m.Action, m.Mode, m.Ok));
        Assert.True(m.Phases!["index"] >= 4);
        Assert.True(m.Phases.ContainsKey("queue") && m.Phases.ContainsKey("run") && m.Phases.ContainsKey("start") && m.Phases.ContainsKey("end"));
        Assert.True(m.Ms >= m.Phases["index"]);
    }

    [Fact]
    public void Drain_HandsTheThreadBack_AfterItsSlice_AndAFullQueueRefusesAtOnce()
    {
        var q = new ToolRequestQueue { SliceMs = 0 };
        var session = new CortexSession(new SessionStore());
        var runs = 0;
        var requests = Enumerable.Range(0, 3).Select(_ => q.Enqueue(new Tool("t", () => { runs++; return CortexResult<object>.Ok(1); }), new JObject(), session)).ToList();
        Assert.True(q.Drain());        // one call, then Revit gets its thread back
        Assert.Equal(1, runs);
        Assert.True(q.Drain());
        Assert.False(q.Drain());
        Assert.Equal(3, runs);
        Assert.All(requests, r => Assert.True(r.Wait(0)));

        var full = new ToolRequestQueue();
        for (var i = 0; i < ToolRequestQueue.MaxQueued; i++) full.Enqueue(new Tool("t", () => CortexResult<object>.Ok(1)), new JObject(), session);
        var refused = full.Enqueue(new Tool("late", () => throw new InvalidOperationException("must not run")), new JObject(), session);
        Assert.True(refused.Wait(0));
        Assert.False(refused.Result!.Success);
        Assert.Contains("did NOT run", refused.Result.Error!.Message);
        Assert.Equal(1, full.Refused);
        full.Drain();
        Assert.Equal(1, full.Refused);
    }
}
