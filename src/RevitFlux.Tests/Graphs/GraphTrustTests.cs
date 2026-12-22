using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;
using Xunit;

namespace RevitFlux.Tests.Graphs;

/// <summary>A graph file from someone else cannot say a step is harmless when it is not.</summary>
public class GraphTrustTests
{
    private static FluxGraph File(string tool, string args) => FluxGraph.FromJson(
        "{\"format\":2,\"name\":\"x\",\"nodes\":[{\"id\":\"n1\",\"uid\":\"u-1\",\"kind\":\"tool\",\"tool\":\"" + tool +
        "\",\"reads\":true,\"args\":" + args + "}],\"wires\":[]}");

    private static ReconcilePlan Plan(Proposal p, ModelBinding binding) =>
        Reconciler.Plan(p, binding, "m", _ => new Reading(), (_, _) => null);

    [Theory]
    [InlineData("delete_element", "{\"elementIds\":[5]}", "Would delete: 1 call")]
    [InlineData("set_element_parameters", "{\"elementIds\":[5]}", "Would change: 1 call")]
    [InlineData("no_such_tool", "{}", "Would write files: 1 call")]
    public void AChangeMarkedAsARead_IsPreviewedAndPlannedAsAChange(string tool, string args, string message)
    {
        var graph = File(tool, args);
        Assert.False(graph.Nodes[0].Reads);
        Assert.DoesNotContain("\"reads\"", graph.ToJson());

        var proposal = LivePreview.Propose(graph);
        Assert.Equal(1, proposal.Writes);
        Assert.Equal(0, proposal.ReadsPending);
        Assert.Equal(message, proposal.Run.Nodes["n1"].Message);
        Assert.Equal(1, Plan(proposal, new ModelBinding()).Writes);
    }

    [Theory]
    [InlineData("delete_element", "{\"elementIds\":[5]}", "delete")]
    [InlineData("set_element_parameters", "{\"elementIds\":[5]}", "change")]
    [InlineData("create_sheet", "{}", "create")]
    public void ThePlan_NamesWhatACallDoes(string tool, string args, string count)
    {
        var summary = Plan(LivePreview.Propose(File(tool, args)), new ModelBinding()).Summary();
        foreach (var name in new[] { "create", "change", "delete" })
            Assert.Equal(name == count ? 1 : 0, summary[name]?.Value<int>() ?? 0);
    }

