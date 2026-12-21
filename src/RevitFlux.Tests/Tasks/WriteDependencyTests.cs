using Newtonsoft.Json.Linq;
using RevitFlux.Core.Execution;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tasks;
using RevitFlux.Core.Threading;
using RevitFlux.Core.Tools;
using Xunit;

namespace RevitFlux.Tests.Tasks;

/// <summary>Milestone 2 leftovers: a write runs only while what it depends on (selection, active
/// view, the revision it was planned against) is still as it was; batch calls and graph nodes
/// share one action contract.</summary>
public class WriteDependencyTests
{
    private sealed class Tool : ICortexTool
    {
        private readonly Func<JObject, CortexSession, CortexResult<object>> _run;
        public Tool(string name, Func<JObject, CortexSession, CortexResult<object>> run) { Name = name; _run = run; }
        public string Name { get; }
        public string Category => "Test";
        public bool RequiresDocument => false;
        public bool IsDynamic => false;
        public string Description => "";
        public CortexResult<object> Execute(JObject input, CortexSession session) => _run(input, session);
    }

    private static CortexSession Session() => new CortexSession(new SessionStore())
    {
        InstanceId = "revit-1", DocumentToken = "doc-A", ModelIdentity = "unsaved:Project1", ActiveViewId = 600
    };

    private static (ToolRequestQueue q, Func<bool> ran, ToolRequest r) Queue(CortexSession s, string tool, JObject args, Func<CortexSession, CortexResult<object>>? run = null)
    {
        var ran = false;
        var q = new ToolRequestQueue { IsWrite = _ => true };
        var r = q.Enqueue(new Tool(tool, (_, ss) => { ran = true; return run?.Invoke(ss) ?? CortexResult<object>.Ok(new JObject { ["done"] = true }); }), args, s);
        return (q, () => ran, r);
    }

    // ---- What a write depends on

    [Theory]
    [InlineData("tag_elements", "{}", ScopeDependency.Document | ScopeDependency.View)]
    [InlineData("tag_elements", "{\"viewId\": 600}", ScopeDependency.Document)]
    [InlineData("add_prefix_suffix", "{\"scope\": \"selection\"}", ScopeDependency.Document | ScopeDependency.Selection)]
    [InlineData("clear_parameter_values", "{\"scope\": \"active_view\"}", ScopeDependency.Document | ScopeDependency.View)]
    [InlineData("operate_element", "{\"action\": \"hide\", \"elementIds\": [1]}", ScopeDependency.Document | ScopeDependency.View)]
    [InlineData("operate_element", "{\"action\": \"select\", \"elementIds\": [1]}", ScopeDependency.Document)]
    [InlineData("operate_element", "{\"data\": {\"action\": \"hide\", \"elementIds\": [1]}}", ScopeDependency.Document | ScopeDependency.View)]
    [InlineData("operate_element", "{\"data\": {\"action\": \"hide\", \"elementIds\": [1], \"viewIds\": [5]}}", ScopeDependency.Document)]
    [InlineData("set_element_parameters", "{\"elementIds\": [1]}", ScopeDependency.Document)]
    public void DependenciesOf_NameWhatTheWriteActsOnImplicitly(string tool, string args, ScopeDependency expected) =>
        Assert.Equal(expected, ActionContract.DependenciesOf(tool, JObject.Parse(args)));

    [Fact]
    public void SelectionWrite_IsRefused_WhenTheSelectionChangedWhileItWaited()
    {
        var s = Session();
        var (q, ran, r) = Queue(s, "add_prefix_suffix", new JObject { ["scope"] = "selection", ["prefix"] = "A-", ["dryRun"] = false });
        s.BumpSelectionVersion(); // the user clicked something else
        q.Drain();
        Assert.False(ran());
        Assert.Contains("the selection changed", r.Result!.Error!.Message);
        Assert.Contains("Nothing was changed", r.Result.Error.Message);

        // Its preview (the default) still runs: it changes nothing.
        var s2 = Session();
        var (q2, ran2, _) = Queue(s2, "add_prefix_suffix", new JObject { ["scope"] = "selection", ["prefix"] = "A-" });
        s2.BumpSelectionVersion();
        q2.Drain();
        Assert.True(ran2());
    }

