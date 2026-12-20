using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;
using Xunit;

namespace RevitFlux.Tests.Graphs;

public class LivePreviewTests
{
    /// <summary>height slider -> a wall-making call; a find call that reads.</summary>
    internal static FluxGraph Walls(double height = 3000, int count = 1)
    {
        var g = new FluxGraph { Name = "Walls" };
        g.Add(new GraphNode { Id = "h", Kind = NodeKind.Number, Name = "height", Value = height, X = 0 });
        g.Add(new GraphNode { Id = "xs", Kind = NodeKind.Series, X = 0, Y = 200 });
        g.Node("xs")!.EnsurePorts();
        g.Node("xs")!.FindInput("count")!.Value = count;
        g.Add(new GraphNode
        {
            Id = "w", Kind = NodeKind.Tool, Tool = "create_line_based_element", X = 300,
            Args = JObject.Parse("{\"data\":[{\"category\":\"OST_Walls\",\"height\":3000,\"x\":0}]}"),
            Inputs =
            {
                new GraphInput { Name = "height", Type = PortType.Number, Path = "data[0].height", Value = 3000 },
                new GraphInput { Name = "x", Type = PortType.Number, Path = "data[0].x", Value = 0 }
            }
        });
        g.Connect("h", "value", "w", "height");
        g.Connect("xs", "list", "w", "x");
        g.Repair();
        return g;
    }

    [Fact]
    public void Preview_RecordsCalls_NeverRunsATool_PlaceholderIdsFlowOn()
    {
        var g = Walls(count: 3);
        g.Add(new GraphNode
        {
            Id = "c", Kind = NodeKind.Tool, Tool = "set_element_parameters", X = 600,
            Args = new JObject(), Inputs = { new GraphInput { Name = "elementIds", Type = PortType.Ids, Path = "elementIds" } }
        });
        g.Connect("w", "added", "c", "elementIds");
        var p = LivePreview.Propose(g);
        Assert.Null(p.Blocked);
        Assert.Equal(4, p.Calls.Count);
        Assert.Equal(3, p.Calls.Count(c => c.Creates));
        var set = p.Calls.Single(c => c.Tool == "set_element_parameters");
        Assert.Equal(new long[] { -1, -2, -3 }, set.Args["elementIds"]!.Values<long>());
        Assert.All(set.Args["elementIds"]!.Values<long>(), id => Assert.True(LivePreview.IsPlaceholder(id)));
        Assert.StartsWith("Would add: 3 calls", p.Run.Nodes["w"].Message);
        Assert.Equal(4, p.Writes);
    }

    [Fact]
    public void ArgsDigest_IgnoresPropertyOrderAndWholeFloats()
    {
        Assert.Equal(ArgsDigest.Of(JObject.Parse("{\"a\":1,\"b\":{\"x\":2.0,\"y\":3}}")), ArgsDigest.Of(JObject.Parse("{\"b\":{\"y\":3,\"x\":2},\"a\":1.0}")));
        Assert.NotEqual(ArgsDigest.Of(JObject.Parse("{\"a\":1}")), ArgsDigest.Of(JObject.Parse("{\"a\":1.5}")));
    }

    [Fact]
    public void Reads_ComeFromCache_OnlyForTheSameRevision()
    {
        var g = new FluxGraph();
        g.Add(new GraphNode { Id = "f", Kind = NodeKind.Tool, Tool = "find_untagged_elements", Reads = true, Args = JObject.Parse("{\"category\":\"Doors\"}") });
        g.Repair();
        var cache = new ReadCache();
        var first = LivePreview.Propose(g, reads: cache, modelRevision: 7);
        Assert.Equal(1, first.ReadsPending);
        var call = first.Calls.Single();
        cache.Put(call.NodeUid, call.Digest, 7, JObject.Parse("{\"rows\":[{\"id\":11},{\"id\":12}]}"));
        var hit = LivePreview.Propose(g, reads: cache, modelRevision: 7);
        Assert.Equal(1, hit.ReadsFromCache);
        Assert.Equal(new long[] { 11, 12 }, hit.Run.Nodes["f"].Outputs["ids"].Values<long>());
        var moved = LivePreview.Propose(g, reads: cache, modelRevision: 8);
        Assert.Equal(0, moved.ReadsFromCache);
        Assert.Equal(0, moved.Writes);
    }

