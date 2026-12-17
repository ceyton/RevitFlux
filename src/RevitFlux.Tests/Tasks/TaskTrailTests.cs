using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tasks;
using RevitFlux.Core.Threading;
using RevitFlux.Core.Tools;
using Xunit;

namespace RevitFlux.Tests.Tasks;

/// <summary>Milestone 2: the task view. Every write leaves steps (scope, plan, preview, approval,
/// run, check, undo); a preview and the apply of one plan form one task.</summary>
public class TaskTrailTests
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

    private static CortexSession Session(bool? answer = true) => new CortexSession(new SessionStore())
    {
        InstanceId = "r1", DocumentToken = "doc-A", Journal = new OutcomeJournal(null),
        ConfirmAction = answer == null ? null : (_, _, _) => answer.Value
    };

    private static (CortexResult<object> Result, IReadOnlyList<TaskStep> Steps) Run(ICortexTool tool, JObject args, CortexSession s,
        Func<ToolRequest, bool>? isWrite = null, Action<CortexSession>? whileQueued = null)
    {
        var q = new ToolRequestQueue { IsWrite = isWrite ?? (_ => true) };
        var r = q.Enqueue(tool, args, s);
        whileQueued?.Invoke(s);
        q.Drain();
        return (r.Result!, s.Trail.Steps(r.Id));
    }

    private static string Line(IReadOnlyList<TaskStep> steps) =>
        string.Join(" | ", steps.Select(x => $"{x.Label}:{x.State}"));

    /// <summary>A write that asks first and changes two walls.</summary>
    private static Tool AskingWrite(string name = "set_element_parameters") => new Tool(name, (_, s) =>
    {
        if (!s.RequestConfirmation("change", 2)) return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Cancelled: nothing changed.");
        CallReport.Current?.AddChanges(Array.Empty<long>(), new long[] { 11, 12 }, Array.Empty<long>());
        return CortexResult<object>.Ok(new JObject { ["summary"] = "2 walls 3 m high" });
    });

    [Fact]
    public void AllowedWrite_ShowsApprovalRunAndCheck()
    {
        var (result, steps) = Run(AskingWrite(), new JObject(), Session());
        Assert.True(result.Success);
        Assert.Equal("Approval:Done | Run:Done | Check:Done", Line(steps));
        Assert.Equal("2 walls 3 m high", steps[1].Text);
        Assert.Equal("the changes are in the model at the end", steps[2].Text);
    }

    [Fact]
    public void DeclinedWrite_StopsAtApproval()
    {
        var (_, steps) = Run(AskingWrite(), new JObject(), Session(answer: false));
        Assert.Equal("Approval:Failed", Line(steps));
        Assert.StartsWith("You declined", steps[0].Text);
    }

    [Fact]
    public void ModelSwitchedWhileQueued_FailsAtScope()
    {
        var (_, steps) = Run(AskingWrite(), new JObject(), Session(), whileQueued: s => s.DocumentToken = "doc-B");
        Assert.Equal("Scope:Failed", Line(steps));
        Assert.Contains("different model", steps[0].Text);
    }

    [Fact]
    public void Preview_SaysNothingChanged()
    {
        var tool = new Tool("delete_element", (_, _) => CortexResult<object>.Ok(new JObject { ["wouldDelete"] = 3 }));
        var (_, steps) = Run(tool, new JObject { ["elementIds"] = new JArray(1), ["dryRun"] = true }, Session());
        Assert.Equal("Preview:Done", Line(steps));
        Assert.Equal("previewed: nothing changed", steps[0].Text);
    }

    [Fact]
    public void Reads_LeaveNoSteps()
    {
        var tool = new Tool("get_project_info", (_, _) => CortexResult<object>.Ok(new JObject()));
        var (_, steps) = Run(tool, new JObject(), Session(), isWrite: _ => false);
        Assert.Empty(steps);
    }

    [Fact]
    public void Replay_IsASkippedRun()
    {
        var s = Session();
        var tool = AskingWrite();
        Run(tool, new JObject { ["idempotencyKey"] = "k1" }, s);
        var (_, steps) = Run(tool, new JObject { ["idempotencyKey"] = "k1" }, s);
        Assert.Equal("Run:Skipped", Line(steps));
        Assert.Contains("nothing ran again", steps[0].Text);
    }

    [Fact]
    public void FailureThatKeptChanges_SaysSoUnderUndo()
    {
        var tool = new Tool("batch_execute", (_, _) =>
        {
            CallReport.Current?.AddChanges(new long[] { 21 }, Array.Empty<long>(), Array.Empty<long>());
            return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, "Call 2 of 3 failed");
        });
        var (_, steps) = Run(tool, new JObject(), Session());
        Assert.Equal("Run:Failed | Undo:Failed", Line(steps));
        Assert.Contains("kept after the failure: 1 added", steps[1].Text);
    }

    [Fact]
    public void PreviewAndApplyOfOnePlan_AreOneTask()
    {
        var s = Session();
        var tool = new Tool("tag_elements", (input, session) =>
        {
            var report = CallReport.Current!;
            report.TaskKey = "door-tags:abc";
            if (input["approve"] == null)
            {
                report.NoteStep(TaskStage.Plan, StepState.Done, "2 retained, 4 proposed, 1 unresolved");
                report.NoteStep(TaskStage.Preview, StepState.Done, "nothing changed yet");
                return CortexResult<object>.Ok(new JObject());
            }
            if (!session.RequestConfirmation("tag doors like the example", 4)) return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "no");
            report.AddChanges(new long[] { 1, 2, 3, 4 }, Array.Empty<long>(), Array.Empty<long>());
            report.NoteStep(TaskStage.Execute, StepState.Done, "4 tag(s) placed in one undo step");
            report.NoteStep(TaskStage.Verify, StepState.Done, "every new tag is where the plan put it");
            return CortexResult<object>.Ok(new JObject());
        });
        var q = new ToolRequestQueue { IsWrite = _ => true };
        q.Enqueue(tool, new JObject { ["exampleTagId"] = 5 }, s);
        q.Drain();
        var log = new ActivityLog();
        var row = log.Begin("tag_elements");
        ActivityLog.Ambient = row;
        ToolRequest apply;
        try { apply = q.Enqueue(tool, new JObject { ["exampleTagId"] = 5, ["approve"] = new JArray(1), ["dryRun"] = false }, s); }
        finally { ActivityLog.Ambient = null; }
        q.Drain();
        Assert.True(apply.Result!.Success);
        var trail = s.Trail.Steps("door-tags:abc");
        Assert.Equal("Plan:Done | Preview:Done | Approval:Done | Run:Done | Check:Done", Line(trail));
        // The tool's own check is kept; the generic one is not added twice.
        Assert.Equal("every new tag is where the plan put it", trail[4].Text);
        // The apply call's panel detail shows the whole task.
        Assert.Equal(5, row.Detail!.Steps.Count);
        Assert.True(row.Detail.ShowsSteps);
    }

    [Fact]
    public void Trail_IsBounded()
    {
        var trail = new TaskTrail();
        for (var i = 0; i < TaskTrail.MaxTasks + 5; i++)
            trail.Append("t" + i, new[] { new TaskStep(TaskStage.Execute, StepState.Done, "x", DateTime.UtcNow) });
        Assert.Empty(trail.Steps("t0"));
        Assert.Single(trail.Steps("t" + (TaskTrail.MaxTasks + 4)));
        var many = Enumerable.Range(0, 30).Select(i => new TaskStep(TaskStage.Execute, StepState.Done, "s" + i, DateTime.UtcNow));
        var kept = trail.Append("long", many);
        Assert.Equal(TaskTrail.MaxSteps, kept.Count);
        Assert.Equal("s29", kept[^1].Text);
    }

    [Theory]
    [InlineData("You declined: delete (2)", StepState.Failed)]
    [InlineData("Not confirmed (no dialog available): delete (2)", StepState.Failed)]
    [InlineData("You allowed: delete (2)", StepState.Done)]
    [InlineData("Approved automatically: delete (2)", StepState.Done)]
    [InlineData("Delegated (pol-1, until 14:30 UTC)", StepState.Done)]
    public void ApprovalTexts_MapToStepStates(string text, StepState expected) =>
        Assert.Equal(expected, TaskTrail.ApprovalState(text));
}