    [Fact]
    public void SelectionChange_DoesNotStopAWriteThatNamesItsElements()
    {
        var s = Session();
        var (q, ran, _) = Queue(s, "set_element_parameters", new JObject { ["elementIds"] = new JArray(1) });
        s.BumpSelectionVersion();
        q.Drain();
        Assert.True(ran());
    }

    [Fact]
    public void ActiveViewWrite_IsRefused_WhenAnotherViewWasActivated_ButNotWhenItNamesItsView()
    {
        var s = Session();
        var (q, ran, r) = Queue(s, "create_text_note", new JObject { ["text"] = "N" });
        s.ActiveViewId = 601;
        q.Drain();
        Assert.False(ran());
        Assert.Contains("a different view is active", r.Result!.Error!.Message);

        var s2 = Session();
        var (q2, ran2, _) = Queue(s2, "create_text_note", new JObject { ["text"] = "N", ["viewId"] = 600 });
        s2.ActiveViewId = 601;
        q2.Drain();
        Assert.True(ran2());
    }

    // ---- ifRevision

    [Fact]
    public void IfRevision_RunsOnlyAtThatRevision_AndTheToolNeverSeesIt()
    {
        var s = Session();
        s.BumpModelRevision(); // revision 1
        JObject? seen = null;
        var q = new ToolRequestQueue { IsWrite = _ => true };
        var ok = q.Enqueue(new Tool("set_element_parameters", (i, _) => { seen = i; return CortexResult<object>.Ok("x"); }),
            new JObject { ["elementIds"] = new JArray(1), ["ifRevision"] = 1 }, s);
        q.Drain();
        Assert.True(ok.Result!.Success);
        Assert.Null(seen!["ifRevision"]);

        var stale = q.Enqueue(new Tool("set_element_parameters", (_, _) => CortexResult<object>.Ok("x")),
            new JObject { ["elementIds"] = new JArray(1), ["ifRevision"] = 0 }, s);
        q.Drain();
        Assert.False(stale.Result!.Success);
        Assert.Equal(CortexErrorCode.PermissionDenied, stale.Result.Error!.Code);
        Assert.Contains("changed since revision 0 (now 1)", stale.Result.Error.Message);
        Assert.Contains("ifRevision 1", stale.Result.Error.Message);
    }

    [Fact]
    public void IfRevision_ThatIsNotANumber_IsRefusedAsInput()
    {
        var s = Session();
        var (q, ran, r) = Queue(s, "set_element_parameters", new JObject { ["ifRevision"] = "yesterday" });
        q.Drain();
        Assert.False(ran());
        Assert.Equal(CortexErrorCode.InvalidInput, r.Result!.Error!.Code);
    }

    [Fact]
    public void Preview_RunsWithAStaleRevision_AndDoesNotMoveIt()
    {
        var s = Session();
        s.BumpModelRevision();
        var inPreview = false;
        var (q, ran, r) = Queue(s, "delete_element", new JObject { ["elementIds"] = new JArray(1), ["dryRun"] = true, ["ifRevision"] = 0 },
            ss => { inPreview = ss.InPreview; return CortexResult<object>.Ok("preview"); });
        q.Drain();
        Assert.True(ran());
        Assert.True(inPreview); // the plugin's change watcher leaves the revision alone meanwhile
        Assert.False(s.InPreview);
        Assert.Equal(1, s.ModelRevision);
    }

