using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;
using Xunit;

namespace RevitFlux.Tests.Graphs;

public class NodeLibraryTests
{
    [Fact]
    public void EveryEntry_MakesANodeWithPorts()
    {
        foreach (var entry in NodeLibrary.Entries)
        {
            var node = entry.Make();
            Assert.True(node.OutputNames().Count > 0 || node.Kind == NodeKind.Watch, entry.Title);
            if (node.Kind == NodeKind.Tool)
            {
                Assert.False(string.IsNullOrEmpty(node.Tool), entry.Title);
                Assert.Equal(NodeLibrary.ReadTools.Contains(node.Tool!), node.Reads);
                // A Revit action comes ready: its arguments are inputs on the node.
                if (node.Args!.Count > 0) Assert.NotEmpty(node.Inputs);
            }
        }
        Assert.Equal(NodeLibrary.Entries.Count, NodeLibrary.Entries.Select(e => e.Category + "/" + e.Title).Distinct().Count());
    }

    [Fact]
    public void Templates_KeepLengthsAsNumbers_AndIdListsAsIds()
    {
        var wall = NodeLibrary.Entries.First(e => e.Title == "Wall").Make();
        Assert.Equal(PortType.Number, wall.FindInput("height")!.Type);
        Assert.Equal(PortType.Point, wall.FindInput("p0")!.Type);
        var move = NodeLibrary.Entries.First(e => e.Title == "Move").Make();
        Assert.Equal(PortType.Ids, move.FindInput("elementIds")!.Type);
        Assert.Equal(PortType.Point, move.FindInput("translation")!.Type);
    }

    [Fact]
    public void Suggest_ElementsWire_OffersActionsOnElements_WiredToTheirIds()
    {
        var s = NodeLibrary.Suggest(NodeLibrary.Entries, PortType.Ids, fromOutput: true);
        var move = s.First(x => x.Entry.Title == "Move");
        Assert.Equal("elementIds", move.Port);
        // Exact fits (id lists) come before catch-alls like Watch.
        Assert.True(s.IndexOf(move) < s.FindIndex(x => x.Entry.Title == "Watch"));
        // A wall takes no elements.
        Assert.DoesNotContain(s, x => x.Entry.Title == "Wall");
        // Set parameter takes one id: a list runs it per element.
        Assert.Equal("elementId", s.First(x => x.Entry.Title == "Set parameter").Port);
    }

    [Fact]
    public void Suggest_IntoAPointInput_OffersPointMakers()
    {
        var s = NodeLibrary.Suggest(NodeLibrary.Entries, PortType.Point, fromOutput: false);
        Assert.Equal(NodeKind.Point, s[0].Entry.Sample.Kind);
        Assert.Equal("point", s[0].Port);
        Assert.DoesNotContain(s, x => x.Entry.Title == "Toggle");
    }

    [Theory]
    [InlineData(PortType.Ids, PortType.Ids, true)]
    [InlineData(PortType.Ids, PortType.Integer, true)]
    [InlineData(PortType.Ids, PortType.Number, false)]
    [InlineData(PortType.Number, PortType.Ids, true)]
    [InlineData(PortType.Point, PortType.Number, false)]
    [InlineData(PortType.Number, PortType.Text, true)]
    [InlineData(PortType.Ids, PortType.Text, false)]
    [InlineData(PortType.Any, PortType.Point, true)]
    public void Fits(PortType from, PortType to, bool fits) => Assert.Equal(fits, GraphNode.Fits(from, to));

    [Fact]
    public void FoundIds_ReadsIdFieldsAndTables_OncePerId()
    {
        var reply = JObject.Parse(@"{""elements"":[{""elementId"":11,""name"":""A""},{""elementId"":12}],
            ""table"":{""columns"":[""name"",""id""],""rows"":[[""x"",13],[""y"",11]]},
            ""more"":{""ids"":[14,15]},""count"":2,""levelId"":0}");
        Assert.Equal(new long[] { 11, 12, 13, 14, 15 }, GraphEvaluator.FoundIds(reply).Select(t => t.Value<long>()));
    }

    [Fact]
    public void ElementsNode_FeedsATool_AndAReadingToolOutputsWhatItFound()
    {
        var g = new FluxGraph();
        var picked = g.Add(new GraphNode { Kind = NodeKind.Elements, Ids = new List<long> { 7, 8 } });
        picked.EnsurePorts();
        var find = g.Add(NodeLibrary.ToolNode("get_element_parameters", @"{""elementIds"":[]}"));
        var tag = g.Add(NodeLibrary.ToolNode("tag_elements", @"{""elementIds"":[]}"));
        Assert.NotNull(g.Connect(picked.Id, "elements", find.Id, "elementIds"));
        Assert.NotNull(g.Connect(find.Id, "ids", tag.Id, "elementIds"));

        var calls = new List<(string tool, JObject args)>();
        var run = new GraphEvaluator((node, args) =>
        {
            calls.Add((node.Tool!, args));
            return node.Tool == "get_element_parameters"
                ? new ToolOutcome { Success = true, Result = JObject.Parse(@"{""elements"":[{""elementId"":7},{""elementId"":8}]}") }
                : new ToolOutcome { Success = true };
        }).Run(g);

        Assert.True(run.Success, run.Error);
        Assert.Equal(new long[] { 7, 8 }, calls[0].args["elementIds"]!.Select(t => t.Value<long>()));
        Assert.Equal(new long[] { 7, 8 }, calls[1].args["elementIds"]!.Select(t => t.Value<long>()));
        Assert.Equal("Found 2", run.Nodes[find.Id].Message);
        Assert.Equal(new[] { "ids", "related", "result" }, find.OutputNames());
    }

    [Fact]
    public void ElementsNode_SavesItsIds()
    {
        var g = new FluxGraph();
        g.Add(new GraphNode { Kind = NodeKind.Elements, Ids = new List<long> { 5 }, Text = "1 Walls" });
        var back = FluxGraph.FromJson(g.ToJson());
        Assert.Equal(new long[] { 5 }, back.Nodes[0].Ids);
        Assert.Equal("1 Walls", back.Nodes[0].Text);
    }
}
