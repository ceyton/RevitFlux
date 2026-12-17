using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;
using Xunit;

namespace RevitFlux.Tests.Graphs;

public class GraphPatchTests
{
    private static FluxGraph Patch(FluxGraph graph, string ops, out Dictionary<string, string> refs, out List<string> problems) =>
        GraphPatch.Apply(graph, JArray.Parse(ops), tool => tool != "nope", out refs, out problems);

    [Fact]
    public void Adds_WiresAndSets_ByRef()
    {
        var graph = new FluxGraph { Name = "g" };
        var result = Patch(graph, @"[
            {""add"":""w"",""entry"":""Pick elements""},
            {""add"":""m"",""entry"":""Move""},
            {""add"":""d"",""kind"":""number"",""name"":""dx"",""value"":1500,""min"":0,""max"":3000},
            {""wire"":""w.elements"",""to"":""m.elementIds""},
            {""set"":""m.translation"",""value"":{""x"":0,""y"":200,""z"":0}}
        ]", out var refs, out var problems);

        Assert.Empty(problems);
        Assert.Empty(graph.Nodes); // the original is untouched
        Assert.Equal(3, result.Nodes.Count);
        var move = result.Node(refs["m"])!;
        Assert.Single(result.Into(move.Id, "elementIds"), w => w.From == refs["w"] && w.FromPort == "elements");
        Assert.Equal(200, move.FindInput("translation")!.Value!["y"]!.Value<double>());
        var slider = result.Node(refs["d"])!;
        Assert.Equal("dx", slider.Name);
        Assert.Equal(1500, slider.Value);
        // New nodes are placed: the move sits right of what feeds it.
        Assert.True(move.X > result.Node(refs["w"])!.X);
    }

    [Fact]
    public void AnyProblem_ChangesNothing_AndSaysWhy()
    {
        var graph = new FluxGraph { Name = "g" };
        graph.Add(NodeLibrary.Value(NodeKind.Number, "a"));
        var result = Patch(graph, @"[
            {""add"":""m"",""entry"":""Move""},
            {""add"":""t"",""kind"":""text""},
            {""wire"":""t.value"",""to"":""m.elementIds""},
            {""add"":""x"",""tool"":""nope""},
            {""add"":""y"",""entry"":""Mov""}
        ]", out _, out var problems);

        Assert.Same(graph, result);
        Assert.Single(graph.Nodes);
        Assert.Contains(problems, p => p.StartsWith("op 3:") && p.Contains("cannot go into"));
        Assert.Contains(problems, p => p.StartsWith("op 4:") && p.Contains("unknown tool"));
        Assert.Contains(problems, p => p.StartsWith("op 5:") && p.Contains("Did you mean") && p.Contains("Move"));
    }

    [Fact]
    public void ExistingNodes_ByIdAndRemoveAndUnwire()
    {
        var graph = new FluxGraph { Name = "g" };
        var a = graph.Add(NodeLibrary.Value(NodeKind.Number, "a"));
        var e = graph.Add(new GraphNode { Kind = NodeKind.Expression, Text = "a * 2" });
        e.EnsurePorts();
        var w = graph.Add(new GraphNode { Kind = NodeKind.Watch });
        w.EnsurePorts();
        graph.Connect(a.Id, "value", e.Id, "a");
        graph.Connect(e.Id, "result", w.Id, "value");

        var result = Patch(graph, $@"[
            {{""set"":""{a.Id}"",""value"":42}},
            {{""set"":""{e.Id}"",""value"":""a + b""}},
            {{""unwire"":""{w.Id}.value""}},
            {{""remove"":""{w.Id}""}}
        ]", out _, out var problems);

        Assert.Empty(problems);
        Assert.Equal(42, result.Node(a.Id)!.Value);
        Assert.Equal(new[] { "a", "b" }, result.Node(e.Id)!.Inputs.Select(i => i.Name));
        Assert.Null(result.Node(w.Id));
        Assert.Single(result.Wires);
    }

    [Fact]
    public void Loops_AndScripts_AreRefused()
    {
        var graph = new FluxGraph { Name = "g" };
        var result = Patch(graph, @"[
            {""add"":""a"",""kind"":""expression"",""text"":""x""},
            {""add"":""b"",""kind"":""expression"",""text"":""y""},
            {""wire"":""a.result"",""to"":""b.y""},
            {""wire"":""b.result"",""to"":""a.x""},
            {""add"":""s"",""tool"":""send_code_to_revit""}
        ]", out _, out var problems);
        Assert.Same(graph, result);
        Assert.Contains(problems, p => p.Contains("loop"));
        Assert.Contains(problems, p => p.Contains("cannot run inside a graph"));
    }

