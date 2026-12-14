using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Threading;
using RevitFlux.Core.Tools;
using Xunit;

namespace RevitFlux.Tests.Session;

/// <summary>How confirmations are answered, counted and shown in the status panel.</summary>
public class ApprovalTests
{
    private sealed class Tool : ICortexTool
    {
        private readonly Func<CortexSession, CortexResult<object>> _run;
        public Tool(Func<CortexSession, CortexResult<object>> run) => _run = run;
        public string Name => "delete_element";
        public string Category => "Test";
        public bool RequiresDocument => false;
        public bool IsDynamic => false;
        public string Description => "";
        public CortexResult<object> Execute(JObject input, CortexSession session) => _run(session);
    }

    /// <summary>Runs one call the way the router does and returns its panel row.</summary>
    private static ActivityItem Call(CortexSession session, Func<CortexSession, CortexResult<object>> body)
    {
        var log = new ActivityLog();
        var item = log.Begin("delete_element");
        var queue = new ToolRequestQueue();
        ActivityLog.Ambient = item;
        ToolRequest request;
        try { request = queue.Enqueue(new Tool(body), new JObject(), session); }
        finally { ActivityLog.Ambient = null; }
        queue.Drain();
        log.End(item, request.Result!);
        return log.Snapshot().Recent[0];
    }

    [Fact]
    public void AutoMode_RaisesChangedOnce_AndCountsApprovals()
    {
        var session = new CortexSession(new SessionStore());
        var changes = new List<bool>();
        session.AutoModeChanged += changes.Add;

        session.AutoMode = true;
        session.AutoMode = true;
        session.RequestConfirmation("delete", 3);
        session.RequestConfirmation("purge", 1);
        Assert.Equal(2, session.AutoApproved);

        session.AutoMode = false;
        session.AutoMode = true;
        Assert.Equal(0, session.AutoApproved);
        Assert.Equal(new[] { true, false, true }, changes);
    }

    [Fact]
    public void CriticalConfirmation_StillAsksInAutoMode()
    {
        var asked = 0;
        var session = new CortexSession(new SessionStore())
        {
            AutoMode = true,
            CriticalConfirmAction = (_, _, _) => { asked++; return false; }
        };
        Assert.False(session.RequestConfirmation("save", 1, critical: true));
        Assert.Equal(1, asked);
        Assert.Equal(0, session.AutoApproved);
    }

    [Fact]
    public void Row_ShowsHowEachChangeWasApproved()
    {
        var session = new CortexSession(new SessionStore()) { ConfirmAction = (a, _, _) => a != "purge" };
        var row = Call(session, s =>
        {
            s.RequestConfirmation("delete", 2);
            s.RequestConfirmation("purge", 4);
            return CortexResult<object>.Ok(new JObject());
        });
        Assert.Equal(new[] { "You allowed: delete (2)", "You declined: purge (4)" }, row.Detail!.Approvals);
    }

    [Fact]
    public void Row_KeepsAllIds_WhileTheReplyIsCapped()
    {
        var added = Enumerable.Range(1, 40).Select(i => (long)i).ToArray();
        var session = new CortexSession(new SessionStore());
        var row = Call(session, _ =>
        {
            CallReport.Current!.AddChanges(added, new long[] { 99 }, new long[0]);
            return CortexResult<object>.Ok(new JObject());
        });
        Assert.Equal(40, row.Detail!.AddedCount);
        Assert.Equal(41, row.Detail.Selectable.Count);
    }

    [Fact]
    public void Row_HasNoDetail_WhenTheCallOnlyRead()
    {
        var row = Call(new CortexSession(new SessionStore()), _ => CortexResult<object>.Ok(new JObject()));
        Assert.Null(row.Detail);
    }

    [Fact]
    public void FailedRow_KeepsTheWholeMessage()
    {
        var message = "First line" + "\n" + new string('x', 300);
        var row = Call(new CortexSession(new SessionStore()),
            _ => CortexResult<object>.Fail(CortexErrorCode.InvalidInput, message));
        Assert.Equal("First line", row.Summary);
        Assert.Equal(message, row.Error);
    }
}