    [Fact]
    public void HundredSliderMoves_TwoPreviews_LatestShown_ZeroWrites_ThenOneApplyCall()
    {
        var queue = new List<Action>();
        var shown = new List<Proposal>();
        var computed = 0;
        var scheduler = new LivePreviewScheduler(
            (graph, generation) => { computed++; return LivePreview.Propose(graph, generation: generation); },
            shown.Add,
            a => { queue.Add(a); return Task.CompletedTask; });

        var g = Walls();
        for (var i = 1; i <= 100; i++)
        {
            g.Node("h")!.Value = 3000 + i * 10;
            scheduler.Request(g.Clone());
        }
        Assert.True(scheduler.IsStale);
        // The first request is running; 99 later ones collapse into the newest.
        while (queue.Count > 0) { var next = queue[0]; queue.RemoveAt(0); next(); }

        Assert.Equal(2, computed);
        Assert.Equal(1, scheduler.Superseded);
        var latest = Assert.Single(shown);
        Assert.False(scheduler.IsStale);
        Assert.Equal(4000, latest.Calls.Single().Args["data"]![0]!["height"]!.Value<double>());

        // Apply is the one model operation: one tool call with the last value.
        var calls = new List<JObject>();
        var run = new GraphEvaluator((_, args) => { calls.Add(args); return new ToolOutcome { Success = true }; }).Run(g);
        Assert.True(run.Success);
        Assert.Equal(4000, Assert.Single(calls)["data"]![0]!["height"]!.Value<double>());
    }

    [Fact]
    public void Scheduler_CancelDropsTheRunningResult()
    {
        var queue = new List<Action>();
        var shown = new List<Proposal>();
        var s = new LivePreviewScheduler((g, gen) => LivePreview.Propose(g, generation: gen), shown.Add, a => { queue.Add(a); return Task.CompletedTask; });
        s.Request(Walls());
        s.Cancel();
        queue.Single()();
        Assert.Empty(shown);
        Assert.Null(s.Latest);
    }

    [Fact]
    public void Scheduler_ComputeFailure_IsAProposalThatBlocksApply()
    {
        var shown = new List<Proposal>();
        var s = new LivePreviewScheduler((_, gen) => throw new InvalidOperationException("boom"), shown.Add, a => { a(); return Task.CompletedTask; });
        s.Request(Walls());
        Assert.Contains("boom", Assert.Single(shown).Blocked);
    }
}

public class WorkflowBindingTests
{
    private const string Model = "path:C:\\m\\a.rvt";

    /// <summary>A pretend model: uniqueId -> fields. A created wall takes height and x from its call.</summary>
    private sealed class FakeModel
    {
        public Dictionary<string, Dictionary<string, JToken>> Elements { get; } = new();
        private int _next;
        public int Writes;

        public Dictionary<string, JToken> FieldsOf(ProposedCall call) => new()
        {
            ["height"] = call.Args["data"]![0]!["height"]!.DeepClone(),
            ["x"] = call.Args["data"]![0]!["x"]!.DeepClone(),
            ["comments"] = ""
        };

        public Reading? Read(OutputRecord record)
        {
            var r = new Reading();
            foreach (var e in record.Elements)
                r.Elements.Add(Elements.TryGetValue(e.UniqueId, out var f) ? new Dictionary<string, JToken>(f) : null);
            return r;
        }

