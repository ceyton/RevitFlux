using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Plugin;
using RevitFlux.Tests.Router;
using Xunit;

namespace RevitFlux.Tests.Tools;

/// <summary>
/// Milestone 1 regression: preview and apply are decided in one place, so no route can
/// turn a preview into a write or an apply into a silent preview.
/// </summary>
public class PreviewPolicyTests
{
    private static JObject A(string json) => JObject.Parse(json);

    [Fact]
    public void LevelNode_WithoutDryRun_IsAPreview_AndTheToolIsToldSoExplicitly()
    {
        var args = A(@"{""name"":""L2"",""elevation"":3000}");
        var d = PreviewPolicy.Normalize("create_level", args, readOnlyTool: false);
        Assert.Null(d.Error);
        Assert.Equal(CallMode.Preview, d.Mode);
        Assert.True(args["dryRun"]!.Value<bool>());
    }

    [Fact]
    public void LevelDelete_WithDryRun_IsHonouredAsAPreview()
    {
        var d = PreviewPolicy.Resolve("create_level", A(@"{""action"":""delete"",""name"":""L2"",""dryRun"":true}"), false);
        Assert.Null(d.Error);
        Assert.Equal(CallMode.Preview, d.Mode);
        Assert.True(d.Honoured);
    }

    [Fact]
    public void LevelDelete_WithoutDryRun_Applies_BackwardsCompatible()
    {
        var d = PreviewPolicy.Resolve("create_level", A(@"{""action"":""delete"",""name"":""L2""}"), false);
        Assert.Equal(CallMode.Apply, d.Mode);
    }

    [Theory]
    [InlineData(@"{""data"":{""action"":""delete"",""elementIds"":[1]},""dryRun"":true}")]
    [InlineData(@"{""data"":{""action"":""delete"",""elementIds"":[1],""dryRun"":true}}")]
    [InlineData(@"{""action"":""delete"",""elementIds"":[1],""dryRun"":true}")]
    public void OperateElementDelete_Alias_PreviewIsHonoured(string json)
    {
        var args = A(json);
        Assert.Equal("delete", PreviewPolicy.ActionOf("operate_element", args));
        var d = PreviewPolicy.Normalize("operate_element", args, false);
        // A dryRun inside "data" is not seen by the policy; the tool reads both places.
        if (args["data"]?["dryRun"] != null) Assert.True(args["data"]!["dryRun"]!.Value<bool>());
        else
        {
            Assert.Equal(CallMode.Preview, d.Mode);
            Assert.True(args["dryRun"]!.Value<bool>());
        }
        Assert.Null(d.Error);
    }

    [Theory]
    [InlineData("operate_element", @"{""data"":{""action"":""hide"",""elementIds"":[1]},""dryRun"":true}")]
    [InlineData("create_grid", @"{""xCount"":2,""dryRun"":true}")]
    [InlineData("view_sheet_sets", @"{""action"":""create"",""name"":""A"",""dryRun"":true}")]
    [InlineData("graph", @"{""action"":""run"",""name"":""x"",""dryRun"":true}")]
    public void PreviewOfAnActionThatCannotPreview_IsRefused_NeverRun(string tool, string json)
    {
        var d = PreviewPolicy.Resolve(tool, A(json), false);
        Assert.NotNull(d.Error);
        Assert.Contains("nothing was run", d.Error);
    }

    [Theory]
    [InlineData("maybe")]
    [InlineData("2")]
    public void InvalidDryRun_IsRefused(string value)
    {
        var args = new JObject { ["elementIds"] = new JArray(1), ["dryRun"] = value == "2" ? (JToken)2 : value };
        Assert.NotNull(PreviewPolicy.Resolve("delete_element", args, false).Error);
    }

    [Fact]
    public void ReadOnlyTools_AndReadActions_AreReads()
    {
        Assert.Equal(CallMode.Read, PreviewPolicy.Resolve("get_project_info", A(@"{""dryRun"":true}"), readOnlyTool: true).Mode);
        Assert.Equal(CallMode.Read, PreviewPolicy.Resolve("families", A(@"{""dryRun"":true}"), false).Mode);
        Assert.Equal(CallMode.Read, PreviewPolicy.Resolve("audit_model", A(@"{""action"":""learn""}"), false).Mode);
    }

