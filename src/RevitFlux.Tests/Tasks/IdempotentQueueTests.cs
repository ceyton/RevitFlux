using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tasks;
using RevitFlux.Core.Threading;
using RevitFlux.Core.Tools;
using Xunit;

namespace RevitFlux.Tests.Tasks;

/// <summary>Milestone 2: a write sent twice with one idempotency key runs once.</summary>
public class IdempotentQueueTests
{
    private sealed class Tool : ICortexTool
    {
        private readonly Func<JObject, CortexResult<object>> _run;
        public Tool(string name, Func<JObject, CortexResult<object>> run) { Name = name; _run = run; }
        public string Name { get; }
        public string Category => "Test";
        public bool RequiresDocument => false;
        public bool IsDynamic => false;
        public string Description => "";
        public CortexResult<object> Execute(JObject input, CortexSession session) => _run(input);
    }

    private static CortexSession Session(OutcomeJournal journal) =>
        new CortexSession(new SessionStore()) { InstanceId = "r1", DocumentToken = "doc-A", Journal = journal };

    private static CortexResult<object> Run(ToolRequestQueue q, ICortexTool tool, JObject args, CortexSession s)
    {
        var r = q.Enqueue(tool, args, s);
        q.Drain();
        return r.Result!;
    }

    [Fact]
    public void SameKey_Twice_WritesOnce_AndReplaysTheFirstOutcome()
    {
        var writes = 0;
        var tool = new Tool("set_element_parameters", a =>
        {
            Assert.Null(a["idempotencyKey"]); // the tool never sees the key
            writes++;
            return CortexResult<object>.Ok(new JObject { ["created"] = 1, ["summary"] = "Level L4" });
        });
        var s = Session(new OutcomeJournal(null));
        var q = new ToolRequestQueue { IsWrite = _ => true };
        var first = Run(q, tool, new JObject { ["name"] = "L4", ["idempotencyKey"] = "k1" }, s);
        var second = Run(q, tool, new JObject { ["name"] = "L4", ["idempotencyKey"] = "k1" }, s);
        Assert.True(first.Success);
        Assert.True(second.Success);
        Assert.Equal(1, writes);
        var data = JObject.FromObject(second.Data!);
        Assert.True(data["replayed"]!.Value<bool>());
        Assert.Equal("Committed", data["outcome"]!.ToString());
        Assert.Equal("Level L4", data["summary"]!.ToString());
    }

    [Fact]
    public void ArgumentOrder_DoesNotMatter_ButDifferentArguments_Conflict()
    {
        var writes = 0;
        var tool = new Tool("w", _ => { writes++; return CortexResult<object>.Ok("ok"); });
        var s = Session(new OutcomeJournal(null));
        var q = new ToolRequestQueue { IsWrite = _ => true };
        Run(q, tool, new JObject { ["a"] = 1, ["b"] = 2, ["idempotencyKey"] = "k" }, s);
        Assert.True(Run(q, tool, new JObject { ["b"] = 2, ["a"] = 1, ["idempotencyKey"] = "k" }, s).Success);
        var conflict = Run(q, tool, new JObject { ["a"] = 9, ["idempotencyKey"] = "k" }, s);
        Assert.False(conflict.Success);
        Assert.Contains("other arguments", conflict.Error!.Message);
        Assert.Equal(1, writes);
    }

    [Fact]
    public void UnknownEarlierOutcome_IsNeverRetriedBlindly()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rf-q-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(dir, "o.jsonl");
        try
        {
            // Revit stopped after dispatch, before the outcome was written.
            new OutcomeJournal(file).Begin("k", "w", "x", "doc-A", "j1", out _);
            var writes = 0;
            var s = Session(new OutcomeJournal(file));
            var q = new ToolRequestQueue { IsWrite = _ => true };
            var r = Run(q, new Tool("w", _ => { writes++; return CortexResult<object>.Ok("ok"); }), new JObject { ["idempotencyKey"] = "k" }, s);
            Assert.False(r.Success);
            Assert.Contains("no known outcome", r.Error!.Message);
            Assert.Equal(0, writes);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void FailedWrite_IsRecordedAsNotRun_AndPartialBatchAsPartial()
    {
        var j = new OutcomeJournal(null);
        var s = Session(j);
        var q = new ToolRequestQueue { IsWrite = _ => true };
        Run(q, new Tool("w", _ => CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "bad")), new JObject { ["idempotencyKey"] = "f" }, s);
        Assert.Equal(OutcomeState.NotRun, j.Get("f")!.State);
        Run(q, new Tool("batch_execute", _ => CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, "step 2 failed",
            context: new Dictionary<string, object> { ["committed"] = new List<int> { 0 } })), new JObject { ["idempotencyKey"] = "p" }, s);
        Assert.Equal(OutcomeState.Partial, j.Get("p")!.State);
    }

    [Fact]
    public void ReadsAndPreviews_AreNotJournaled()
    {
        var j = new OutcomeJournal(null);
        var s = Session(j);
        var q = new ToolRequestQueue { IsWrite = r => r.Tool.Name != "get_project_info" };
        Run(q, new Tool("get_project_info", _ => CortexResult<object>.Ok("x")), new JObject { ["idempotencyKey"] = "r" }, s);
        Run(q, new Tool("delete_element", _ => CortexResult<object>.Ok("x")), new JObject { ["dryRun"] = true, ["idempotencyKey"] = "d" }, s);
        Assert.Null(j.Get("r"));
        Assert.Null(j.Get("d"));
    }

    [Fact]
    public void ScopeIsCheckedBeforeTheJournal_SoAWrongModelLeavesNoEntry()
    {
        var j = new OutcomeJournal(null);
        var s = Session(j);
        var q = new ToolRequestQueue { IsWrite = _ => true };
        var r = q.Enqueue(new Tool("w", _ => CortexResult<object>.Ok("x")), new JObject { ["idempotencyKey"] = "k" }, s);
        s.DocumentToken = "doc-B";
        q.Drain();
        Assert.False(r.Result!.Success);
        Assert.Null(j.Get("k"));
    }
}