    [Fact]
    public void Layout_PutsEachNodeRightOfWhatFeedsIt_WithoutOverlaps()
    {
        var graph = new FluxGraph { Name = "g" };
        var a = graph.Add(NodeLibrary.Value(NodeKind.Number, "a"));
        var b = graph.Add(NodeLibrary.Value(NodeKind.Number, "b"));
        var e = graph.Add(new GraphNode { Kind = NodeKind.Expression, Text = "a + b" });
        e.EnsurePorts();
        var w = graph.Add(new GraphNode { Kind = NodeKind.Watch });
        w.EnsurePorts();
        graph.Connect(a.Id, "value", e.Id, "a");
        graph.Connect(b.Id, "value", e.Id, "b");
        graph.Connect(e.Id, "result", w.Id, "value");
        foreach (var n in graph.Nodes) { n.X = 500; n.Y = 500; }

        GraphLayout.Arrange(graph);

        Assert.Equal(a.X, b.X);
        Assert.True(e.X > a.X && w.X > e.X);
        Assert.True(b.Y >= a.Y + GraphLayout.Estimate(a).height);
        Assert.Equal(500, graph.Nodes.Min(n => n.X));
    }

    [Fact]
    public void Search_RanksTitles_AndDescribeGivesTypedPorts()
    {
        var found = NodeLibrary.Search(NodeLibrary.Entries, "move");
        Assert.Equal("Move", found[0].Title);
        var d = NodeLibrary.Describe(found[0]);
        Assert.Equal("modify_element", d["tool"]!.ToString());
        Assert.Contains("elementIds:ids", d["in"]!.Values<string>());
        Assert.Contains("added:ids", d["out"]!.Values<string>());
        Assert.Empty(NodeLibrary.Search(NodeLibrary.Entries, "zzzz"));
    }

    [Fact]
    public void ToolFedNoElements_IsNotRun()
    {
        var graph = new FluxGraph { Name = "g" };
        var find = graph.Add(NodeLibrary.ToolNode("ai_element_filter", @"{""category"":""OST_Doors""}"));
        var move = graph.Add(NodeLibrary.Entries.First(e => e.Title == "Move").Make());
        graph.Connect(find.Id, "ids", move.Id, "elementIds");
        var calls = new List<string>();
        var run = new GraphEvaluator((n, _) =>
        {
            calls.Add(n.Tool!);
            return new ToolOutcome { Success = true, Result = new JObject { ["elementIds"] = new JArray() } };
        }).Run(graph);
        Assert.True(run.Success);
        Assert.Equal(new[] { "ai_element_filter" }, calls);
        Assert.Contains("not run", run.Nodes[move.Id].Message);
    }

    [Fact]
    public void Formulas_TooDeepOrLong_AreRefused_NotCrashing()
    {
        Assert.Throws<FormatException>(() => FluxExpression.Parse(new string('(', 500) + "1" + new string(')', 500)));
        Assert.Throws<FormatException>(() => FluxExpression.Parse(new string('-', 500) + "1"));
        Assert.Throws<FormatException>(() => FluxExpression.Parse(string.Join("+", Enumerable.Repeat("1", 1500))));
        Assert.Equal(3, FluxExpression.Parse("((1 + 2))").Evaluate(new Dictionary<string, double>()));
    }

    [Fact]
    public void Preview_IsShort()
    {
        Assert.Equal("3 ids: 1, 2, 3", GraphEvaluator.Preview(new JArray(1, 2, 3), ids: true));
        Assert.Equal("6 items: 1, 2, 3, 4, …", GraphEvaluator.Preview(new JArray(1, 2, 3, 4, 5, 6)));
        Assert.Equal("(1000, 0, 2.5)", GraphEvaluator.Preview(new JObject { ["x"] = 1000, ["y"] = 0, ["z"] = 2.5 }));
        Assert.True(GraphEvaluator.Preview(new string('a', 300)).Length <= 80);
    }

    [Fact]
    public void LivePreview_OfAMoveOfExistingElements_ProposesOneCall_RunsNone()
    {
        var graph = new FluxGraph { Name = "g" };
        var pick = graph.Add(NodeLibrary.Entries.First(e => e.Title == "Pick elements").Make());
        pick.Ids = new List<long> { 41, 42 };
        var move = graph.Add(NodeLibrary.Entries.First(e => e.Title == "Move").Make());
        graph.Connect(pick.Id, "elements", move.Id, "elementIds");
        // Preview has no tool runner: a hundred previews move nothing (the old Live run moved
        // the elements again on every change).
        for (var i = 0; i < 100; i++)
        {
            var p = LivePreview.Propose(graph);
            Assert.Equal(1, p.Writes);
            Assert.Equal(new long[] { 41, 42 }, p.Calls.Single().Args["elementIds"]!.Values<long>());
        }
    }

    [Fact]
    public void Usage_PutsTheUsualSuggestionFirst_AndIsSaved()
    {
        var path = Path.Combine(Path.GetTempPath(), "rf-usage-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var usage = new NodeUsage(path);
            var tag = NodeLibrary.Entries.First(e => e.Title == "Tag");
            Assert.NotEqual("Tag", NodeLibrary.Suggest(NodeLibrary.Entries, PortType.Ids, true, usage.Count)[0].Entry.Title);
            for (var i = 0; i < 3; i++) usage.Bump(tag);
            Assert.Equal("Tag", NodeLibrary.Suggest(NodeLibrary.Entries, PortType.Ids, true, usage.Count)[0].Entry.Title);
            Assert.Equal(3, new NodeUsage(path).Count(tag));
        }
        finally { File.Delete(path); }
    }
}