        /// <summary>Does what the plan says, as the add-in would, and returns what it made.</summary>
        public Dictionary<string, List<BoundElement>> Apply(ReconcilePlan plan)
        {
            var made = new Dictionary<string, List<BoundElement>>();
            foreach (var o in plan.Outputs.Where(o => o.Writes))
            {
                Writes++;
                switch (o.Action)
                {
                    case OutputAction.Remove:
                        foreach (var e in o.Record!.Elements) Elements.Remove(e.UniqueId);
                        break;
                    case OutputAction.Update:
                        foreach (var f in o.Fields.Where(f => f.Writes != null))
                            Elements[o.Record!.Elements[f.Element].UniqueId][f.Field] = f.Writes!.DeepClone();
                        break;
                    default:
                        if (o.Record != null) foreach (var e in o.Record.Elements) Elements.Remove(e.UniqueId);
                        var uid = "e" + ++_next;
                        Elements[uid] = FieldsOf(o.Call!);
                        made[o.Key] = new List<BoundElement> { new() { UniqueId = uid, Fields = new Dictionary<string, JToken>(Elements[uid]) } };
                        break;
                }
            }
            return made;
        }
    }

    private static ReconcilePlan Plan(FluxGraph g, ModelBinding binding, FakeModel model) =>
        Reconciler.Plan(LivePreview.Propose(g), binding, Model, model.Read,
            (call, record) => new List<Dictionary<string, JToken>> { model.FieldsOf(call) });

    private static ReconcilePlan ApplyOnce(FluxGraph g, ModelBinding binding, FakeModel model)
    {
        var plan = Plan(g, binding, model);
        Reconciler.Commit(binding, plan, model.Apply(plan));
        return plan;
    }

    [Fact]
    public void SecondRun_Unchanged_ZeroWrites()
    {
        var g = LivePreviewTests.Walls(count: 3);
        var binding = new ModelBinding();
        var model = new FakeModel();
        var first = ApplyOnce(g, binding, model);
        Assert.Equal(3, first.Outputs.Count(o => o.Action == OutputAction.Create));
        Assert.Equal(1, binding.Version);
        var again = Plan(g, binding, model);
        Assert.Equal(0, again.Writes);
        Assert.All(again.Outputs, o => Assert.Equal(OutputAction.Unchanged, o.Action));
    }

    [Fact]
    public void Rename_Reorder_ManualEdit_OnlyTheGenuineConflictIsShown()
    {
        var g = LivePreviewTests.Walls(count: 3);
        var binding = new ModelBinding();
        var model = new FakeModel();
        ApplyOnce(g, binding, model);
        var uids = binding.Outputs.Select(o => o.Elements[0].UniqueId).ToList();

        // Rename the graph and re-order the items (x = 2000, 1000, 0 instead of 0, 1000, 2000).
        g.Name = "Renamed walls";
        var series = g.Node("xs")!;
        series.FindInput("start")!.Value = 2000;
        series.FindInput("step")!.Value = -1000;
        // Change one output by hand.
        model.Elements[uids[1]]["height"] = 3500;

        var plan = Plan(g, binding, model);
        Assert.Equal(0, plan.Writes);
        Assert.Empty(plan.Unresolved);
        Assert.Equal(1, plan.Outputs.Sum(o => o.Fields.Count(f => f.Outcome == FieldOutcome.KeepManual)));
        // Every output kept its element: matched by its arguments, not by position.
        Assert.Equal(uids.OrderBy(u => u), plan.Outputs.Select(o => o.Record!.Elements[0].UniqueId).OrderBy(u => u));

        // Now the graph changes height for all: the hand-edited one is the only conflict.
        g.Node("h")!.Value = 4000;
        plan = Plan(g, binding, model);
        var conflict = Assert.Single(plan.Unresolved);
        Assert.Equal("height", Assert.Single(conflict.Conflicts).Field);
        Assert.Equal(uids[1], conflict.Record!.Elements[0].UniqueId);
        Assert.Equal(2, plan.Writes);
        var summary = plan.Summary();
        Assert.Equal(3500, summary["conflicts"]![0]!["fields"]![0]!["mine"]!.Value<double>());
        plan.Display = (_, f, v) => f.Field + " " + v + " mm";
        Assert.Equal("height 3500 mm", plan.Summary()["conflicts"]![0]!["fields"]![0]!["mine"]!.ToString());

        // Keep mine: written elsewhere, kept here, and not asked again for the same proposal.
        Assert.True(plan.Resolve(conflict.Key, "height", ConflictChoice.KeepMine));
        Reconciler.Commit(binding, plan, model.Apply(plan));
        Assert.Equal(3500, model.Elements[uids[1]]["height"].Value<double>());
        Assert.Equal(4000, model.Elements[uids[0]]["height"].Value<double>());
        var next = Plan(g, binding, model);
        Assert.Empty(next.Unresolved);
        Assert.Equal(0, next.Writes);
        // A different proposal asks again.
        g.Node("h")!.Value = 4200;
        Assert.Single(Plan(g, binding, model).Unresolved);
    }

