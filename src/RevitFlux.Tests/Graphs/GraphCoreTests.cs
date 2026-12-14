using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;
using RevitFlux.Core.Session;
using Xunit;

namespace RevitFlux.Tests.Graphs;

public class FluxExpressionTests
{
    private static double Eval(string text, params (string, double)[] vars) =>
        FluxExpression.Parse(text).Evaluate(vars.ToDictionary(v => v.Item1, v => v.Item2));

    [Theory]
    [InlineData("1 + 2 * 3", 7)]
    [InlineData("(1 + 2) * 3", 9)]
    [InlineData("2 ^ 3 ^ 2", 512)]
    [InlineData("-2 ^ 2", -4)]
    [InlineData("10 % 4", 2)]
    [InlineData("2 ^ -1", 0.5)]
    [InlineData("3 - -2", 5)]
    [InlineData("max(1, 5, 3) + min(4, 2)", 7)]
    [InlineData("round(2.345, 2)", 2.35)]
    [InlineData("sqrt(16) + abs(-1)", 5)]
    [InlineData("deg(pi)", 180)]
    [InlineData("if(3 > 2, 10, 20)", 10)]
    [InlineData("1.5e3", 1500)]
    public void Evaluates(string text, double expected) => Assert.Equal(expected, Eval(text), 9);

    [Fact]
    public void Variables_InOrder_FunctionsAndPiExcluded()
    {
        var f = FluxExpression.Parse("height * 2 + sin(rad(angle)) + height + pi");
        Assert.Equal(new[] { "height", "angle" }, f.Variables);
        Assert.Equal(3000 + 1 + Math.PI, f.Evaluate(new Dictionary<string, double> { ["height"] = 1000, ["angle"] = 90 }), 9);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1 +")]
    [InlineData("(1 + 2")]
    [InlineData("foo(1)")]
    [InlineData("pow(2)")]
    [InlineData("1 $ 2")]
    public void Rejects(string text)
    {
        Assert.Throws<FormatException>(() => FluxExpression.Parse(text));
        Assert.Null(FluxExpression.TryVariables(text));
    }

    [Fact]
    public void MissingVariable_Throws() =>
        Assert.Throws<FormatException>(() => FluxExpression.Parse("a + b").Evaluate(new Dictionary<string, double> { ["a"] = 1 }));
}

public class ArgPathsTests
{
    private static JObject WallArgs() => JObject.Parse(@"{
        ""data"": [
          { ""category"": ""OST_Walls"", ""locationLine"": { ""p0"": {""x"":0,""y"":0,""z"":0}, ""p1"": {""x"":5000,""y"":0,""z"":0} }, ""height"": 3000.0, ""typeId"": 123 },
          { ""category"": ""OST_Walls"", ""locationLine"": { ""p0"": {""x"":5000,""y"":0,""z"":0}, ""p1"": {""x"":5000,""y"":4000,""z"":0} }, ""height"": 3000.0, ""typeId"": 123 }
        ],
        ""waitSeconds"": 5
    }");

    [Fact]
    public void GetAndSet_ByPath()
    {
        var args = WallArgs();
        Assert.Equal(5000, ArgPaths.Get(args, "data[0].locationLine.p1.x")!.Value<double>());
        ArgPaths.Set(args, "data[1].height", 2500);
        Assert.Equal(2500, args["data"]![1]!["height"]!.Value<double>());
        ArgPaths.Set(args, "extra.list[2]", "x");
        Assert.Equal(3, ((JArray)args["extra"]!["list"]!).Count);
        Assert.Null(ArgPaths.Get(args, "data[9].height"));
    }

    [Fact]
    public void Inputs_FromRecordedArguments()
    {
        var inputs = ArgPaths.Inputs(WallArgs(), out var more);
        Assert.Equal(0, more);
        // Points stay whole, waitSeconds is hidden, repeated names get their index.
        Assert.Equal(10, inputs.Count);
        Assert.Contains(inputs, i => i.Name == "p0 [0]" && i.Type == PortType.Point && i.Path == "data[0].locationLine.p0");
        Assert.Contains(inputs, i => i.Name == "height [1]" && i.Type == PortType.Number);
        Assert.Contains(inputs, i => i.Name == "typeId [0]" && i.Type == PortType.Integer);
        Assert.DoesNotContain(inputs, i => i.Name.Contains("waitSeconds"));
        Assert.Equal(inputs.Count, inputs.Select(i => i.Name).Distinct().Count());
    }

