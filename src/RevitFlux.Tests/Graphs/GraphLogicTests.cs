using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;
using RevitFlux.Server.Tools;
using Xunit;

namespace RevitFlux.Tests.Graphs;

/// <summary>Conditional nodes (Gate, Dispatch) and saved graphs offered as workflows.</summary>
public class GraphLogicTests
{
    private static GraphNode Tool(FluxGraph g, string tool, JObject args, double x) =>
        g.Add(new GraphNode { Kind = NodeKind.Tool, Tool = tool, Args = args, Inputs = ArgPaths.Inputs(args, out _), X = x });

    private static GraphNode Value(FluxGraph g, NodeKind kind, double x)
    {
        var node = g.Add(new GraphNode { Kind = kind, X = x });
        node.EnsurePorts();
        return node;
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public void Gate_RunsWhatFollowsOnlyWhenTheConditionHolds(double toggle, bool runs)
    {
        var g = new FluxGraph();
        var find = Tool(g, "ai_element_filter", JObject.Parse(@"{""category"":""Walls""}"), 0);
        find.Reads = true;
        var on = g.Add(new GraphNode { Kind = NodeKind.Toggle, Value = toggle, Name = "apply", X = 0, Y = 300 });
        on.EnsurePorts();
        var gate = Value(g, NodeKind.Gate, 300);
        g.Connect(find.Id, "ids", gate.Id, "value");
        g.Connect(on.Id, "value", gate.Id, "when");
        var paint = Tool(g, "paint", JObject.Parse(@"{""elementIds"":[1]}"), 600);
        g.Connect(gate.Id, "value", paint.Id, "elementIds");

        var painted = false;
        var run = new GraphEvaluator((n, _) =>
        {
            if (n.Tool == "paint") painted = true;
            return new ToolOutcome { Success = true, Result = n.Tool == "ai_element_filter" ? JObject.Parse(@"{""ids"":[5,6]}") : null };
        }).Run(g);

        Assert.True(run.Success, run.Error);
        Assert.Equal(runs, painted);
        Assert.StartsWith(runs ? "Open" : "Closed", run.Nodes[gate.Id].Message);
        if (!runs) Assert.Contains("not run", run.Nodes[paint.Id].Message);
    }

    [Fact]
    public void Dispatch_SplitsByAFormulaPattern_AndEachSideFeedsItsOwnTool()
    {
        // Lengths 1000..5000: those over 2500 go one way, the rest the other.
        var g = new FluxGraph();
        var series = Value(g, NodeKind.Series, 0);
        series.FindInput("start")!.Value = 1000;
        series.FindInput("step")!.Value = 1000;
        series.FindInput("count")!.Value = 5;
        var test = g.Add(new GraphNode { Kind = NodeKind.Expression, Text = "a > 2500", X = 300 });
        test.EnsurePorts();
        g.Connect(series.Id, "list", test.Id, "a");
        var split = Value(g, NodeKind.Dispatch, 600);
        g.Connect(series.Id, "list", split.Id, "list");
        g.Connect(test.Id, "result", split.Id, "pattern");
        var longOnes = Tool(g, "long", JObject.Parse(@"{""length"":0.0}"), 900);
        g.Connect(split.Id, "yes", longOnes.Id, "length");
        var shortOnes = Tool(g, "short", JObject.Parse(@"{""length"":0.0}"), 900);
        shortOnes.Y = 300;
        g.Connect(split.Id, "no", shortOnes.Id, "length");

        var calls = new List<(string tool, double length)>();
        var run = new GraphEvaluator((n, a) => { calls.Add((n.Tool!, a["length"]!.Value<double>())); return new ToolOutcome { Success = true }; }).Run(g);

        Assert.True(run.Success, run.Error);
        Assert.Equal(new[] { 3000.0, 4000, 5000 }, calls.Where(c => c.tool == "long").Select(c => c.length));
        Assert.Equal(new[] { 1000.0, 2000 }, calls.Where(c => c.tool == "short").Select(c => c.length));
        Assert.Equal("3 yes · 2 no", run.Nodes[split.Id].Message);
    }

    [Fact]
    public void Dispatch_RepeatsAShortPattern_AndGateRefusesAListCondition()
    {
        var g = new FluxGraph();
        var split = Value(g, NodeKind.Dispatch, 0);
        split.FindInput("list")!.Value = new JArray(1, 2, 3, 4, 5);
        split.FindInput("pattern")!.Value = new JArray(true, false);
        var run = new GraphEvaluator((_, _) => new ToolOutcome()).Run(g);
        Assert.Equal(new[] { 1, 3, 5 }, ((JArray)run.Nodes[split.Id].Outputs["yes"]).Select(t => t.Value<int>()));

        var g2 = new FluxGraph();
        var gate = Value(g2, NodeKind.Gate, 0);
        gate.FindInput("when")!.Value = new JArray(true, false);
        var run2 = new GraphEvaluator((_, _) => new ToolOutcome()).Run(g2);
        Assert.False(run2.Success);
        Assert.Contains("Dispatch", run2.Error);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(1.5, true)]
    [InlineData(0, false)]
    [InlineData("no", false)]
    [InlineData("Yes", true)]
    [InlineData("", false)]
    public void Truthy(object value, bool expected) => Assert.Equal(expected, GraphEvaluator.Truthy(JToken.FromObject(value)));

    [Fact]
    public void NewKinds_RoundTripAndAreInTheLibrary()
    {
        var g = new FluxGraph { Name = "logic" };
        Value(g, NodeKind.Gate, 0);
        Value(g, NodeKind.Dispatch, 300);
        var back = FluxGraph.FromJson(g.ToJson());
        Assert.Equal(new[] { NodeKind.Gate, NodeKind.Dispatch }, back.Nodes.Select(n => n.Kind));
        Assert.Equal(new[] { "yes", "no" }, back.Nodes[1].OutputNames());
        Assert.Contains(NodeLibrary.Search(NodeLibrary.Entries, "if condition"), e => e.Make().Kind == NodeKind.Gate);
        Assert.Contains(NodeLibrary.Search(NodeLibrary.Entries, "split"), e => e.Make().Kind == NodeKind.Dispatch);
    }

    [Fact]
    public void Repair_SaysWhichWiresItDroppedAndWhy()
    {
        var graph = FluxGraph.FromJson(@"{""name"":""g"",""nodes"":[{""id"":""s"",""kind"":""series""},{""id"":""g"",""kind"":""gate""}],
            ""wires"":[{""from"":""s"",""fromPort"":""value"",""to"":""g"",""toPort"":""value""},{""from"":""s"",""fromPort"":""list"",""to"":""g"",""toPort"":""value""}]}");
        Assert.Single(graph.Wires);
        var dropped = Assert.Single(graph.DroppedWires);
        Assert.Equal("wire s.value -> g.value dropped: outputs are list", dropped);
    }

    [Fact]
    public void SavedGraphs_AreFoundByNameParameterOrTool()
    {
        var folder = Path.Combine(Path.GetTempPath(), "rf-graphs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, "Facade fins.graph.json"), @"{""name"":""Facade fins"",""description"":""Vertical fins along a wall"",
                ""nodes"":[{""id"":""n1"",""kind"":""number"",""name"":""spacing"",""value"":600,""min"":200,""max"":2000},
                           {""id"":""n2"",""kind"":""toggle"",""name"":""mirror"",""value"":0},
                           {""id"":""n3"",""kind"":""tool"",""tool"":""place_instances""}],""wires"":[]}");
            File.WriteAllText(Path.Combine(folder, "broken.graph.json"), "{ nope");

            var all = SavedGraphs.All(folder);
            var fins = Assert.Single(all);
            Assert.Equal(new[] { "spacing=600 [200..2000]", "mirror=false" }, fins.Parameters);
            Assert.Single(SavedGraphs.Search(new[] { "fins" }, folder));
            Assert.Single(SavedGraphs.Search(new[] { "spacing" }, folder));
            Assert.Single(SavedGraphs.Search(new[] { "place", "instances" }, folder));
            Assert.Empty(SavedGraphs.Search(new[] { "fins", "rebar" }, folder));
            Assert.Single(SavedGraphs.Search(new[] { "walls", "spacings" }, folder));
            var line = SavedGraphs.Lines(all);
            Assert.Contains("graph action=apply name='Facade fins' set={spacing=600 [200..2000], mirror=false}", line);
        }
        finally { Directory.Delete(folder, true); }
    }
}