    [Fact]
    public void AdoptAsRule_HoldsTheValue_ApplyProposed_Writes_Detach_LeavesAlone()
    {
        var g = LivePreviewTests.Walls(count: 2);
        var binding = new ModelBinding();
        var model = new FakeModel();
        ApplyOnce(g, binding, model);
        var a = binding.Outputs[0].Elements[0].UniqueId;
        var b = binding.Outputs[1].Elements[0].UniqueId;
        model.Elements[a]["height"] = 3300;
        model.Elements[b]["height"] = 3400;
        g.Node("h")!.Value = 5000;
        var plan = Plan(g, binding, model);
        var ka = plan.Outputs.Single(o => o.Record!.Elements[0].UniqueId == a).Key;
        var kb = plan.Outputs.Single(o => o.Record!.Elements[0].UniqueId == b).Key;
        plan.Resolve(ka, "height", ConflictChoice.AdoptAsRule);
        plan.Resolve(kb, "height", ConflictChoice.ApplyProposed);
        Assert.Empty(plan.Unresolved);
        Reconciler.Commit(binding, plan, model.Apply(plan));
        Assert.Equal(3300, model.Elements[a]["height"].Value<double>());
        Assert.Equal(5000, model.Elements[b]["height"].Value<double>());

        // The rule holds against later graph values, and is enforced when edited by hand.
        g.Node("h")!.Value = 6000;
        plan = Plan(g, binding, model);
        Assert.Empty(plan.Unresolved);
        Assert.DoesNotContain(plan.Outputs.Single(o => o.Key == ka).Fields, f => f.Writes != null);

        plan.Resolve(ka, null, ConflictChoice.Detach);
        Reconciler.Commit(binding, plan, model.Apply(plan));
        Assert.Contains(ka, binding.Detached);
        g.Node("h")!.Value = 7000;
        plan = Plan(g, binding, model);
        Assert.Equal(OutputAction.Detached, plan.Outputs.Single(o => o.Key == ka).Action);
        Assert.False(plan.Outputs.Single(o => o.Key == ka).Writes);
    }

    [Fact]
    public void DeletedByHand_IsMissing_NotRecreated_FewerItems_AsksBeforeRemovingEdited()
    {
        var g = LivePreviewTests.Walls(count: 3);
        var binding = new ModelBinding();
        var model = new FakeModel();
        ApplyOnce(g, binding, model);
        model.Elements.Remove(binding.Outputs[0].Elements[0].UniqueId);
        var plan = Plan(g, binding, model);
        Assert.Equal(OutputAction.Missing, Assert.Single(plan.Outputs, o => o.Action == OutputAction.Missing).Action);
        Assert.Equal(0, plan.Writes);

        // Two items instead of three: the third output goes; edited by hand, it asks first.
        g.Node("xs")!.FindInput("count")!.Value = 2;
        var third = binding.Outputs.Single(o => o.Index == 2).Elements[0].UniqueId;
        model.Elements[third]["comments"] = "checked";
        plan = Plan(g, binding, model);
        var remove = Assert.Single(plan.Outputs, o => o.Action == OutputAction.Remove);
        Assert.True(remove.HasManualEdits);
        Assert.Contains(remove, plan.Unresolved);
    }