    [Fact]
    public void Inputs_IdListsAndToggles()
    {
        var inputs = ArgPaths.Inputs(JObject.Parse(@"{""elementIds"":[1,2],""parameters"":{""Comments"":""A""},""flip"":true,""color"":[255,0,0]}"), out _);
        Assert.Equal(PortType.Ids, inputs.Single(i => i.Name == "elementIds").Type);
        Assert.Equal(PortType.Text, inputs.Single(i => i.Name == "Comments").Type);
        Assert.Equal(PortType.Bool, inputs.Single(i => i.Name == "flip").Type);
        Assert.Equal(PortType.Any, inputs.Single(i => i.Name == "color").Type);
    }

    [Fact]
    public void Inputs_AreCapped_AndCounted()
    {
        var args = new JObject();
        for (var i = 0; i < 50; i++) args["v" + i] = i;
        var inputs = ArgPaths.Inputs(args, out var more);
        Assert.Equal(ArgPaths.MaxInputs, inputs.Count);
        Assert.Equal(10, more);
    }
}

public class GraphEvaluatorTests
{
    private static GraphNode Tool(FluxGraph g, string tool, JObject args, double x = 0)
    {
        var node = g.Add(new GraphNode { Kind = NodeKind.Tool, Tool = tool, Args = args, Inputs = ArgPaths.Inputs(args, out _), X = x });
        return node;
    }

    [Fact]
    public void SliderDrivesToolInput()
    {
        var g = new FluxGraph();
        var wall = Tool(g, "create_wall", JObject.Parse(@"{""height"":3000.0}"), 300);
        var slider = GraphBuilder.Expose(g, wall.Id, "height")!;
        slider.Value = 4200;
        var seen = new List<JObject>();
        var run = new GraphEvaluator((n, a) =>
        {
            seen.Add(a);
            var o = new ToolOutcome { Success = true };
            o.Added.Add(77);
            return o;
        }).Run(g);
        Assert.True(run.Success, run.Error);
        Assert.Equal(4200, seen.Single()["height"]!.Value<double>());
        Assert.Equal(new long[] { 77 }, run.Added);
        Assert.Equal(1, run.ToolCalls);
    }

    [Fact]
    public void ListIntoSingleInput_RunsOncePerItem_IdsCollect()
    {
        var g = new FluxGraph();
        var series = g.Add(new GraphNode { Kind = NodeKind.Series, X = 0 });
        series.EnsurePorts();
        series.FindInput("start")!.Value = 0;
        series.FindInput("step")!.Value = 1000;
        series.FindInput("count")!.Value = 3;
        var place = Tool(g, "place", JObject.Parse(@"{""x"":0.0,""y"":5.0}"), 300);
        Assert.NotNull(g.Connect(series.Id, "list", place.Id, "x"));
        var tag = Tool(g, "tag", JObject.Parse(@"{""elementIds"":[1]}"), 600);
        Assert.NotNull(g.Connect(place.Id, "added", tag.Id, "elementIds"));

        var calls = new List<(string tool, JObject args)>();
        long next = 100;
        var run = new GraphEvaluator((n, a) =>
        {
            calls.Add((n.Tool!, a));
            var o = new ToolOutcome { Success = true };
            if (n.Tool == "place") o.Added.Add(next++);
            return o;
        }).Run(g);

        Assert.True(run.Success, run.Error);
        Assert.Equal(new[] { 0.0, 1000, 2000 }, calls.Where(c => c.tool == "place").Select(c => c.args["x"]!.Value<double>()));
        var tagArgs = calls.Single(c => c.tool == "tag").args;
        Assert.Equal(new long[] { 100, 101, 102 }, tagArgs["elementIds"]!.Select(t => t.Value<long>()));
        Assert.Equal(3, run.Nodes[place.Id].Runs);
    }

    [Fact]
    public void ExpressionAndPoint_ZipLists()
    {
        var g = new FluxGraph();
        var range = g.Add(new GraphNode { Kind = NodeKind.Range });
        range.EnsurePorts();
        range.FindInput("from")!.Value = 0;
        range.FindInput("to")!.Value = 10;
        range.FindInput("count")!.Value = 3;
        var f = g.Add(new GraphNode { Kind = NodeKind.Expression, Text = "a * 2 + b" });
        f.EnsurePorts();
        f.FindInput("b")!.Value = 1;
        g.Connect(range.Id, "list", f.Id, "a");
        var p = g.Add(new GraphNode { Kind = NodeKind.Point });
        p.EnsurePorts();
        g.Connect(f.Id, "result", p.Id, "y");
        var watch = g.Add(new GraphNode { Kind = NodeKind.Watch });
        watch.EnsurePorts();
        g.Connect(p.Id, "point", watch.Id, "value");

        var run = new GraphEvaluator((_, _) => ToolOutcome.Fail("no tools")).Run(g);
        Assert.True(run.Success, run.Error);
        Assert.Equal(new[] { 1.0, 11, 21 }, ((JArray)run.Nodes[f.Id].Outputs["result"]).Select(t => t.Value<double>()));
        var points = (JArray)run.Nodes[watch.Id].Outputs["value"];
        Assert.Equal(21, points[2]["y"]!.Value<double>());
        Assert.StartsWith("3 items: (0, 1, 0)", run.Nodes[watch.Id].Message);
    }