    [Fact]
    public void AChange_ReportsTheNewRevision_ForTheNextWrite()
    {
        var s = Session();
        var (q, _, r) = Queue(s, "set_element_parameters", new JObject { ["elementIds"] = new JArray(1) }, ss =>
        {
            CallReport.Current!.AddChanges(Array.Empty<long>(), new long[] { 1 }, Array.Empty<long>());
            ss.BumpModelRevision();
            return CortexResult<object>.Ok(new JObject { ["done"] = true });
        });
        q.Drain();
        var data = JObject.FromObject(r.Result!.Data!);
        Assert.Equal(1, data["modelChanges"]!["revision"]!.Value<long>());
    }

    [Fact]
    public void Reads_AreNeverRefusedForDrift()
    {
        var s = Session();
        var ran = false;
        var q = new ToolRequestQueue { IsWrite = _ => false };
        q.Enqueue(new Tool("get_selected_elements", (_, _) => { ran = true; return CortexResult<object>.Ok("x"); }), new JObject { ["ifRevision"] = 99 }, s);
        s.BumpSelectionVersion();
        q.Drain();
        Assert.True(ran);
    }

    [Fact]
    public void ScopeToken_CarriesRevisionAndSelection()
    {
        var s = Session();
        var before = s.CurrentScope()!;
        s.BumpModelRevision();
        s.BumpSelectionVersion();
        var now = s.CurrentScope()!;
        Assert.Contains("the model changed", before.Drift(now, ScopeDependency.Revision));
        Assert.Contains("the selection changed", before.Drift(now, ScopeDependency.Selection));
        Assert.Empty(before.Drift(now, ScopeDependency.Document));
    }

    // ---- One contract for inline actions

    [Theory]
    [InlineData("send_code_to_revit", ActionOrigin.Batch, "cannot run inside a batch")]
    [InlineData("send_code_to_revit", ActionOrigin.Graph, "scripts cannot run inside a graph")]
    [InlineData("batch_execute", ActionOrigin.Graph, "cannot run inside a graph")]
    [InlineData("graph", ActionOrigin.Graph, "a graph cannot run another graph")]
    [InlineData("get_job_result", ActionOrigin.Batch, "cannot run inside a batch")]
    public void Blocked_IsTheSameRuleForBatchAndGraph(string tool, ActionOrigin origin, string message) =>
        Assert.Contains(message, ActionContract.Blocked(tool, new JObject(), origin));

    [Fact]
    public void Blocked_SaveInline_ButNotOtherDocumentActions_AndNothingForDirectCalls()
    {
        Assert.NotNull(ActionContract.Blocked("document", new JObject { ["action"] = "save" }, ActionOrigin.Batch));
        Assert.NotNull(ActionContract.Blocked("document", new JObject { ["action"] = "Save" }, ActionOrigin.Graph));
        Assert.Null(ActionContract.Blocked("document", new JObject { ["action"] = "select" }, ActionOrigin.Batch));
        Assert.Null(ActionContract.Blocked("send_code_to_revit", new JObject(), ActionOrigin.Call));
    }

    [Fact]
    public void Inline_AReplyThatSaysItFailed_IsAFailedStep_AndExceptionsAreFailures()
    {
        var s = Session();
        var saysFailed = new Tool("rename", (_, _) => CortexResult<object>.Ok(new JObject { ["success"] = false, ["error"] = "name taken", ["id"] = 5 }));
        var r = ActionContract.Execute(saysFailed, new JObject(), s);
        Assert.False(r.Success);
        Assert.Equal("name taken", r.Error!.Message);
        Assert.Equal(5, JToken.FromObject(r.Error.Context!["id"]).Value<int>());

        var throws = new Tool("boom", (_, _) => throw new InvalidOperationException("API said no"));
        var t = ActionContract.Execute(throws, new JObject(), s);
        Assert.Contains("boom failed: API said no", t.Error!.Message);

        var fine = new Tool("ok", (_, _) => CortexResult<object>.Ok(new JObject { ["results"] = new JArray(new JObject { ["success"] = false }) }));
        Assert.True(ActionContract.Execute(fine, new JObject(), s).Success); // per-item failures stay data
    }
}
