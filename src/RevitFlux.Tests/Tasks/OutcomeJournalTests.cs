using Newtonsoft.Json.Linq;
using RevitFlux.Core.Tasks;
using Xunit;

namespace RevitFlux.Tests.Tasks;

/// <summary>Milestone 2: idempotency keys, unknown outcomes after a crash, bounded storage.</summary>
public class OutcomeJournalTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rf-journal-" + Guid.NewGuid().ToString("N"));
    private string File => Path.Combine(_dir, "outcomes.jsonl");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void SameKey_SentTwice_ReplaysInsteadOfWritingAgain()
    {
        var j = new OutcomeJournal(File);
        Assert.Equal(JournalAdmission.Run, j.Begin("k1", "tag_elements", "a1", "doc-A", "c1", out _));
        j.Finish("k1", OutcomeState.Committed, "4 tags", new JObject { ["created"] = 4 });
        Assert.Equal(JournalAdmission.Replay, j.Begin("k1", "tag_elements", "a1", "doc-A", "c2", out var e));
        Assert.Equal(4, e!.Result!["created"]!.Value<int>());
    }

    [Fact]
    public void SameKey_DifferentArguments_IsAConflict()
    {
        var j = new OutcomeJournal(null);
        j.Begin("k1", "tag_elements", "a1", "doc-A", "c1", out _);
        j.Finish("k1", OutcomeState.Committed);
        Assert.Equal(JournalAdmission.Conflict, j.Begin("k1", "tag_elements", "a2", "doc-A", "c2", out _));
    }

    [Fact]
    public void CrashBetweenDispatchAndBookkeeping_IsUnknown_UntilReconciled()
    {
        var j = new OutcomeJournal(File);
        j.Begin("k1", "tag_elements", "a1", "doc-A", "c1", out _);
        // The process dies here: no Finish.
        var reopened = new OutcomeJournal(File);
        var e = reopened.Get("k1")!;
        Assert.Equal(OutcomeState.Unknown, e.State);
        Assert.Single(reopened.Unresolved());
        // Never blindly retried.
        Assert.Equal(JournalAdmission.Unresolved, reopened.Begin("k1", "tag_elements", "a1", "doc-A", "c2", out _));
        Assert.True(reopened.Reconcile("k1", OutcomeState.Committed, "4 tags found in the view"));
        Assert.Equal(JournalAdmission.Replay, reopened.Begin("k1", "tag_elements", "a1", "doc-A", "c3", out _));
        Assert.Throws<ArgumentException>(() => reopened.Reconcile("k1", OutcomeState.Unknown, "x"));
    }

    [Fact]
    public void TornLastLine_IsSkipped()
    {
        var j = new OutcomeJournal(File);
        j.Begin("k1", "t", "a", "d", "c", out _);
        j.Finish("k1", OutcomeState.Committed);
        System.IO.File.AppendAllText(File, "{\"key\":\"k2\",\"too");
        var reopened = new OutcomeJournal(File);
        Assert.NotNull(reopened.Get("k1"));
        Assert.Null(reopened.Get("k2"));
    }

    [Fact]
    public void TwoProcesses_SharingTheFile_KeepEachOthersEntries()
    {
        var revit2024 = new OutcomeJournal(File);
        var revit2026 = new OutcomeJournal(File);
        revit2024.Begin("a", "t", "x", "doc-1", "c", out _);
        revit2026.Begin("b", "t", "x", "doc-2", "c", out _);
        revit2024.Finish("a", OutcomeState.Committed);
        var reopened = new OutcomeJournal(File);
        Assert.NotNull(reopened.Get("a"));
        Assert.NotNull(reopened.Get("b"));
        // A key the other process recorded is seen before running it again.
        Assert.Equal(JournalAdmission.Unresolved, revit2024.Begin("b", "t", "x", "doc-2", "c", out _));
    }

    [Fact]
    public void Storage_IsBounded_ButUnresolvedEntriesStay()
    {
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var j = new OutcomeJournal(null, () => now);
        j.Begin("stuck", "t", "a", "d", "c", out _); // never finished
        for (var i = 0; i < OutcomeJournal.MaxEntries + 20; i++)
        {
            now = now.AddSeconds(1);
            j.Begin("k" + i, "t", "a", "d", "c", out _);
            j.Finish("k" + i, OutcomeState.Committed);
        }
        Assert.NotNull(j.Get("stuck"));
        Assert.Null(j.Get("k0"));
        now = now.AddDays(15);
        j.Begin("late", "t", "a", "d", "c", out _);
        Assert.Null(j.Get("k" + (OutcomeJournal.MaxEntries + 19)));
        Assert.NotNull(j.Get("stuck"));
    }

    [Fact]
    public void LargeResults_AreCompacted()
    {
        var j = new OutcomeJournal(null);
        j.Begin("k", "t", "a", "d", "c", out _);
        j.Finish("k", OutcomeState.Committed, null, new JValue(new string('x', 10000)));
        Assert.True(j.Get("k")!.Result!.ToString().Length < 4100);
    }
}