    [Fact]
    public void BindingStore_RoundTrips_ApartFromTheGraph()
    {
        var store = new BindingStore(Path.Combine(Path.GetTempPath(), "rf-bind-" + Guid.NewGuid().ToString("N")));
        var b = store.Load("wf-abc");
        Assert.Empty(b.Models);
        var m = b.For(Model);
        m.Outputs.Add(new OutputRecord { NodeUid = "u-1", Digest = "d", Elements = { new BoundElement { UniqueId = "x", Fields = { ["height"] = 3000 } } } });
        m.Version = 4;
        store.Save(b);
        var back = store.Load("wf-abc");
        Assert.Equal(4, back.Models[Model].Version);
        Assert.Equal(3000, back.Models[Model].Outputs[0].Elements[0].Fields["height"].Value<double>());
    }
}

public class ModelGuardTests
{
    private const string Legacy = @"{""name"":""Old"",""nodes"":[
        {""id"":""n1"",""kind"":""tool"",""tool"":""set_element_parameters"",""x"":0,""y"":0,
         ""args"":{""elementIds"":[345678],""parameters"":{""Comments"":""A""}},""inputs"":[]}],""wires"":[]}";

    [Fact]
    public void LegacyGraph_WithIds_NeverRunsSilently_BindingTiesItToOneModel()
    {
        var g = FluxGraph.FromJson(Legacy);
        Assert.Equal(1, g.LoadedFormat);
        Assert.Equal(FluxGraph.Version, g.Format);
        Assert.Contains("n1.elementIds", ModelGuard.IdsHeld(g));
        var problem = ModelGuard.Problem(g, "path:C:\\b.rvt");
        Assert.Contains("older graph", problem);
        Assert.Contains("bindModel", problem);

        ModelGuard.Bind(g, "path:C:\\a.rvt");
        Assert.Null(ModelGuard.Problem(g, "path:C:\\a.rvt"));
        Assert.Contains("another model (a.rvt)", ModelGuard.Problem(g, "path:C:\\b.rvt"));
    }

    [Fact]
    public void UnsavedModels_WithOneTitle_AreDifferent_AndTheFirstSaveKeepsWhatWasMade()
    {
        var first = ModelKey.Unsaved("Project1", "doc-1-aa");
        var second = ModelKey.Unsaved("Project1", "doc-1-bb");
        var file = new WorkflowBinding();
        file.For(first, "doc-1-aa").Outputs.Add(new OutputRecord());
        Assert.Empty(file.For(second, "doc-1-bb").Outputs);
        // Saved: the same open document now has a path.
        Assert.Single(file.For("path:C:\\a.rvt", "doc-1-aa").Outputs);
        Assert.DoesNotContain(first, file.Models.Keys);

        var g = FluxGraph.FromJson(Legacy);
        ModelGuard.Bind(g, first);
        Assert.Contains("another model (Project1)", ModelGuard.Problem(g, second));
        Assert.False(ModelGuard.FollowSave(g, "path:C:\\b.rvt", "doc-1-bb"));
        Assert.True(ModelGuard.FollowSave(g, "path:C:\\a.rvt", "doc-1-aa"));
        Assert.Null(ModelGuard.Problem(g, "path:C:\\a.rvt"));

        // Records of unsaved models that closed long ago are dropped; saved models stay.
        file.Models[second].AppliedUtc = DateTime.UtcNow.AddDays(-40);
        file.Models["path:C:\\a.rvt"].AppliedUtc = DateTime.UtcNow.AddDays(-40);
        file.For("path:C:\\c.rvt");
        Assert.DoesNotContain(second, file.Models.Keys);
        Assert.Contains("path:C:\\a.rvt", file.Models.Keys);
    }

    [Fact]
    public void GraphWithoutIds_RunsAnywhere_PickedElements_BelongToTheirModel()
    {
        var g = LivePreviewTests.Walls();
        Assert.Null(ModelGuard.Problem(g, "path:C:\\b.rvt"));
        g.Add(new GraphNode { Id = "p", Kind = NodeKind.Elements, Ids = new List<long> { 5 }, Model = "path:C:\\a.rvt" });
        Assert.Null(ModelGuard.Problem(g, "path:C:\\a.rvt"));
        Assert.Contains("picked in another model", ModelGuard.Problem(g, "path:C:\\b.rvt"));
    }

    [Fact]
    public void WiredIdInputs_AreNotHeldIds()
    {
        var g = LivePreviewTests.Walls();
        g.Add(new GraphNode { Id = "c", Kind = NodeKind.Tool, Tool = "set_element_parameters", Args = JObject.Parse("{\"elementIds\":[1,2]}"),
            Inputs = { new GraphInput { Name = "elementIds", Type = PortType.Ids, Path = "elementIds", Value = new JArray(1, 2) } } });
        Assert.NotEmpty(ModelGuard.IdsHeld(g));
        g.Connect("w", "added", "c", "elementIds");
        Assert.Empty(ModelGuard.IdsHeld(g));
    }

    [Fact]
    public void Store_UpgradesOnce_KeepsOriginal_IdsStayStable()
    {
        var folder = Path.Combine(Path.GetTempPath(), "rf-graphs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Old" + GraphStore.Extension), Legacy);
        var store = new GraphStore(folder);
        var first = store.Load("Old")!;
        Assert.Contains("Upgraded", store.MigrationNote);
        Assert.True(File.Exists(Path.Combine(folder, "Old" + GraphStore.Extension + ".v1")));
        var second = store.Load("Old")!;
        Assert.Equal(first.WorkflowId, second.WorkflowId);
        Assert.Equal(first.Nodes[0].Uid, second.Nodes[0].Uid);
        // Still an older graph as far as the model is concerned: it was never bound.
        Assert.NotNull(ModelGuard.Problem(second, "path:C:\\a.rvt"));
        Assert.Equal(Legacy, File.ReadAllText(Path.Combine(folder, "Old" + GraphStore.Extension + ".v1")));
    }

    [Fact]
    public void Store_GraphBuiltInMemory_KeepsOneWorkflowId_AndRevision()
    {
        // Host test 2026-12-17: graph create saved no workflowId, so every load invented one:
        // each apply made new elements and every edit was refused as changed.
        var folder = Path.Combine(Path.GetTempPath(), "rf-graphs-" + Guid.NewGuid().ToString("N"));
        var store = new GraphStore(folder);
        var made = new FluxGraph { Name = "Made" };
        made.Add(new GraphNode { Id = "n1", Kind = NodeKind.Number, Value = 3000 });
        made.WorkflowId = null;
        made.Nodes[0].Uid = null;
        store.Save(made);
        var first = store.Load("Made")!;
        var second = store.Load("Made")!;
        Assert.False(string.IsNullOrEmpty(first.WorkflowId));
        Assert.Equal(first.WorkflowId, second.WorkflowId);
        Assert.Equal(GraphRevision.Of(first), GraphRevision.Of(second));

        // A file 0.3.0 already wrote without the id keeps the one its first load gives it.
        var o = JObject.Parse(File.ReadAllText(store.PathFor("Made")));
        o.Remove("workflowId");
        File.WriteAllText(store.PathFor("Old 030"), o.ToString());
        var a = store.Load("Old 030")!;
        var b = store.Load("Old 030")!;
        Assert.Equal(a.WorkflowId, b.WorkflowId);
        Assert.Equal(GraphRevision.Of(a), GraphRevision.Of(b));
    }

    [Fact]
    public void Revision_IgnoresLayout_FollowsDefinition()
    {
        var g = LivePreviewTests.Walls();
        var r = GraphRevision.Of(g);
        g.Node("w")!.X += 500;
        g.Description = "notes";
        Assert.Equal(r, GraphRevision.Of(g));
        g.Node("h")!.Value = 3100;
        Assert.NotEqual(r, GraphRevision.Of(g));
    }

    [Fact]
    public void CopiedNodes_GetNewUids()
    {
        var g = LivePreviewTests.Walls();
        var copy = Newtonsoft.Json.JsonConvert.DeserializeObject<GraphNode>(Newtonsoft.Json.JsonConvert.SerializeObject(g.Node("w")))!;
        copy.Id = "";
        g.Add(copy);
        Assert.Equal(g.Nodes.Count, g.Nodes.Select(n => n.Uid).Distinct().Count());
    }
}