    [Fact]
    public void FailedTool_StopsTheRun_LaterNodesSkipped()
    {
        var g = new FluxGraph();
        var a = Tool(g, "a", JObject.Parse(@"{""v"":1}"), 0);
        var b = Tool(g, "b", JObject.Parse(@"{""v"":1}"), 300);
        var run = new GraphEvaluator((n, _) => n.Tool == "a" ? ToolOutcome.Fail("boom") : new ToolOutcome { Success = true }).Run(g);
        Assert.False(run.Success);
        Assert.Equal(a.Id, run.FailedNode);
        Assert.Contains("boom", run.Error);
        Assert.Equal(NodeStatus.Failed, run.Nodes[a.Id].Status);
        Assert.Equal(NodeStatus.Skipped, run.Nodes[b.Id].Status);
    }

    [Fact]
    public void BadFormula_FailsItsNode()
    {
        var g = new FluxGraph();
        var f = g.Add(new GraphNode { Kind = NodeKind.Expression, Text = "a / 0" });
        f.EnsurePorts();
        var run = new GraphEvaluator((_, _) => new ToolOutcome()).Run(g);
        Assert.False(run.Success);
        Assert.Equal(NodeStatus.Failed, run.Nodes[f.Id].Status);
    }

    [Fact]
    public void Muted_ToolNodeDoesNotRun()
    {
        var g = new FluxGraph();
        var a = Tool(g, "a", JObject.Parse(@"{""v"":1}"));
        var ran = false;
        var run = new GraphEvaluator((_, _) => { ran = true; return new ToolOutcome { Success = true }; }) { Muted = new HashSet<string> { a.Id } }.Run(g);
        Assert.True(run.Success);
        Assert.False(ran);
        Assert.Equal(NodeStatus.Skipped, run.Nodes[a.Id].Status);
    }

    [Fact]
    public void Connect_RefusesLoopsAndUnknownPorts()
    {
        var g = new FluxGraph();
        var a = Tool(g, "a", JObject.Parse(@"{""elementIds"":[1]}"));
        var b = Tool(g, "b", JObject.Parse(@"{""elementIds"":[1]}"));
        Assert.NotNull(g.Connect(a.Id, "added", b.Id, "elementIds"));
        Assert.Null(g.Connect(b.Id, "added", a.Id, "elementIds"));
        Assert.Null(g.Connect(a.Id, "nope", b.Id, "elementIds"));
        Assert.Null(g.Connect(a.Id, "added", b.Id, "nope"));
    }

    [Fact]
    public void Coerce_FitsTypes()
    {
        Assert.Equal(1500L, GraphEvaluator.Coerce(new JValue(1499.6), PortType.Integer).Value<long>());
        Assert.True(GraphEvaluator.Coerce(new JValue(1), PortType.Bool).Value<bool>());
        Assert.Equal("12.5", GraphEvaluator.Coerce(new JValue(12.5), PortType.Text).Value<string>());
        Assert.Throws<ArgumentException>(() => GraphEvaluator.Coerce(new JValue(1), PortType.Point));
    }
}

public class GraphBuilderTests
{
    private static RecordedCall Call(string tool, string args, long[]? added = null) =>
        new RecordedCall(tool, JObject.Parse(args), DateTime.UtcNow, added);

