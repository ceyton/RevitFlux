using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Threading;
using RevitFlux.Core.Tools;
using Xunit;

namespace RevitFlux.Tests.Session;

public class CallReportTests
{
    private static JObject Json(CallReport r)
    {
        var o = new JObject();
        r.WriteTo(o);
        return o;
    }

    [Fact]
    public void NothingHappened_WritesNothing()
    {
        var r = new CallReport();
        Assert.True(r.IsEmpty);
        Assert.Empty(Json(r).Properties());
    }

    [Fact]
    public void Changes_AreNetOverTheCall()
    {
        var r = new CallReport();
        r.AddChanges(new long[] { 1, 2, 3 }, new long[] { 10 }, new long[0]);
        // 1 modified after being added stays added; 2 added then deleted disappears.
        r.AddChanges(new long[0], new long[] { 1, 11 }, new long[] { 2, 20 });
        var c = (JObject)Json(r)["modelChanges"]!;
        Assert.Equal(2, c["added"]!.Value<int>());
        Assert.Equal(new long[] { 1, 3 }, c["addedIds"]!.Values<long>());
        Assert.Equal(2, c["modified"]!.Value<int>());
        Assert.Equal(1, c["deleted"]!.Value<int>());
        Assert.Equal(new long[] { 20 }, c["deletedIds"]!.Values<long>());
    }

    [Fact]
    public void Paused_TrialRunIsNotCounted()
    {
        var r = new CallReport();
        using (r.Pause())
        {
            // A delete probe: committed, then rolled back without matching events.
            r.AddChanges(new long[0], new long[] { 10, 11, 12 }, new long[] { 5 });
            Assert.False(r.AddWarning("def", "Walls overlap", new long[] { 10 }));
        }
        Assert.True(r.IsEmpty);
        r.AddChanges(new long[0], new long[] { 10 }, new long[] { 5 });
        Assert.Equal(1, Json(r)["modelChanges"]!["deleted"]!.Value<int>());
    }

    [Fact]
    public void RolledBackGroup_CancelsItsChanges()
    {
        var r = new CallReport();
        r.AddChanges(new long[] { 1 }, new long[] { 10 }, new long[] { 5 });
        // Rollback: the added element goes, the deleted one returns, the modified one is restored.
        r.UndoChanges(new long[] { 5 }, new long[] { 10 }, new long[] { 1 });
        Assert.True(r.IsEmpty);
    }

    [Fact]
    public void Verify_DropsWhatAGroupRollbackUndid()
    {
        var r = new CallReport();
        // A dry run deleted 1 and 2 and added 3 inside a group, then rolled the group back.
        r.AddChanges(new long[] { 3 }, new long[] { 4 }, new long[] { 1, 2 });
        var model = new HashSet<long> { 1, 2, 4 };
        r.Verify(model.Contains);
        var c = (JObject)Json(r)["modelChanges"]!;
        Assert.Null(c["added"]);
        Assert.Null(c["deleted"]);
        Assert.Equal(1, c["modified"]!.Value<int>());
    }

    [Fact]
    public void IdLists_AreCapped_CountsAreNot()
    {
        var r = new CallReport();
        r.AddChanges(Enumerable.Range(1, 25).Select(i => (long)i), new long[0], new long[0]);
        var c = (JObject)Json(r)["modelChanges"]!;
        Assert.Equal(25, c["added"]!.Value<int>());
        Assert.Equal(CallReport.MaxIds, c["addedIds"]!.Count());
    }