public class BoundChainTests
{
    /// <summary>A wall, then a tag hosted on the wall the first call made.</summary>
    private static FluxGraph WallAndTag()
    {
        var g = new FluxGraph { Name = "Tagged" };
        g.Add(new GraphNode
        {
            Id = "w", Kind = NodeKind.Tool, Tool = "create_line_based_element",
            Args = JObject.Parse("{\"data\":[{\"height\":3000}]}"),
            Inputs = { new GraphInput { Name = "height", Type = PortType.Number, Path = "data[0].height", Value = 3000 } }
        });
        g.Add(new GraphNode
        {
            Id = "t", Kind = NodeKind.Tool, Tool = "tag_elements", X = 300,
            Args = new JObject(), Inputs = { new GraphInput { Name = "elementId", Type = PortType.Integer, Path = "elementId" } }
        });
        g.Connect("w", "added", "t", "elementId");
        g.Repair();
        return g;
    }

    [Fact]
    public void KeptOutputs_StandInForPlaceholders_SoWhatFollowsKeepsItsOutputToo()
    {
        var g = WallAndTag();
        var wallUid = g.Node("w")!.Uid!;
        var tagUid = g.Node("t")!.Uid!;
        var first = LivePreview.Propose(g);
        var binding = new ModelBinding
        {
            Outputs =
            {
                new OutputRecord { NodeUid = wallUid, Digest = first.Calls[0].Digest, Creates = true, Elements = { new BoundElement { UniqueId = "W1" } } },
                new OutputRecord { NodeUid = tagUid, Refs = "500", Digest = "x", Creates = true, Elements = { new BoundElement { UniqueId = "T1" } } }
            }
        };
        var ids = new Dictionary<string, long> { ["W1"] = 500, ["T1"] = 600 };
        var p = Reconciler.ProposeBound(g, binding, r => r.Elements.Select(e => ids[e.UniqueId]).ToList());
        var tag = p.Calls.Single(c => c.Tool == "tag_elements");
        Assert.Equal(500, tag.Args["elementId"]!.Value<long>());
        Assert.Equal(new long[] { 500 }, tag.ElementRefs);
        var matches = Reconciler.Match(p.Calls, binding.Outputs);
        Assert.Equal("T1", matches[tag].Elements[0].UniqueId);

        // Without the binding the tag is about a placeholder: a new output.
        var fresh = LivePreview.Propose(g);
        Assert.True(LivePreview.IsPlaceholder(fresh.Calls.Single(c => c.Tool == "tag_elements").Args["elementId"]!.Value<long>()));
    }

