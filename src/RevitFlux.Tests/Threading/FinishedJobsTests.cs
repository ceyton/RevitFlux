using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Threading;
using RevitFlux.Core.Tools;
using Xunit;

namespace RevitFlux.Tests.Threading;

public class FinishedJobsTests
{
    private sealed class Tool : ICortexTool
    {
        private readonly object _data;
        public Tool(object data) => _data = data;
        public string Name => "slow";
        public string Category => "Test";
        public bool RequiresDocument => false;
        public bool IsDynamic => false;
        public string Description => "";
        public CortexResult<object> Execute(JObject input, CortexSession session) => CortexResult<object>.Ok(_data);
    }

    private readonly CortexSession _session = new(new SessionStore());

    [Fact]
    public void SmallResult_IsReportedOnce_ThenForgotten()
    {
        var q = new ToolRequestQueue();
        var job = q.Enqueue(new Tool(new { rows = 3 }), new JObject(), _session);
        Assert.True(q.Detach(job));
        Assert.Null(q.TakeFinished()); // still queued

        q.Drain();
        var finished = q.TakeFinished()!;
        var item = (JObject)Assert.Single(finished);
        Assert.Equal(job.Id, item["jobId"]!.ToString());
        Assert.Equal(3, item["result"]!["rows"]!.Value<int>());

        Assert.Null(q.TakeFinished());
        Assert.Null(q.Lookup(job.Id, out _, out _));
    }

    [Fact]
    public void LargeResult_IsAnnouncedOnce_AndKeptForGetJobResult()
    {
        var q = new ToolRequestQueue();
        var job = q.Enqueue(new Tool(new { text = new string('x', 5000) }), new JObject(), _session);
        q.Detach(job);
        q.Drain();

        var item = (JObject)Assert.Single(q.TakeFinished()!);
        Assert.Null(item["result"]);
        Assert.True(item["success"]!.Value<bool>());
        Assert.Null(q.TakeFinished());
        Assert.Equal("done", q.Lookup(job.Id, out var result, out _));
        Assert.True(result!.Success);
    }

    [Fact]
    public void WithFields_CopiesCachedData()
    {
        var cached = CortexResult<object>.Ok(new JObject { ["a"] = 1 });
        var withJobs = CortexResult<object>.WithFields(cached, new JObject { ["finishedJobs"] = new JArray(1) });
        Assert.NotNull(((JObject)withJobs.Data!)["finishedJobs"]);
        Assert.Null(((JObject)cached.Data!)["finishedJobs"]);
    }
}
