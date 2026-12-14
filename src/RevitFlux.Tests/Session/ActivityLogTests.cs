using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using Xunit;

namespace RevitFlux.Tests.Session;

public class ActivityLogTests
{
    [Fact]
    public void Outcomes_AreSummarized()
    {
        var log = new ActivityLog();
        log.End(log.Begin("modify_element"), CortexResult<object>.Ok(new JObject
        {
            ["modelChanges"] = new JObject { ["added"] = 2, ["modified"] = 1 },
            ["revitWarnings"] = new JArray(new JObject { ["text"] = "x", ["count"] = 2 })
        }));
        log.End(log.Begin("delete_element"), CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "Bad id\nmore detail"));

        var s = log.Snapshot();
        Assert.Empty(s.Active);
        Assert.Equal(2, s.Calls);
        Assert.Equal(2, s.Warnings);
        Assert.Equal(1, s.Errors);
        Assert.Equal(ActivityState.Failed, s.Recent[0].State);
        Assert.Equal("Bad id", s.Recent[0].Summary);
        Assert.Equal(ActivityState.Warning, s.Recent[1].State);
        Assert.Equal("2 added · 1 modified · 2 Revit warnings", s.Recent[1].Summary);
        Assert.Equal("Modify element", s.Recent[1].Title);
    }

    [Fact]
    public void Declined_IsNotAFailure()
    {
        var log = new ActivityLog();
        log.End(log.Begin("delete_element"), CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Operation cancelled by user"));
        var s = log.Snapshot();
        Assert.Equal(0, s.Errors);
        Assert.Equal(ActivityState.Declined, s.Recent[0].State);
        Assert.Equal("You declined: nothing changed", s.Recent[0].Summary);
    }

    [Fact]
    public void BackgroundJob_StaysActive_UntilItFinishes()
    {
        var log = new ActivityLog();
        var item = log.Begin("export_view_image");
        log.End(item, CortexResult<object>.Ok(new JObject { ["jobId"] = "j4", ["status"] = "running" }));
        var active = Assert.Single(log.Snapshot().Active);
        Assert.Equal(ActivityState.Background, active.State);
        Assert.Equal("j4", active.JobId);

        log.JobFinished("j4", CortexResult<object>.Ok(new JObject { ["path"] = "a.png" }));
        var s = log.Snapshot();
        Assert.Empty(s.Active);
        Assert.Equal(ActivityState.Done, s.Recent[0].State);
    }

    [Fact]
    public void Recent_KeepsTheLastFew_CountsKeepAll()
    {
        var log = new ActivityLog();
        for (var i = 0; i < ActivityLog.RecentCount + 3; i++)
            log.End(log.Begin("get_warnings"), CortexResult<object>.Ok(new JObject()));
        var s = log.Snapshot();
        Assert.Equal(ActivityLog.RecentCount, s.Recent.Count);
        Assert.Equal(ActivityLog.RecentCount + 3, s.Calls);
    }
}