    [Fact]
    public void RecordedCalls_TieTheGraphToTheirModel_TwoModels_RunNowhere()
    {
        var g = new FluxGraph();
        var a = new RecordedCall("set_element_parameters", JObject.Parse("{\"elementIds\":[7],\"parameters\":{\"Comments\":\"x\"}}"), DateTime.UtcNow, modified: new long[] { 7 }) { Model = "path:C:\\a.rvt" };
        GraphBuilder.AddCalls(g, new[] { a }, 0, 0);
        Assert.Equal("path:C:\\a.rvt", g.RecordedIn);
        Assert.Null(ModelGuard.Problem(g, "path:C:\\a.rvt"));
        var b = new RecordedCall("set_element_parameters", JObject.Parse("{\"elementIds\":[9],\"parameters\":{\"Comments\":\"y\"}}"), DateTime.UtcNow, modified: new long[] { 9 }) { Model = "path:C:\\b.rvt" };
        GraphBuilder.AddCalls(g, new[] { b }, 0, 0);
        Assert.Equal(GraphBuilder.MixedModels, g.RecordedIn);
        Assert.NotNull(ModelGuard.Problem(g, "path:C:\\a.rvt"));
        Assert.NotNull(ModelGuard.Problem(g, "path:C:\\b.rvt"));
    }