    [Fact]
    public void FromCalls_WiresIdsAnEarlierCallCreated()
    {
        var history = new CallHistory();
        history.Add(Call("create_line_based_element", @"{""data"":[{""height"":3000.0}]}", new long[] { 11, 12 }));
        history.Add(Call("create_point_based_element", @"{""data"":[{""x"":1.0}]}", new long[] { 13 }));
        history.Add(Call("set_element_parameters", @"{""elementIds"":[11,12,13],""parameters"":{""Comments"":""A""}}"));
        history.Add(Call("modify_element", @"{""elementId"":13,""offset"":5.0}"));
        history.Add(Call("tag_elements", @"{""elementIds"":[11, 99]}"));

        var g = GraphBuilder.FromCalls(history.Snapshot(), "Walls");
        Assert.Equal(5, g.Nodes.Count);
        Assert.Equal("Walls", g.Name);
        var set = g.Nodes[2];
        Assert.Equal(2, g.Into(set.Id, "elementIds").Count());
        Assert.Single(g.Into(g.Nodes[3].Id, "elementId"));
        // 99 was not made by a recorded call: stays as recorded.
        Assert.DoesNotContain(g.Nodes, n => n.Kind == NodeKind.Item);
        Assert.Empty(g.Into(g.Nodes[4].Id, "elementIds"));
        Assert.True(g.Nodes[1].X > g.Nodes[0].X);
    }

    [Fact]
    public void FromCalls_OneOfSeveralNewIds_GoesThroughAListItem()
    {
        var calls = new[]
        {
            new RecordedCall("create_line_based_element", JObject.Parse(@"{""data"":[{""height"":3000.0},{""height"":3000.0}]}"), DateTime.UtcNow, new long[] { 11, 12 }),
            new RecordedCall("set_element_parameters", JObject.Parse(@"{""requests"":[{""elementId"":11,""value"":""A""},{""elementId"":12,""value"":""A""}]}"), DateTime.UtcNow)
        };
        var g = GraphBuilder.FromCalls(calls);
        var items = g.Nodes.Where(n => n.Kind == NodeKind.Item).ToList();
        Assert.Equal(2, items.Count);
        Assert.Equal(new[] { 0.0, 1 }, items.Select(i => GraphEvaluator.ToDouble(i.FindInput("index")!.Value)));

        // One slider drives the height of both walls.
        var slider = GraphBuilder.Expose(g, g.Nodes[0].Id, "height [0]", "Wall height")!;
        Assert.Equal(2, g.Wires.Count(w => w.From == slider.Id));
        slider.Value = 4200;

        var seen = new List<JObject>();
        long next = 100;
        var run = new GraphEvaluator((n, a) =>
        {
            seen.Add(a);
            var o = new ToolOutcome { Success = true };
            if (n.Tool!.StartsWith("create")) { o.Added.Add(next++); o.Added.Add(next++); }
            return o;
        }).Run(g);
        Assert.True(run.Success, run.Error);
        Assert.Equal(new[] { 4200.0, 4200 }, seen[0]["data"]!.Select(d => d["height"]!.Value<double>()));
        Assert.Equal(new long[] { 100, 101 }, seen[1]["requests"]!.Select(r => r["elementId"]!.Value<long>()));

        // Changing what the run itself added is not "modified"; an older element changed twice counts once.
        next = 100;
        run = new GraphEvaluator((n, a) =>
        {
            var o = new ToolOutcome { Success = true };
            if (n.Tool!.StartsWith("create")) { o.Added.Add(next++); o.Added.Add(next++); o.Modified.Add(7); }
            else { o.Modified.AddRange(a["requests"]!.Select(r => r["elementId"]!.Value<long>())); o.Modified.Add(7); }
            return o;
        }).Run(g);
        Assert.Equal(1, run.Modified);
    }

    [Fact]
    public void Item_PicksByIndex_NegativeFromTheEnd_ErrorsPastTheEnd()
    {
        var g = new FluxGraph();
        var item = g.Add(new GraphNode { Kind = NodeKind.Item });
        item.EnsurePorts();
        item.FindInput("list")!.Value = new JArray(5, 6, 7);
        item.FindInput("index")!.Value = -1;
        var run = new GraphEvaluator((_, _) => new ToolOutcome()).Run(g);
        Assert.Equal(7, run.Nodes[item.Id].Outputs["item"].Value<int>());
        item.FindInput("index")!.Value = 3;
        Assert.False(new GraphEvaluator((_, _) => new ToolOutcome()).Run(g).Success);
    }

