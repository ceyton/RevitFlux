using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tasks;
using RevitFlux.Core.Threading;
using RevitFlux.Core.Tools;
using Xunit;

namespace RevitFlux.Tests.Tasks;

/// <summary>Milestone 2: a task is bound to the Revit, connection and open document it was asked in.</summary>
public class TaskScopeTests
{
    private sealed class Tool : ICortexTool
    {
        private readonly Func<CortexSession, CortexResult<object>> _run;
        public Tool(string name, Func<CortexSession, CortexResult<object>> run) { Name = name; _run = run; }
        public string Name { get; }
        public string Category => "Test";
        public bool RequiresDocument => false;
        public bool IsDynamic => false;
        public string Description => "";
        public CortexResult<object> Execute(JObject input, CortexSession session) => _run(session);
    }

    private static CortexSession Session(string doc = "doc-A")
    {
        var s = new CortexSession(new SessionStore()) { InstanceId = "revit-1", DocumentToken = doc, ModelIdentity = "unsaved:Project1" };
        return s;
    }

    [Fact]
    public void PendingApproval_IsRefused_AfterTheActiveDocumentSwitches()
    {
        var s = Session();
        // The dialog is open; meanwhile the user brings another model to the front.
        s.ConfirmAction = (_, _, _) => { s.DocumentToken = "doc-B"; return true; };
        Assert.False(s.RequestConfirmation("delete", 3));
    }

    [Fact]
    public void Approval_StillCounts_WhenTheDocumentStayed()
    {
        var s = Session();
        s.ConfirmAction = (_, _, _) => true;
        Assert.True(s.RequestConfirmation("delete", 3));
    }

    [Fact]
    public void CriticalApproval_IsRefused_AfterTheDocumentCloses()
    {
        var s = Session();
        s.CriticalConfirmAction = (_, _, _) => { s.DocumentToken = null; return true; };
        Assert.False(s.RequestConfirmation("purge", 3, critical: true));
    }

    [Fact]
    public void QueuedWrite_DoesNotRun_InAnotherModel()
    {
        var s = Session();
        var ran = false;
        var q = new ToolRequestQueue { IsWrite = _ => true };
        var r = q.Enqueue(new Tool("delete_element", _ => { ran = true; return CortexResult<object>.Ok("x"); }), new JObject(), s);
        s.DocumentToken = "doc-B"; // switched before Revit got to the call
        q.Drain();
        Assert.False(ran);
        Assert.False(r.Result!.Success);
        Assert.Contains("different model", r.Result.Error!.Message);
        Assert.Contains("Nothing was changed", r.Result.Error.Message);
    }

    [Fact]
    public void QueuedWrite_DoesNotRun_AfterReconnect()
    {
        var s = Session();
        var ran = false;
        var q = new ToolRequestQueue { IsWrite = _ => true };
        q.Enqueue(new Tool("w", _ => { ran = true; return CortexResult<object>.Ok("x"); }), new JObject(), s);
        s.BumpConnectionGeneration();
        q.Drain();
        Assert.False(ran);
    }

    [Fact]
    public void QueuedRead_StillRuns_AfterASwitch()
    {
        var s = Session();
        var q = new ToolRequestQueue { IsWrite = _ => false };
        var r = q.Enqueue(new Tool("get_project_info", _ => CortexResult<object>.Ok("x")), new JObject(), s);
        s.DocumentToken = "doc-B";
        q.Drain();
        Assert.True(r.Result!.Success);
    }

    [Fact]
    public void QueuedWrite_Runs_WhenOnlyTheRevisionMoved()
    {
        // Document scope only: other writes in the same model do not block the next one.
        var s = Session();
        var q = new ToolRequestQueue { IsWrite = _ => true };
        var r = q.Enqueue(new Tool("w", _ => CortexResult<object>.Ok("x")), new JObject(), s);
        s.BumpDocumentVersion();
        q.Drain();
        Assert.True(r.Result!.Success);
    }

    [Fact]
    public void SameTitle_DifferentOpenDocuments_GetDifferentTokens()
    {
        var table = new DocumentTokenTable();
        var a = new object();
        var copy = new object(); // a Save As copy or a second "Project1"
        Assert.NotEqual(table.TokenOf(a), table.TokenOf(copy));
        Assert.Equal(table.TokenOf(a), table.TokenOf(a));
    }

    [Fact]
    public void ReopenedDocument_NeverGetsItsOldToken()
    {
        var table = new DocumentTokenTable((x, y) => Equals(x, y));
        var first = table.TokenOf("C:/p/model.rvt");
        table.Closed("C:/p/model.rvt");
        Assert.Equal(0, table.Count);
        Assert.NotEqual(first, table.TokenOf("C:/p/model.rvt"));
    }

    [Fact]
    public void Drift_NamesEveryRelevantChange()
    {
        var a = new ScopeToken("r1", 1, "doc-A", "m", 5, viewId: 10, selectionDigest: "s1");
        Assert.Empty(a.Drift(a, ScopeDependency.Revision | ScopeDependency.View | ScopeDependency.Selection));
        var moved = a.With(revision: 6, viewId: 11, selectionDigest: "s2");
        var why = a.Drift(moved, ScopeDependency.Revision | ScopeDependency.View | ScopeDependency.Selection);
        Assert.Equal(new[] { "the model changed", "a different view is active", "the selection changed" }, why);
        // A plan that does not depend on the view ignores a view change.
        Assert.Empty(a.Drift(a.With(viewId: 99), ScopeDependency.Document));
        Assert.Equal(new[] { "no model is open" }, a.Drift(null, ScopeDependency.Document));
    }
}