    [Fact]
    public void TrialRuns_DeclineConfirmations_WithoutAsking()
    {
        var session = new RevitFlux.Core.Session.CortexSession(new RevitFlux.Core.Session.SessionStore());
        var asked = 0;
        session.ConfirmAction = (_, _, _) => { asked++; return true; };
        session.DeclineConfirmations = true;
        Assert.False(session.RequestConfirmation("delete", 3));
        session.DeclineConfirmations = false;
        Assert.True(session.RequestConfirmation("delete", 3));
        Assert.Equal(1, asked);
    }

    [Fact]
    public void ScratchReport_CollectsTheTrial_ThenTheCallsReportIsBack()
    {
        var call = RevitFlux.Core.Session.CallReport.Begin();
        try
        {
            using (RevitFlux.Core.Session.CallReport.Scratch(out var scratch))
            {
                Assert.Same(scratch, RevitFlux.Core.Session.CallReport.Current);
                using var step = scratch.BeginStep();
                RevitFlux.Core.Session.CallReport.Current!.AddChanges(new long[] { 5 }, Array.Empty<long>(), Array.Empty<long>());
                Assert.Equal(new long[] { 5 }, step.Added);
            }
            Assert.Same(call, RevitFlux.Core.Session.CallReport.Current);
            Assert.False(call.HasChanges);
        }
        finally { RevitFlux.Core.Session.CallReport.End(); }
    }
}

public class LivePreviewSpeedTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _out;
    public LivePreviewSpeedTests(Xunit.Abstractions.ITestOutputHelper output) => _out = output;

    [Fact]
    public void FiveHundredCalls_PreviewAndPlan_StayInteractive()
    {
        var g = LivePreviewTests.Walls(count: 500);
        LivePreview.Propose(g); // warm
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var p = LivePreview.Propose(g);
        var propose = clock.Elapsed.TotalMilliseconds;
        Assert.Equal(500, p.Calls.Count);

        var binding = new ModelBinding();
        foreach (var c in p.Calls)
            binding.Outputs.Add(new OutputRecord { NodeUid = c.NodeUid, Digest = c.Digest, Index = c.Index, Creates = true,
                Elements = { new BoundElement { UniqueId = "e" + c.Index, Fields = { ["height"] = 3000, ["x"] = c.Index * 1000 } } } });
        clock.Restart();
        var bound = Reconciler.ProposeBound(g, binding, r => new List<long> { 1000 + r.Index });
        var plan = Reconciler.Plan(bound, binding, "m", r => new Reading { Elements = { new Dictionary<string, JToken>(r.Elements[0].Fields) } }, (_, _) => null);
        var planMs = clock.Elapsed.TotalMilliseconds;
        Assert.Equal(0, plan.Writes);
        _out.WriteLine($"propose 500 calls: {propose:0.0} ms; bound proposal + plan: {planMs:0.0} ms");
        Assert.True(propose < 500, $"propose took {propose} ms");
    }
}

public class MutedOutputTests
{
    [Fact]
    public void ANodeSwitchedOff_KeepsWhatItMade_NothingRemoved()
    {
        var g = LivePreviewTests.Walls(count: 2);
        var p = LivePreview.Propose(g);
        var binding = new ModelBinding();
        foreach (var c in p.Calls)
            binding.Outputs.Add(new OutputRecord { NodeUid = c.NodeUid, Digest = c.Digest, Index = c.Index, Creates = true, Elements = { new BoundElement { UniqueId = "e" + c.Index } } });
        var off = LivePreview.Propose(g, new HashSet<string> { "w" });
        Assert.Empty(off.Calls);
        Reading Read(OutputRecord r) => new() { Elements = { new Dictionary<string, JToken>() } };
        var removing = Reconciler.Plan(off, binding, "m", Read, (_, _) => null);
        Assert.Equal(2, removing.Outputs.Count(o => o.Action == OutputAction.Remove));
        var kept = Reconciler.Plan(off, binding, "m", Read, (_, _) => null, new HashSet<string> { g.Node("w")!.Uid! });
        Assert.Equal(0, kept.Writes);
        Reconciler.Commit(binding, kept, new Dictionary<string, List<BoundElement>>());
        Assert.Equal(2, binding.Outputs.Count);
    }
}
