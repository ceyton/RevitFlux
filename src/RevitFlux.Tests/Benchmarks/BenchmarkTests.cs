using System.Diagnostics;
using System.Windows.Threading;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;
using RevitFlux.Core.Index;
using RevitFlux.Core.Memory;
using RevitFlux.Core.Packages;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Threading;
using RevitFlux.Core.Tools;
using RevitFlux.Plugin.Graphs;
using RevitFlux.Tests.Graphs;
using RevitFlux.Tests.Index;
using RevitFlux.Tests.Packages;
using Xunit;
using Xunit.Abstractions;

namespace RevitFlux.Tests.Benchmarks;

/// <summary>A timing benchmark: skipped unless REVITFLUX_BENCH=1, so CI stays deterministic.
/// Results go to the test output and, with REVITFLUX_BENCH_OUT, to a JSON-lines file.</summary>
public sealed class BenchFactAttribute : FactAttribute
{
    public BenchFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("REVITFLUX_BENCH") != "1") Skip = "Benchmark: set REVITFLUX_BENCH=1 to run.";
    }
}

/// <summary>
/// The engineering targets of the production brief, measured on synthetic fixtures (no Revit):
/// cold = the first run in the process, warm = p50/p95 of the next runs. Targets are
/// hypotheses; a miss is reported, never hidden by doing less work.
/// </summary>
public class BenchmarkTests
{
    private readonly ITestOutputHelper _out;
    public BenchmarkTests(ITestOutputHelper output) => _out = output;

    private static double P(List<double> sorted, double p) => sorted[Math.Min(sorted.Count, Math.Max(1, (int)Math.Ceiling(p / 100 * sorted.Count))) - 1];