    [Fact]
    public void Expose_MakesParameters_ApplySetsByName()
    {
        var g = GraphBuilder.FromCalls(new[] { Call("create", @"{""height"":3000.0,""levels"":4,""flip"":false,""p"":{""x"":1,""y"":2,""z"":3},""elementIds"":[1]}") });
        var node = g.Nodes[0];
        var height = GraphBuilder.Expose(g, node.Id, "height")!;
        Assert.Equal(NodeKind.Number, height.Kind);
        Assert.Equal(3000, height.Value);
        Assert.Equal(0, height.Min);
        Assert.Equal(6000, height.Max);
        Assert.Equal(50, height.Step);
        Assert.Equal(1, GraphBuilder.Expose(g, node.Id, "levels")!.Step);
        Assert.Equal(NodeKind.Toggle, GraphBuilder.Expose(g, node.Id, "flip")!.Kind);
        var point = GraphBuilder.Expose(g, node.Id, "p")!;
        Assert.Equal(2, point.FindInput("y")!.Value!.Value<double>());
        Assert.Null(GraphBuilder.Expose(g, node.Id, "elementIds"));

        var second = GraphBuilder.Expose(g, node.Id, "height")!;
        Assert.Equal("height 2", second.Name);

        var unknown = GraphBuilder.Apply(g, JObject.Parse(@"{""height"":9000,""flip"":true,""nope"":1}"));
        Assert.Equal(new[] { "nope" }, unknown);
        Assert.Equal(9000, height.Value);
        Assert.Equal(9000, height.Max);
    }

    [Fact]
    public void Graph_RoundTripsAsJson_AndRepairDropsBadWires()
    {
        var g = GraphBuilder.FromCalls(new[] { Call("create", @"{""height"":3000.0}") }, "RT");
        GraphBuilder.Expose(g, g.Nodes[0].Id, "height", "Wall height", 0, 5000, 100);
        g.Wires.Add(new GraphWire { From = "n99", FromPort = "value", To = g.Nodes[0].Id, ToPort = "height" });
        var back = FluxGraph.FromJson(g.ToJson());
        Assert.Equal(2, back.Nodes.Count);
        Assert.Single(back.Wires);
        var slider = back.Parameters.Single();
        Assert.Equal("Wall height", slider.Name);
        Assert.Equal(5000, slider.Max);
        Assert.Contains("\"kind\": \"number\"", g.ToJson());
    }

    [Fact]
    public void Store_SavesListsLoadsDeletes()
    {
        var store = new GraphStore(Path.Combine(Path.GetTempPath(), "rf-graphs-" + Guid.NewGuid().ToString("N")));
        var g = new FluxGraph { Name = "My: graph?" };
        var path = store.Save(g);
        Assert.EndsWith("My- graph-.graph.json", path);
        Assert.Equal("My- graph-", store.List().Single().Name);
        Assert.NotNull(store.Load("My: graph?"));
        Assert.NotNull(store.Load("my- GRAPH-"));
        Assert.True(store.Delete("My: graph?"));
        Assert.Empty(store.List());
    }
}

public class CallHistoryTests
{
    [Fact]
    public void GroupsTasksByPause_SkipsDryRunsAndMetaTools()
    {
        var h = new CallHistory();
        var t0 = DateTime.UtcNow;
        h.Add(new RecordedCall("create", new JObject(), t0));
        h.Add(new RecordedCall("modify", new JObject(), t0.AddMinutes(1)));
        h.Add(new RecordedCall("delete_element", new JObject { ["dryRun"] = true }, t0.AddMinutes(2)));
        h.Add(new RecordedCall("graph", new JObject(), t0.AddMinutes(2)));
        h.Add(new RecordedCall("create", new JObject(), t0.AddMinutes(20)));
        h.NewTask();
        h.Add(new RecordedCall("create", new JObject(), t0.AddMinutes(21)));

        var calls = h.Snapshot();
        Assert.Equal(4, calls.Count);
        Assert.Equal(new[] { 1, 1, 2, 3 }, calls.Select(c => c.Task));
        Assert.Equal(2, h.Task(1).Count);
        Assert.Single(h.Task(0));
        Assert.Equal(new[] { 1, 4 }, h.Find(new[] { 1, 4, 99 }).Select(c => c.Id));
    }
}

public class CallReportStepTests
{
    [Fact]
    public void Step_CollectsItsOwnChanges()
    {
        var report = new CallReport();
        report.AddChanges(new long[] { 1 }, Array.Empty<long>(), Array.Empty<long>());
        using (var step = report.BeginStep())
        {
            report.AddChanges(new long[] { 2, 3 }, new long[] { 1, 2 }, Array.Empty<long>());
            report.AddChanges(Array.Empty<long>(), Array.Empty<long>(), new long[] { 3 });
            Assert.Equal(new long[] { 2 }, step.Added);
            Assert.Equal(new long[] { 1 }, step.Modified);
            step.Verify(id => id != 2);
            Assert.Empty(step.Added);
        }
        report.AddChanges(new long[] { 4 }, Array.Empty<long>(), Array.Empty<long>());
        var o = new JObject();
        report.WriteTo(o);
        Assert.Equal(3, o["modelChanges"]!["added"]!.Value<int>());
    }
}