    [Fact]
    public void AHandWrittenToolNode_KeepsItsWires()
    {
        var graph = FluxGraph.FromJson(@"{""format"":2,""nodes"":[
            {""id"":""f"",""kind"":""tool"",""tool"":""ai_element_filter"",""reads"":true,""args"":{""filterCategory"":""OST_Walls""}},
            {""id"":""s"",""kind"":""tool"",""tool"":""set_element_parameters"",""args"":{""requests"":[{""elementId"":0,""parameterName"":""Comments"",""value"":""x""}]}}],
            ""wires"":[{""from"":""f"",""fromPort"":""ids"",""to"":""s"",""toPort"":""elementId""}]}");
        Assert.Empty(graph.DroppedWires);
        Assert.Single(graph.Wires);
    }

    private static FluxGraph FindThen(string tool, string args, string port, string find = "ai_element_filter") => FluxGraph.FromJson(
        "{\"format\":2,\"nodes\":[{\"id\":\"f\",\"uid\":\"u-f\",\"kind\":\"tool\",\"tool\":\"" + find + "\",\"reads\":true,\"args\":{\"filterCategory\":\"OST_Walls\"}}," +
        "{\"id\":\"s\",\"uid\":\"u-s\",\"kind\":\"tool\",\"tool\":\"" + tool + "\",\"args\":" + args + ",\"x\":400}]," +
        "\"wires\":[{\"from\":\"f\",\"fromPort\":\"ids\",\"to\":\"s\",\"toPort\":\"" + port + "\"}]}");

    private const string SetComments = "{\"requests\":[{\"elementId\":0,\"parameterName\":\"Comments\",\"value\":\"x\"}]}";

    private static ToolOutcome Found(params long[] ids) => new ToolOutcome
        { Success = true, Result = new JObject { ["elements"] = new JArray(ids.Select(i => new JObject { ["elementId"] = i })) } };

    [Fact]
    public void WhatAFindStepFeeds_IsInThePlan_AndTheReadRunsOnce()
    {
        var runs = 0;
        var binding = new ModelBinding();
        var proposal = Reconciler.ProposeBound(FindThen("set_element_parameters", SetComments, "elementId"), binding, _ => null,
            reads: new ReadCache(), read: c => { runs++; Assert.True(c.Reads); return Found(11, 12); });
        Assert.Equal(1, runs);
        Assert.Empty(proposal.Undecided);
        var plan = Plan(proposal, binding);
        Assert.Equal(2, plan.Writes);
        Assert.Equal(2, plan.Summary()["change"]!.Value<int>());
        Assert.Equal(new long[] { 11, 12 }, proposal.Calls.Where(c => !c.Reads).Select(c => c.ElementRefs.Single()));
    }

    [Fact]
    public void AFoundDelete_IsInThePlan()
    {
        var proposal = LivePreview.Propose(FindThen("delete_element", "{\"elementIds\":[1]}", "elementIds"), read: _ => Found(11, 12));
        Assert.Equal(1, Plan(proposal, new ModelBinding()).Summary()["delete"]!.Value<int>());
    }

    [Fact]
    public void AWriteAfterAReadThatWaits_IsNamed_NotHidden()
    {
        var graph = FindThen("set_element_parameters", SetComments, "elementId");
        var proposal = LivePreview.Propose(graph);
        Assert.Equal(new[] { "s" }, proposal.Undecided);
        var plan = Plan(proposal, new ModelBinding());
        Assert.Equal("s", plan.Summary()["decidedOnApply"]!.Single().ToString());
        // A find that found nothing decides: nothing to change, nothing left open.
        Assert.Empty(LivePreview.Propose(graph, read: _ => Found()).Undecided);
    }

    [Fact]
    public void AStepThatIsNotOnlyARead_NeverRunsInAPreview()
    {
        // load_selection reads, but also changes what is selected in Revit.
        var proposal = LivePreview.Propose(FindThen("set_element_parameters", SetComments, "elementId", "load_selection"),
            read: _ => throw new Xunit.Sdk.XunitException("ran"));
        Assert.Equal(1, proposal.ReadsPending);
        Assert.Equal(new[] { "s" }, proposal.Undecided);
        LivePreview.Propose(File("delete_element", "{\"elementIds\":[5]}"), read: _ => throw new Xunit.Sdk.XunitException("ran"));
    }

    [Fact]
    public void AFailedRead_BlocksThePlan() =>
        Assert.Contains("no such category", LivePreview.Propose(FindThen("set_element_parameters", SetComments, "elementId"),
            read: _ => ToolOutcome.Fail("no such category")).Blocked);

    [Fact]
    public void ElementsAGraphOnlyChanged_AreNeverDeletedByIt()
    {
        var graph = FindThen("set_element_parameters", SetComments, "elementId");
        Dictionary<string, JToken> Fields() => new() { ["Comments"] = "x" };
        var binding = new ModelBinding();
        var first = Plan(LivePreview.Propose(graph, read: _ => Found(11, 12)), binding);
        Reconciler.Commit(binding, first, first.Outputs.ToDictionary(o => o.Key,
            o => new List<BoundElement> { new() { UniqueId = o.Key, Fields = Fields() } }));
        Assert.All(binding.Outputs, r => Assert.False(r.Creates));
        Reading Mine(OutputRecord r) { var m = new Reading(); m.Elements.Add(Fields()); return m; }

        // Wall 12 is no longer found, and the new value cannot be predicted for wall 11.
        graph.Node("s")!.FindInput("value")!.Value = "y";
        var plan = Reconciler.Plan(LivePreview.Propose(graph, read: _ => Found(11)), binding, "m", Mine, (_, _) => null);
        var output = Assert.Single(plan.Outputs);
        Assert.False(output.DeletesOld);
        Assert.True(output.Writes);
        Assert.Equal(1, plan.Summary()["change"]!.Value<int>());
        Assert.Equal(0, plan.Summary()["recreate"]!.Value<int>() + plan.Summary()["remove"]!.Value<int>());
    }

    [Fact]
    public void ARealRead_StaysARead()
    {
        var graph = File("ai_element_filter", "{\"category\":\"Doors\"}");
        Assert.True(graph.Nodes[0].Reads);
        Assert.Contains("\"reads\": true", graph.ToJson());
        Assert.Equal(0, LivePreview.Propose(graph).Writes);
    }

    [Fact]
    public void AnExport_IsShownAsWritingFiles_AndRunsOnEveryApply()
    {
        var graph = File("export_schedule", "{\"scheduleId\":7,\"exportPath\":\"C:\\\\x.csv\"}");
        var proposal = LivePreview.Propose(graph);
        Assert.Equal("Would write files: 1 call", proposal.Run.Nodes["n1"].Message);
        Assert.Equal(1, proposal.Summary()["writesFiles"]!.Value<int>());

        var binding = new ModelBinding();
        var plan = Plan(proposal, binding);
        Assert.Equal(1, plan.Summary()["writesFiles"]!.Value<int>());
        // It made no element, so nothing is remembered and the next apply exports again.
        Reconciler.Commit(binding, plan, new Dictionary<string, List<BoundElement>>());
        Assert.Empty(binding.Outputs);
        Assert.Equal(1, Plan(LivePreview.Propose(graph), binding).Writes);
    }

    [Fact]
    public void ChangingTheToolOfAReadNode_EndsTheRead()
    {
        var node = NodeLibrary.ToolNode("ai_element_filter", "{}");
        Assert.True(node.Reads);
        node.Tool = "purge_unused";
        Assert.False(node.Reads);
    }

    [Fact]
    public void WiresFromAFalseRead_AreDroppedWithTheReason()
    {
        var graph = FluxGraph.FromJson(@"{""format"":2,""nodes"":[
            {""id"":""a"",""kind"":""tool"",""tool"":""delete_element"",""reads"":true,""args"":{}},
            {""id"":""b"",""kind"":""watch""}],
            ""wires"":[{""from"":""a"",""fromPort"":""ids"",""to"":""b"",""toPort"":""value""}]}");
        Assert.Empty(graph.Wires);
        Assert.Contains("outputs are added, modified, result", Assert.Single(graph.DroppedWires));
    }
}
