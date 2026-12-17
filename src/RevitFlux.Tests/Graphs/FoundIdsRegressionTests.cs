using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;
using Xunit;

namespace RevitFlux.Tests.Graphs;

/// <summary>
/// Milestone 1 regression: a reading node's matched-elements port must carry only the
/// elements that matched, never ids of related records nested inside them (a door's level).
/// </summary>
public class FoundIdsRegressionTests
{
    private const string DoorReply = @"{""elements"":[{""elementId"":101,""name"":""Door"",
        ""typeId"":555,""level"":{""elementId"":30,""name"":""L1""}}],""count"":1}";

    [Fact]
    public void NestedLevelId_IsNotAMatchedElement()
    {
        var reply = JObject.Parse(DoorReply);
        Assert.Equal(new long[] { 101 }, GraphEvaluator.FoundIds(reply).Select(t => t.Value<long>()));
    }

    [Fact]
    public void NestedLevelId_GoesToTheRelatedPort()
    {
        var reply = JObject.Parse(DoorReply);
        Assert.Equal(new long[] { 30 }, GraphEvaluator.RelatedIds(reply).Select(t => t.Value<long>()));
    }

    [Fact]
    public void ReadingNode_HasSeparateRelatedOutput_AndADownstreamEditGetsOnlyTheDoor()
    {
        var g = new FluxGraph();
        var find = g.Add(NodeLibrary.ToolNode("ai_element_filter", @"{""category"":""Doors""}"));
        find.Reads = true;
        var edit = g.Add(NodeLibrary.ToolNode("set_element_parameters", @"{""elementIds"":[],""parameterName"":""Comments"",""value"":""x""}"));
        edit.X = find.X + 400;
        Assert.Contains("related", find.OutputNames());
        Assert.NotNull(g.Connect(find.Id, "ids", edit.Id, "elementIds"));

        var editedIds = new List<long>();
        var run = new GraphEvaluator((node, args) =>
        {
            if (node.Id == find.Id) return new ToolOutcome { Success = true, Result = JObject.Parse(DoorReply) };
            editedIds.AddRange(((JArray)args["elementIds"]!).Select(t => t.Value<long>()));
            return new ToolOutcome { Success = true };
        }).Run(g);

        Assert.True(run.Success, run.Error);
        Assert.Equal(new long[] { 101 }, editedIds);
        Assert.Equal(new long[] { 30 }, run.Nodes[find.Id].Outputs["related"].Select(t => t.Value<long>()));
    }

    [Fact]
    public void LargeIds_KeepEveryDigit()
    {
        // Above 2^53 a double cannot hold every integer: 9007199254740993 would become ...992.
        const long big = 9007199254740993L;
        var reply = JObject.Parse(@"{""elements"":[{""elementId"":" + big + "}]}");
        Assert.Equal(big, GraphEvaluator.FoundIds(reply).Single().Value<long>());

        var g = new FluxGraph();
        var picked = g.Add(new GraphNode { Kind = NodeKind.Elements, Ids = new List<long> { big } });
        picked.EnsurePorts();
        var edit = g.Add(NodeLibrary.ToolNode("set_element_parameters", @"{""elementIds"":[]}"));
        edit.X = 400;
        Assert.NotNull(g.Connect(picked.Id, "elements", edit.Id, "elementIds"));
        long got = 0;
        new GraphEvaluator((node, args) =>
        {
            got = args["elementIds"]![0]!.Value<long>();
            return new ToolOutcome { Success = true };
        }).Run(g);
        Assert.Equal(big, got);
    }

    [Fact]
    public void TopLevelIdLists_AndTables_StillCount()
    {
        var reply = JObject.Parse(@"{""elementIds"":[5,6],""table"":{""columns"":[""id"",""levelId""],""rows"":[[7,30]]}}");
        Assert.Equal(new long[] { 5, 6, 7 }, GraphEvaluator.FoundIds(reply).Select(t => t.Value<long>()));
    }
}
