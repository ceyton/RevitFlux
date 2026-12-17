using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Execution;
using RevitFlux.Core.Results;
using Xunit;

namespace RevitFlux.Tests.Execution;

/// <summary>
/// Milestone 1 regression: a batch reply and the history built from it must match what the
/// model holds. A committed, B failed, C never started: exactly A is kept and recorded.
/// </summary>
public class BatchRunnerTests
{
    private sealed class FakeGroup : IUndoGroup
    {
        public bool Committed, RolledBack, RefuseCommit, RefuseRollBack;
        public bool Commit() { Committed = true; return !RefuseCommit; }
        public bool RollBack() { RolledBack = true; return !RefuseRollBack; }
    }

    private static List<BatchStep> Abc() => new List<BatchStep>
    {
        new BatchStep(0, "create_wall", new JObject()),
        new BatchStep(1, "tag_elements", new JObject()),
        new BatchStep(2, "create_room", new JObject()),
    };

    private static CortexResult<object> AOkBFails(BatchStep s, List<string> ran)
    {
        ran.Add(s.Tool);
        if (s.Index == 0) { s.Added.Add(101); return CortexResult<object>.Ok(new JObject { ["created"] = 101 }); }
        return CortexResult<object>.Fail(CortexErrorCode.Unknown, "no tag family");
    }

    [Fact]
    public void Partial_KeepsAndRecordsExactlyA()
    {
        var ran = new List<string>();
        var group = new FakeGroup();
        var outcome = BatchRunner.Run(Abc(), atomic: false, group, s => AOkBFails(s, ran));

        Assert.Equal(new[] { "create_wall", "tag_elements" }, ran);
        Assert.True(group.Committed);
        Assert.Equal(new[] { StepOutcome.Succeeded, StepOutcome.Failed, StepOutcome.NotStarted }, outcome.Steps.Select(s => s.Outcome));

        var result = outcome.ToResult();
        Assert.False(result.Success);
        Assert.Contains("1 call(s) before it are kept; 1 did not run", result.Error!.Message);

        var reply = JObject.FromObject(result.Error.Context!);
        var committed = BatchOutcome.CommittedFrom(reply);
        Assert.Single(committed);
        Assert.Equal((0, "create_wall"), (committed[0].index, committed[0].tool));
        Assert.Equal(new long[] { 101 }, committed[0].added);
    }

    [Fact]
    public void Atomic_RollsBackA_AndRecordsNothing()
    {
        var ran = new List<string>();
        var group = new FakeGroup();
        var outcome = BatchRunner.Run(Abc(), atomic: true, group, s => AOkBFails(s, ran));

        Assert.True(group.RolledBack);
        Assert.False(group.Committed);
        Assert.Equal(StepOutcome.RolledBack, outcome.Steps[0].Outcome);
        var result = outcome.ToResult();
        Assert.False(result.Success);
        Assert.Contains("nothing changed", result.Error!.Message);
        Assert.Empty(BatchOutcome.CommittedFrom(JObject.FromObject(result.Error.Context!)));
    }

    [Fact]
    public void ItemLevelFailure_InsideASuccessfulReply_StopsTheBatch()
    {
        var outcome = BatchRunner.Run(Abc(), atomic: false, new FakeGroup(), s =>
            s.Index == 1 ? CortexResult<object>.Ok(new JObject { ["success"] = false, ["error"] = "3 of 4 tags failed" })
                         : CortexResult<object>.Ok(new JObject()));
        Assert.Equal(StepOutcome.Failed, outcome.Steps[1].Outcome);
        Assert.Equal(StepOutcome.NotStarted, outcome.Steps[2].Outcome);
        Assert.False(outcome.ToResult().Success);
    }

    [Fact]
    public void HostRefusesToCommit_OutcomeIsUnknown_NothingRecorded()
    {
        var outcome = BatchRunner.Run(Abc(), atomic: false, new FakeGroup { RefuseCommit = true }, s => CortexResult<object>.Ok(new JObject()));
        var result = outcome.ToResult();
        Assert.False(result.Success);
        Assert.Contains("could not be closed", result.Error!.Message);
        Assert.Empty(outcome.Committed);
        Assert.Empty(BatchOutcome.CommittedFrom(JObject.FromObject(result.Error.Context!)));
    }

    [Fact]
    public void AllSucceed_IsASuccess_WithPerStepOutputs()
    {
        var outcome = BatchRunner.Run(Abc(), atomic: true, new FakeGroup(), s => { s.Added.Add(200 + s.Index); return CortexResult<object>.Ok(new JObject()); });
        var result = outcome.ToResult();
        Assert.True(result.Success);
        var committed = BatchOutcome.CommittedFrom((JObject)result.Data!);
        Assert.Equal(new long[] { 200, 201, 202 }, committed.SelectMany(c => c.added));
    }

    [Fact]
    public void Exception_IsAFailedStep_NotACrash()
    {
        var outcome = BatchRunner.Run(Abc(), atomic: true, new FakeGroup(), s => throw new System.InvalidOperationException("boom"));
        Assert.Equal(StepOutcome.Failed, outcome.Steps[0].Outcome);
        Assert.True(outcome.RolledBack);
    }
}

public class BatchPostconditionTests
{
    private sealed class G : IUndoGroup { public bool R; public bool Commit() => true; public bool RollBack() { R = true; return true; } }

    [Fact]
    public void FailedPostcondition_RollsAnAtomicBatchBack()
    {
        var g = new G();
        var steps = new List<BatchStep> { new BatchStep(0, "a", new JObject()) };
        var outcome = BatchRunner.Run(steps, true, g, s => CortexResult<object>.Ok(new JObject()),
            postcondition: _ => new[] { "door 3: tag overlaps text 9100" });
        Assert.True(g.R);
        Assert.False(outcome.AllSucceeded);
        Assert.Empty(outcome.Committed);
        var r = outcome.ToResult();
        Assert.Contains("did not match the plan", r.Error!.Message);
    }
}