    [Fact]
    public void EveryLibraryNode_InAGraphApply_IsNeverASilentPreview()
    {
        foreach (var entry in NodeLibrary.Entries.Where(e => e.Tool != null && !NodeLibrary.ReadTools.Contains(e.Tool!)))
        {
            var node = entry.Make();
            if (node.Kind != NodeKind.Tool || node.Reads) continue;
            var args = PreviewPolicy.ForMode(node.Tool!, node.Args ?? new JObject(), false, CallMode.Apply, out var error);
            Assert.Null(error);
            Assert.NotEqual(true, args["dryRun"]?.Value<bool>());
            if (PreviewPolicy.CanPreview(node.Tool!, PreviewPolicy.ActionOf(node.Tool!, args)))
                Assert.False(args["dryRun"]!.Value<bool>());
        }
    }

    [Fact]
    public void EveryLibraryNode_InAGraphPreview_PreviewsOrIsRefused()
    {
        foreach (var entry in NodeLibrary.Entries.Where(e => e.Tool != null && !NodeLibrary.ReadTools.Contains(e.Tool!)))
        {
            var node = entry.Make();
            if (node.Kind != NodeKind.Tool || node.Reads) continue;
            var args = PreviewPolicy.ForMode(node.Tool!, node.Args ?? new JObject(), false, CallMode.Preview, out var error);
            if (error == null) Assert.True(args["dryRun"]!.Value<bool>(), node.Tool);
        }
    }

    [Fact]
    public void DeleteNode_RecordedDryRunFalse_DoesNotDecideAGraphPreview()
    {
        var args = PreviewPolicy.ForMode("delete_element", A(@"{""elementIds"":[5],""dryRun"":false}"), false, CallMode.Preview, out var error);
        Assert.Null(error);
        Assert.True(args["dryRun"]!.Value<bool>());
    }

    private sealed class CountingTool : ICortexTool
    {
        public string Name { get; set; } = "create_grid";
        public string Category => "Test";
        public bool RequiresDocument => false;
        public bool IsDynamic => false;
        public string Description => "";
        public int Calls;
        public JObject? Seen;
        public CortexResult<object> Execute(JObject input, CortexSession session)
        {
            Calls++;
            Seen = input;
            return CortexResult<object>.Ok(new { ok = true });
        }
    }

    [Fact]
    public void Router_RefusesAPreviewTheToolCannotMake_AndNeverCallsIt()
    {
        var router = new CortexRouter(new CortexSession(new SessionStore()), new FakeAnalyzer());
        var tool = new CountingTool();
        router.RegisterTool(tool);
        var result = router.Route("create_grid", A(@"{""xCount"":2,""dryRun"":true}"));
        Assert.False(result.Success);
        Assert.Equal(0, tool.Calls);
    }

    [Fact]
    public void Router_TellsTheToolTheDecidedMode()
    {
        var router = new CortexRouter(new CortexSession(new SessionStore()), new FakeAnalyzer());
        var tool = new CountingTool { Name = "delete_element" };
        router.RegisterTool(tool);
        var result = router.Route("delete_element", A(@"{""elementIds"":[1]}"));
        Assert.True(result.Success);
        Assert.True(tool.Seen!["dryRun"]!.Value<bool>());
    }

    [Fact]
    public void Batch_RefusesAPreviewTheToolCannotMake_BeforeAnythingRuns()
    {
        var router = new CortexRouter(new CortexSession(new SessionStore()), new FakeAnalyzer());
        router.RegisterTool(new CountingTool());
        Assert.NotNull(router.BatchProblem("create_grid", A(@"{""dryRun"":true}"), out _));
        Assert.Null(router.BatchProblem("create_grid", A(@"{""xCount"":1}"), out _));
    }
}

public class TagFromExamplePolicyTests
{
    [Fact]
    public void TagElementsWithAnExample_PreviewsByDefault_AndHonoursDryRun()
    {
        var d = PreviewPolicy.Resolve("tag_elements", JObject.Parse(@"{""exampleTagId"":9001}"), false);
        Assert.Equal(CallMode.Preview, d.Mode);
        Assert.True(d.Honoured);
        var apply = PreviewPolicy.Resolve("tag_elements", JObject.Parse(@"{""exampleTagId"":9001,""dryRun"":false,""approve"":[3]}"), false);
        Assert.Equal(CallMode.Apply, apply.Mode);
        // Plain tagging cannot preview: refused rather than run.
        Assert.NotNull(PreviewPolicy.Resolve("tag_elements", JObject.Parse(@"{""elementIds"":[1],""dryRun"":true}"), false).Error);
    }
}
