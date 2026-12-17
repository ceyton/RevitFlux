using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tasks;
using Xunit;

namespace RevitFlux.Tests.Tasks;

/// <summary>Milestone 2: settling a write whose outcome is unknown (write_outcomes).</summary>
public class OutcomeActionsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rf-outcomes-" + Guid.NewGuid().ToString("N"));
    private string File => Path.Combine(_dir, "outcomes.jsonl");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    /// <summary>A journal with one write that was dispatched and never finished (crash).</summary>
    private OutcomeJournal Crashed(string key = "k1")
    {
        new OutcomeJournal(File).Begin(key, "tag_elements", "a1", "doc-A", "c1", out _);
        return new OutcomeJournal(File);
    }

    private static CortexSession Session(OutcomeJournal j, Func<string, int, string?, bool?>? critical = null) =>
        new CortexSession(new SessionStore()) { DocumentToken = "doc-A", Journal = j, CriticalConfirmAction = critical };

    private static JObject Data(CortexResult<object> r)
    {
        Assert.True(r.Success, r.Error?.Message);
        return JObject.FromObject(r.Data!);
    }

    [Fact]
    public void List_ShowsUnknownWrites_WithWhatToDoNext()
    {
        var s = Session(Crashed());
        s.DocumentToken = "doc-7-1a2b3c4d"; // a new Revit session issues new tokens
        var d = Data(OutcomeActions.Execute(new JObject(), s));
        Assert.Equal(1, d["unresolved"]!.Value<int>());
        var e = d["entries"]![0]!;
        Assert.Equal("k1", e["key"]!.ToString());
        Assert.Equal("unknown", e["state"]!.ToString());
        Assert.Equal("tag_elements", e["tool"]!.ToString());
        // The write was asked in a model of an earlier session: never "this model".
        Assert.False(e["thisModel"]!.Value<bool>());
        Assert.Contains("reconcile", d["next"]!.ToString());
    }

    [Fact]
    public void List_All_IsCapped_AndSaysHowManyAreLeftOut()
    {
        var j = new OutcomeJournal(null);
        for (var i = 0; i < 5; i++)
        {
            j.Begin("k" + i, "t", "a", "doc-A", "c", out _);
            j.Finish("k" + i, OutcomeState.Committed);
        }
        var d = Data(OutcomeActions.Execute(new JObject { ["all"] = true, ["limit"] = 2 }, Session(j)));
        Assert.Equal(2, ((JArray)d["entries"]!).Count);
        Assert.Equal(3, d["entriesOmitted"]!.Value<int>());
        Assert.Equal(0, d["unresolved"]!.Value<int>());
        Assert.True(d["entries"]![0]!["thisModel"]!.Value<bool>());
    }

    [Fact]
    public void Reconcile_Committed_MakesTheKeyReplay_WithoutAskingTheUser()
    {
        var j = Crashed();
        var asked = 0;
        var s = Session(j, (_, _, _) => { asked++; return true; });
        var d = Data(OutcomeActions.Execute(new JObject
        {
            ["action"] = "reconcile", ["key"] = "k1", ["state"] = "committed", ["note"] = "4 tags found in Level 1"
        }, s));
        Assert.Equal("committed", d["state"]!.ToString());
        Assert.Equal(0, asked);
        Assert.Equal(JournalAdmission.Replay, j.Begin("k1", "tag_elements", "a1", "doc-A", "c2", out var e));
        Assert.Equal("Reconciled: 4 tags found in Level 1", e!.Summary);
    }

    [Fact]
    public void Reconcile_NotRun_AlwaysAsks_AndDeclinedLeavesItUnresolved()
    {
        var j = Crashed();
        var s = Session(j, (_, _, _) => false);
        s.AutoMode = true; // Auto mode never answers this one
        var r = OutcomeActions.Execute(new JObject
        {
            ["action"] = "reconcile", ["key"] = "k1", ["state"] = "notRun", ["note"] = "no new tags in the view"
        }, s);
        Assert.False(r.Success);
        Assert.Equal(CortexErrorCode.Cancelled, r.Error!.Code);
        Assert.Equal(JournalAdmission.Unresolved, j.Begin("k1", "tag_elements", "a1", "doc-A", "c2", out _));
    }

    [Fact]
    public void Reconcile_NotRun_Allowed_LetsTheSameKeyRunAgain()
    {
        var j = Crashed();
        string? question = null;
        var s = Session(j, (action, _, _) => { question = action; return true; });
        Data(OutcomeActions.Execute(new JObject
        {
            ["action"] = "reconcile", ["key"] = "k1", ["state"] = "notRun", ["note"] = "no new tags in the view"
        }, s));
        Assert.Contains("not done", question);
        Assert.Equal(JournalAdmission.Run, j.Begin("k1", "tag_elements", "a1", "doc-A", "c2", out _));
    }

    [Fact]
    public void Reconcile_NoDialog_IsRefused()
    {
        var j = Crashed();
        var r = OutcomeActions.Execute(new JObject
        {
            ["action"] = "reconcile", ["key"] = "k1", ["state"] = "notRun", ["note"] = "checked"
        }, Session(j));
        Assert.False(r.Success);
        Assert.Single(j.Unresolved());
    }

    [Theory]
    [InlineData("k1", "committed", "", "note is required")]
    [InlineData("k1", "maybe", "checked", "state must be")]
    [InlineData("nope", "committed", "checked", "No write with key")]
    [InlineData("", "committed", "checked", "key is required")]
    public void Reconcile_BadInput_ChangesNothing(string key, string state, string note, string message)
    {
        var j = Crashed();
        var r = OutcomeActions.Execute(new JObject
        {
            ["action"] = "reconcile", ["key"] = key, ["state"] = state, ["note"] = note
        }, Session(j, (_, _, _) => true));
        Assert.False(r.Success);
        Assert.Contains(message, r.Error!.Message);
        Assert.Single(j.Unresolved());
    }

    [Fact]
    public void Reconcile_RefusesSettledAndRunningWrites()
    {
        var j = new OutcomeJournal(null);
        j.Begin("done", "t", "a", "doc-A", "c", out _);
        j.Finish("done", OutcomeState.Committed);
        j.Begin("live", "t", "a", "doc-A", "c", out _); // running now
        var s = Session(j, (_, _, _) => true);
        var settled = OutcomeActions.Execute(new JObject { ["action"] = "reconcile", ["key"] = "done", ["state"] = "notRun", ["note"] = "x" }, s);
        var running = OutcomeActions.Execute(new JObject { ["action"] = "reconcile", ["key"] = "live", ["state"] = "notRun", ["note"] = "x" }, s);
        Assert.Contains("already settled", settled.Error!.Message);
        Assert.Contains("still running", running.Error!.Message);
        Assert.Equal(OutcomeState.Committed, j.Get("done")!.State);
        Assert.Equal(OutcomeState.Pending, j.Get("live")!.State);
    }

    [Fact]
    public void AFailedWrite_RunsAgain_WithTheSameKey()
    {
        var j = new OutcomeJournal(null);
        j.Begin("k1", "t", "a", "doc-A", "c1", out _);
        j.Finish("k1", OutcomeState.NotRun, "model switched");
        Assert.Equal(JournalAdmission.Run, j.Begin("k1", "t", "a", "doc-A", "c2", out _));
        Assert.Equal(OutcomeState.Pending, j.Get("k1")!.State);
        // Other arguments under the same key are still a conflict.
        j.Finish("k1", OutcomeState.NotRun);
        Assert.Equal(JournalAdmission.Conflict, j.Begin("k1", "t", "b", "doc-A", "c3", out _));
    }

    [Fact]
    public void AReconcileInOneRevit_IsNotUndone_ByAnotherThatStillHadItOpen()
    {
        new OutcomeJournal(File).Begin("k1", "t", "a", "doc-A", "c", out _);
        var revitA = new OutcomeJournal(File); // both see k1 as unknown
        var revitB = new OutcomeJournal(File);
        Assert.True(revitB.Reconcile("k1", OutcomeState.Committed, "found it"));
        // A writes something else: its stale "unknown" copy must not win.
        revitA.Begin("k2", "t", "a", "doc-A", "c", out _);
        revitA.Finish("k2", OutcomeState.Committed);
        Assert.Equal(OutcomeState.Committed, new OutcomeJournal(File).Get("k1")!.State);
        Assert.Equal(OutcomeState.Committed, revitA.Get("k1")!.State);
        Assert.Empty(revitA.Unresolved());
    }

    [Fact]
    public void UnknownAction_IsRefused()
    {
        var r = OutcomeActions.Execute(new JObject { ["action"] = "purge" }, Session(new OutcomeJournal(null)));
        Assert.False(r.Success);
        Assert.Contains("list or reconcile", r.Error!.Message);
    }
}