    [Fact]
    public void Warnings_GroupByText_AndSkipRepeats()
    {
        var r = new CallReport();
        r.SetBaseline(new KeyValuePair<string, IEnumerable<long>>[0]);
        Assert.True(r.AddWarning("overlap", "Walls overlap.", new long[] { 1, 2 }));
        Assert.True(r.AddWarning("overlap", "Walls overlap.", new long[] { 3, 4 }));
        // The same warning posted again by a later transaction of the call.
        Assert.False(r.AddWarning("overlap", "Walls overlap.", new long[] { 2, 1 }));
        var w = (JArray)Json(r)["revitWarnings"]!;
        Assert.Single(w);
        Assert.Equal(2, w[0]["count"]!.Value<int>());
        Assert.Equal(new long[] { 1, 2, 3, 4 }, w[0]["ids"]!.Values<long>());
    }

    [Fact]
    public void Warnings_TheModelHadBefore_AreNotReported()
    {
        var r = new CallReport();
        r.SetBaseline(new[] { new KeyValuePair<string, IEnumerable<long>>("overlap", new long[] { 1, 2, 3 }) });
        Assert.False(r.AddWarning("overlap", "Walls overlap.", new long[] { 1, 2 }));
        Assert.True(r.AddWarning("overlap", "Walls overlap.", new long[] { 1, 9 }));
        Assert.True(r.AddWarning("other", "Room not enclosed.", new long[] { 1 }));
        Assert.Equal(2, ((JArray)Json(r)["revitWarnings"]!).Count);
    }

    [Fact]
    public void ManyWarningKinds_SayHowManyAreLeftOut()
    {
        var r = new CallReport();
        for (var i = 0; i < CallReport.MaxWarningGroups + 2; i++)
            r.AddWarning("d" + i, "text " + i, new long[] { i });
        r.AddWarning("dx", "text 6", new long[] { 99 });
        var o = Json(r);
        Assert.Equal(CallReport.MaxWarningGroups, ((JArray)o["revitWarnings"]!).Count);
        Assert.Equal(3, o["revitWarningsOmitted"]!.Value<int>());
    }

    private sealed class Tool : ICortexTool
    {
        private readonly Func<CortexResult<object>> _run;
        public Tool(Func<CortexResult<object>> run) => _run = run;
        public string Name => "t";
        public string Category => "Test";
        public bool RequiresDocument => false;
        public bool IsDynamic => false;
        public string Description => "";
        public CortexResult<object> Execute(JObject input, CortexSession session) => _run();
    }

    private static CortexResult<object> Run(Func<CortexResult<object>> body)
    {
        var q = new ToolRequestQueue();
        var request = q.Enqueue(new Tool(body), new JObject(), new CortexSession(new SessionStore()));
        q.Drain();
        Assert.Null(CallReport.Current);
        return request.Result!;
    }

    [Fact]
    public void Queue_AddsTheReportToASuccess()
    {
        var result = Run(() =>
        {
            CallReport.Current!.AddChanges(new long[] { 7 }, new long[0], new long[0]);
            return CortexResult<object>.Ok(new { created = 1 });
        });
        var data = (JObject)result.Data!;
        Assert.Equal(1, data["created"]!.Value<int>());
        Assert.Equal(1, data["modelChanges"]!["added"]!.Value<int>());
    }

    [Fact]
    public void Queue_AddsTheReportToAFailure()
    {
        var result = Run(() =>
        {
            CallReport.Current!.AddChanges(new long[0], new long[] { 7 }, new long[0]);
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, "script failed after a commit");
        });
        Assert.False(result.Success);
        Assert.Equal("script failed after a commit", result.Error!.Message);
        Assert.Equal(1, ((JObject)result.Error.Context!["modelChanges"])["modified"]!.Value<int>());
    }

    [Fact]
    public void Queue_LeavesReadsAndNonObjectsAlone()
    {
        var plain = CortexResult<object>.Ok(new { a = 1 });
        Assert.Same(plain, Run(() => plain));

        var list = Run(() =>
        {
            CallReport.Current!.AddChanges(new long[] { 7 }, new long[0], new long[0]);
            return CortexResult<object>.Ok(new[] { 1, 2 });
        });
        Assert.Equal(new[] { 1, 2 }, (int[])list.Data!);
    }
}