    /// <summary>Times <paramref name="run"/> once cold and <paramref name="warm"/> times warm; reports and returns warm p95.</summary>
    private double Measure(string scenario, string target, double limitMs, Action run, int warm = 30, JObject? extra = null)
    {
        var clock = Stopwatch.StartNew();
        run();
        var cold = clock.Elapsed.TotalMilliseconds;
        var times = new List<double>();
        for (var i = 0; i < warm; i++)
        {
            clock.Restart();
            run();
            times.Add(clock.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        var p50 = P(times, 50);
        var p95 = P(times, 95);
        Report(scenario, target, cold, p50, p95, p95 <= limitMs, extra);
        return p95;
    }

    private void Report(string scenario, string target, double cold, double p50, double p95, bool met, JObject? extra)
    {
        var line = new JObject
        {
            ["scenario"] = scenario, ["target"] = target, ["coldMs"] = Math.Round(cold, 1), ["p50Ms"] = Math.Round(p50, 2), ["p95Ms"] = Math.Round(p95, 2),
            ["met"] = met, ["at"] = DateTime.UtcNow.ToString("o"), ["machine"] = Environment.MachineName.Length > 0 ? $"{Environment.ProcessorCount} logical CPUs, {Environment.OSVersion.VersionString}" : null
        };
        if (extra != null) foreach (var p in extra) line[p.Key] = p.Value;
        _out.WriteLine(line.ToString(Newtonsoft.Json.Formatting.None));
        var file = Environment.GetEnvironmentVariable("REVITFLUX_BENCH_OUT");
        if (!string.IsNullOrEmpty(file)) File.AppendAllText(file, line.ToString(Newtonsoft.Json.Formatting.None) + Environment.NewLine);
    }

    // ---- 1. Warm project brief from a 200,000-element index

    [BenchFact]
    public void Brief_200kIndex_P95Under250ms_Under4KiB()
    {
        var index = ModelIndexTests.Synthetic200k(out var buildMs);
        var elements = index.Nodes.Count(n => n.Kind != "Category");
        var doors = Enumerable.Range(0, 2000).Select(i => 400_000L + i).ToList();
        var run = new VerifiedRun
        {
            Id = "door-tags-x", Task = "door-tags", Summary = "Door tags", At = DateTime.Now,
            Inputs = doors.ToDictionary(d => "uid-" + d, d => "fp"), Outputs = doors.ToDictionary(d => "uid-" + (d + 100_000), d => "tp")
        };
        var moved = doors.Take(12).Select(d => "uid-" + d).ToHashSet();
        var memory = new ProjectMemoryData { Schema = 2 };
        for (var i = 0; i < 300; i++) memory.Decisions.Add(new Decision { Id = i, Topic = "t" + i, Value = "v" + i, Status = DecisionStatus.Active, At = DateTime.Now });
        memory.Runs.Add(run);
        JObject? brief = null;
        var p95 = Measure("brief-200k", "warm p95 < 250 ms, < 4 KiB", 250, () =>
        {
            var changes = VerifiedRunLog.Compare(run, uid => moved.Contains(uid) ? "moved" : uid.StartsWith("uid-4") ? "fp" : "tp");
            brief = ProjectBrief.Build(new BriefInputs
            {
                Title = "Tower", Memory = memory, Runs = { changes }, IdOf = uid => index.IdOf(uid),
                Affected = { [run.Id] = ProjectBrief.DependentWork(index, changes, out _) },
                Index = new JObject { ["elements"] = elements, ["complete"] = true }
            });
        }, extra: new JObject { ["indexBuildMs"] = Math.Round(buildMs) });
        Assert.True(p95 < 250, $"p95 {p95:0.0} ms");
        Assert.True(ProjectBrief.Size(brief!) <= ProjectBrief.MaxBytes);
    }

    // ---- 2. Incremental background indexing in 25 ms slices

    private sealed class SlowReader : IIndexReader
    {
        private readonly int _count;
        public SlowReader(int count) => _count = count;
        public IEnumerable<long> AllIds() => Enumerable.Range(1, _count).Select(i => (long)i);
        public IndexNode? Read(long id)
        {
            // About 20 µs per element, like reading a few parameters through the API.
            var until = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 50_000;
            while (Stopwatch.GetTimestamp() < until) { }
            return new IndexNode { Id = id, UniqueId = "u" + id, Kind = "Wall", Category = "Walls" };
        }
    }

    [BenchFact]
    public void Indexing_YieldsEvery25ms_AndReportsOverruns()
    {
        var index = new ModelIndex();
        var reader = new SlowReader(50_000);
        var slices = new List<double>();
        var clock = Stopwatch.StartNew();
        SliceResult r;
        do
        {
            r = IndexRefresher.Run(index, reader, IndexRefresher.IdleSlice);
            slices.Add(r.ElapsedMs);
        } while (r.Remaining > 0 && slices.Count < 10_000);
        var total = clock.Elapsed.TotalMilliseconds;
        slices.Sort();
        var p95 = P(slices, 95);
        Report("index-slices", "slices ~25 ms (overrun > 50 ms)", slices[0], P(slices, 50), p95, index.Overruns == 0,
            new JObject { ["slices"] = slices.Count, ["elements"] = 50_000, ["totalMs"] = Math.Round(total), ["overruns"] = index.Overruns });
        Assert.Equal(0, r.Remaining);
        Assert.True(p95 < 50, $"slice p95 {p95:0.0} ms");
    }

    // ---- 3. Slider drag on a pure preview branch

    [BenchFact]
    public void SliderPreview_200Nodes_Under200ms_NoTransactions()
    {
        var g = LivePreviewTests.Walls(count: 200);
        var h = g.Node("h")!;
        var value = 3000.0;
        Proposal? last = null;
        var p95 = Measure("slider-preview", "latest preview < 200 ms, zero transactions", 200, () =>
        {
            h.Value = value += 10;
            last = LivePreview.Propose(g);
        });
        Assert.Equal(200, last!.Calls.Count);
        Assert.True(p95 < 200, $"p95 {p95:0.0} ms");
    }

    // ---- 4. Canvas editing on 200 nodes and ~400 wires

    internal static FluxGraph Big()
    {
        var g = new FluxGraph { Name = "Bench" };
        g.Add(new GraphNode { Id = "h", Kind = NodeKind.Number, Name = "height", Value = 3000, X = 0, Y = 0 });
        var xs = g.Add(new GraphNode { Id = "xs", Kind = NodeKind.Series, X = 0, Y = 200 });
        xs.EnsurePorts();
        var previous = "h";
        for (var i = 0; i < 99; i++)
        {
            var e = g.Add(new GraphNode { Id = "e" + i, Kind = NodeKind.Expression, Text = "a + b", X = 260 + (i % 10) * 260, Y = (i / 10) * 260 });
            e.EnsurePorts();
            g.Connect(previous, previous == "h" ? "value" : "result", e.Id, "a");
            g.Connect("h", "value", e.Id, "b");
            var t = g.Add(new GraphNode
            {
                Id = "w" + i, Kind = NodeKind.Tool, Tool = "create_line_based_element", X = 260 + (i % 10) * 260, Y = (i / 10) * 260 + 120,
                Args = JObject.Parse("{\"data\":[{\"category\":\"OST_Walls\",\"height\":3000,\"x\":0}]}"),
                Inputs =
                {
                    new GraphInput { Name = "height", Type = PortType.Number, Path = "data[0].height", Value = 3000 },
                    new GraphInput { Name = "x", Type = PortType.Number, Path = "data[0].x", Value = 0 }
                }
            });
            g.Connect(e.Id, "result", t.Id, "height");
            g.Connect("xs", "list", t.Id, "x");
            previous = e.Id;
        }
        g.Repair();
        return g;
    }

    private sealed class Actions : IGraphActions
    {
        public CallHistory History { get; } = new CallHistory();
        public GraphStore Store { get; } = new GraphStore(Path.Combine(Path.GetTempPath(), "rf-bench-" + Guid.NewGuid().ToString("N")));
        public IReadOnlyList<string> ToolNames() => new[] { "create_line_based_element" };
        public IReadOnlyList<string> ReadToolNames() => Array.Empty<string>();
        public JObject Apply(FluxGraph graph, string key, IReadOnlyCollection<string> muted, JArray? resolve) => new JObject();
        public void Keep(FluxGraph graph) { }
        public void Select(IReadOnlyList<long> ids, Action<string> done) => done("");
        public void Pick(PickMode mode, Action<PickResult> done) => done(new PickResult());
    }

    private static void Pump()
    {
        for (var i = 0; i < 2; i++) Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
    }

    [BenchFact]
    public void Canvas_200Nodes400Wires_InputUnder50ms_ZoomFrameUnder33ms()
    {
        Exception? failure = null;
        var results = new List<(string name, double cold, double p50, double p95, int wires)>();
        var thread = new Thread(() =>
        {
            try
            {
                var graph = Big();
                var window = new GraphCanvasWindow(new Actions(), false) { Left = -6000, Top = -6000, Width = 1440, Height = 860, ShowActivated = false };
                window.Show();
                var clock = Stopwatch.StartNew();
                window.Load(graph);
                Pump();
                var load = clock.Elapsed.TotalMilliseconds;
                var canvas = FindCanvas(window);
                canvas.FitAll();
                Pump();
                (double, double, double) Time(Action act, int n = 60)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    var t = new List<double>();
                    var first = 0.0;
                    for (var i = 0; i <= n; i++)
                    {
                        clock.Restart();
                        act();
                        Pump();
                        if (i == 0) first = clock.Elapsed.TotalMilliseconds; else t.Add(clock.Elapsed.TotalMilliseconds);
                    }
                    t.Sort();
                    return (first, P(t, 50), P(t, 95));
                }
                var k = 0;
                var select = Time(() => canvas.SelectOnly(new[] { "w" + (k++ % 99) }));
                var zoomIn = true;
                var zoom = Time(() => { canvas.ZoomBy(zoomIn ? 1.1 : 1 / 1.1); zoomIn = !zoomIn; });
                var wires = Time(canvas.RefreshWires);
                results.Add(("canvas-load", load, load, load, graph.Wires.Count));
                results.Add(("canvas-select", select.Item1, select.Item2, select.Item3, graph.Wires.Count));
                results.Add(("canvas-zoom-frame", zoom.Item1, zoom.Item2, zoom.Item3, graph.Wires.Count));
                results.Add(("canvas-redraw-all-wires", wires.Item1, wires.Item2, wires.Item3, graph.Wires.Count));
                window.CloseNow();
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) throw new Xunit.Sdk.XunitException(failure.ToString());
        var extra = new JObject { ["nodes"] = 200, ["wires"] = results[0].wires };
        foreach (var r in results)
        {
            var limit = r.name == "canvas-zoom-frame" ? 33 : r.name == "canvas-load" ? 2000 : 50;
            Report(r.name, r.name == "canvas-zoom-frame" ? "frame p95 < 33 ms" : r.name == "canvas-load" ? "open < 2 s (no target in the brief)"
                : r.name == "canvas-redraw-all-wires" ? "structure change (paste, delete, undo) p95 < 50 ms" : "input feedback p95 < 50 ms",
                r.cold, r.p50, r.p95, r.p95 <= limit, extra);
        }
        Assert.InRange(results[0].wires, 390, 400);
        // Selection and zoom are the inputs a user repeats; a full wire rebuild (paste, delete,
        // undo) is reported but not gated (see docs/benchmarks.md).
        Assert.True(results.Single(r => r.name == "canvas-select").p95 < 50, "selection feedback p95 over 50 ms");
        Assert.True(results.Single(r => r.name == "canvas-zoom-frame").p95 < 33, "zoom frame p95 over 33 ms");
    }

    private static NodeCanvas FindCanvas(System.Windows.DependencyObject root)
    {
        if (root is NodeCanvas c) return c;
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
            try { return FindCanvas(System.Windows.Media.VisualTreeHelper.GetChild(root, i)); } catch (InvalidOperationException) { }
        throw new InvalidOperationException("No canvas");
    }

    // ---- 5. Ten-room package versus separate primitive calls (modelled from the plan)

    [BenchFact]
    public void Package_TenRooms_VersusPrimitiveCalls()
    {
        var rules = BathroomFixture.Rules();
        rules.Approved["same"] = "r01";
        rules.Approved["mirrored"] = "m01";
        var ctx = BathroomFixture.Context();
        ctx.Protected["p01"] = "issued";
        PackagePlan? plan = null;
        var p95 = Measure("package-plan-12-rooms", "plan < 250 ms", 250, () => plan = PackagePlanner.Plan(rules, BathroomFixture.Twelve(), ctx));
        var packages = plan!.Items.Where(i => i.Status == PackageStatus.Package).ToList();
        // One by one: per view create + crop + place on the sheet, plus one sheet per room;
        // with the package: learn, approve per variant, plan, apply.
        var primitive = packages.Sum(p => 1 + p.Views.Count * 3);
        const int package = 1 + 2 + 1 + 1;
        var planBytes = System.Text.Encoding.UTF8.GetByteCount(plan.Summary().ToString(Newtonsoft.Json.Formatting.None));
        Report("package-vs-primitive", ">= 70% fewer client round trips (modelled)", 0, 0, p95, package <= primitive * 0.3,
            new JObject { ["rooms"] = packages.Count, ["primitiveCalls"] = primitive, ["packageCalls"] = package, ["fewer"] = Math.Round(1 - (double)package / primitive, 3), ["planReplyBytes"] = planBytes });
        Assert.Equal(10, packages.Count);
        Assert.True(package <= primitive * 0.3);
    }
}

/// <summary>
/// 100 repeated edits with cancelled jobs and document switches between them: no write in the
/// wrong document, nothing runs twice, the queue ends empty, memory does not keep growing.
/// Deterministic (seeded), so it runs in every build; alone, because the memory it measures is
/// the whole process's and other tests would count as growth.
/// </summary>
[Collection(RunsAlone.Name)]
public class QueueSoakTests
{
    private sealed class Edit : ICortexTool
    {
        public readonly List<(int n, string doc)> Ran = new();
        public string Name => "set_element_parameters";
        public string Category => "Test";
        public bool RequiresDocument => false;
        public bool IsDynamic => false;
        public string Description => "";
        public CortexResult<object> Execute(JObject input, CortexSession session)
        {
            Ran.Add((input.Value<int>("n"), session.DocumentToken!));
            return CortexResult<object>.Ok(new JObject { ["n"] = input["n"] });
        }
    }

    [Fact]
    public void HundredEdits_CancelsAndDocumentSwitches_NoWrongDocument_NoDuplicates_Bounded()
    {
        var random = new Random(7);
        var session = new CortexSession(new SessionStore()) { InstanceId = "revit-1", DocumentToken = "doc-A", ModelIdentity = "unsaved:Project1" };
        var queue = new ToolRequestQueue { IsWrite = _ => true, SliceMs = 5 };
        var tool = new Edit();
        long memoryAfterFirst = 0;
        for (var round = 0; round < 3; round++)
        {
            tool.Ran.Clear();
            var asked = new List<(int n, string doc, ToolRequest r, bool cancelled)>();
            for (var n = 0; n < 100; n++)
            {
                var doc = session.DocumentToken!;
                var r = queue.Enqueue(tool, new JObject { ["n"] = n, ["elementIds"] = new JArray(1) }, session);
                var cancelled = random.Next(10) == 0 && queue.Cancel(r) == ToolRequestState.Withdrawn;
                asked.Add((n, doc, r, cancelled));
                if (random.Next(8) == 0) session.DocumentToken = session.DocumentToken == "doc-A" ? "doc-B" : "doc-A";
                if (random.Next(4) == 0) while (queue.Drain()) { }
            }
            while (queue.Drain()) { }

            // Every request ran at most once; cancelled ones never ran; a write ran only in the document it was asked for.
            // Withdrawn requests are answered by their caller (Timeout, "did NOT run"); the rest finish.
            Assert.All(asked.Where(a => !a.cancelled), a => Assert.True(a.r.Wait(0)));
            Assert.Equal(tool.Ran.Count, tool.Ran.Select(x => x.n).Distinct().Count());
            foreach (var (n, doc) in tool.Ran)
            {
                var a = asked[n];
                Assert.False(a.cancelled);
                Assert.Equal(a.doc, doc);
            }
            var refused = asked.Where(a => !a.cancelled && !tool.Ran.Any(x => x.n == a.n)).ToList();
            Assert.All(refused, a => Assert.Contains("Nothing was changed", a.r.Result!.Error!.Message));
            Assert.Null(queue.Current);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var memory = GC.GetTotalMemory(true);
            if (round == 0) memoryAfterFirst = memory;
            else Assert.True(memory - memoryAfterFirst < 8 * 1024 * 1024, $"memory grew {(memory - memoryAfterFirst) / 1024} KiB");
        }
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public class RunsAlone
{
    public const string Name = "Runs alone";
}
