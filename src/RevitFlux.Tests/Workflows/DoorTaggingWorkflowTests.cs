using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Execution;
using RevitFlux.Core.Results;
using RevitFlux.Core.Workflows;
using Xunit;

namespace RevitFlux.Tests.Workflows;

/// <summary>
/// Milestone 1, first usable workflow: "Tag the untagged doors in this view using the approved
/// example." A synthetic plan view at 1:50 with seven visible doors: two tagged, four with a
/// free spot, one boxed in by text and dimensions. The fake host stands in for Revit: it creates
/// tags, reads them back and rolls a group back, so the whole loop runs without Revit.
/// </summary>
public class DoorTaggingWorkflowTests
{
    private sealed class FakeHost
    {
        public readonly TagView View = new TagView { ViewId = 500, ViewName = "L3 Plan", Scale = 50, Crop = new Rect2(-1000, -2000, 14000, 2000) };
        public readonly TagExample Example = new TagExample
        {
            TagTypeId = 77, TagFamily = "Door Tag", TagType = "Standard", OffsetX = 0, OffsetY = 6,
            Width = 10, Height = 5, Leader = false, Scale = 50
        };
        public readonly List<DoorInView> Doors = new List<DoorInView>();
        public readonly List<Occupant> Others = new List<Occupant>();
        public readonly List<TagReadback> Tags = new List<TagReadback>();
        private long _next = 9500;
        public int Writes;
        public int? FailOnCreate;

        public FakeHost()
        {
            for (var i = 1; i <= 7; i++)
                Doors.Add(new DoorInView { Id = i, UniqueId = "door-" + i, Family = "Single Flush", X = (i - 1) * 2000, Y = 0 });
            // Doors 1 and 2 already carry tags at the example position.
            AddTag(1, 0, 300, 9001);
            AddTag(2, 2000, 300, 9002);
            // Door 7 is boxed in: text above, a dimension below, notes on both sides.
            Others.Add(new Occupant(9100, "text", new Rect2(11400, 100, 12600, 1000)));
            Others.Add(new Occupant(9101, "dimension", new Rect2(11400, -1000, 12600, -100)));
            Others.Add(new Occupant(9102, "text", new Rect2(12200, -200, 13000, 200)));
            Others.Add(new Occupant(9103, "text", new Rect2(11000, -200, 11800, 200)));
        }

        private void AddTag(long door, double x, double y, long id)
        {
            Tags.Add(new TagReadback { TagId = id, DoorId = door, TagTypeId = 77, ViewId = 500, X = x, Y = y });
            Doors.Single(d => d.Id == door).TagIds.Add(id);
        }

        public IEnumerable<Occupant> Occupied() =>
            Others.Concat(Tags.Select(t => new Occupant(t.TagId, "tag", Rect2.Around(t.X, t.Y, 500, 250))));

        public DoorTagPlan Plan() => DoorTagPlanner.Plan(View, Example, Doors, Occupied());

        public CortexResult<object> Create(DoorTagItem item)
        {
            if (FailOnCreate == item.DoorId) return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, "Revit refused the tag");
            Writes++;
            AddTag(item.DoorId, item.X!.Value, item.Y!.Value, _next++);
            return CortexResult<object>.Ok(new JObject { ["tagId"] = _next - 1 });
        }

        public void MoveTag(long tagId, double x, double y)
        {
            var t = Tags.Single(t => t.TagId == tagId);
            t.X = x; t.Y = y;
        }

        /// <summary>A transaction group over the fake model: rollback restores the snapshot.</summary>
        public IUndoGroup Group()
        {
            var tags = Tags.Select(t => new TagReadback { TagId = t.TagId, DoorId = t.DoorId, TagTypeId = t.TagTypeId, ViewId = t.ViewId, X = t.X, Y = t.Y, Leader = t.Leader }).ToList();
            var doorTags = Doors.ToDictionary(d => d.Id, d => d.TagIds.ToList());
            return new Undo(this, tags, doorTags);
        }

        private sealed class Undo : IUndoGroup
        {
            private readonly FakeHost _h; private readonly List<TagReadback> _tags; private readonly Dictionary<long, List<long>> _doorTags;
            public Undo(FakeHost h, List<TagReadback> tags, Dictionary<long, List<long>> doorTags) { _h = h; _tags = tags; _doorTags = doorTags; }
            public bool Commit() => true;
            public bool RollBack()
            {
                _h.Tags.Clear(); _h.Tags.AddRange(_tags);
                foreach (var d in _h.Doors) d.TagIds = _doorTags[d.Id].ToList();
                return true;
            }
        }

        /// <summary>Apply an approval the way the add-in does: one atomic group, verify after.</summary>
        public (BatchOutcome outcome, List<string> problems) Apply(DoorTagPlan plan, DoorTagApproval approval, out string? error)
        {
            var items = DoorTagPlanner.Approved(Plan(), approval, out error);
            if (error != null) return (new BatchOutcome(), new List<string>());
            var before = Occupied().ToList();
            var steps = items.Select((it, i) => new BatchStep(i, "tag_door", new JObject { ["doorId"] = it.DoorId })).ToList();
            var outcome = BatchRunner.Run(steps, atomic: true, Group(), s => Create(items[s.Index]));
            if (!outcome.AllSucceeded) return (outcome, new List<string>());
            var created = Tags.Where(t => items.Any(i => i.DoorId == t.DoorId) && t.TagId >= 9500).ToList();
            return (outcome, DoorTagPlanner.Verify(plan, items, created, before, View.Scale));
        }
    }

    [Fact]
    public void Preview_Shows2Retained_4Proposed_1Unresolved_WithReasons()
    {
        var host = new FakeHost();
        var plan = host.Plan();

        Assert.Empty(plan.Blockers);
        Assert.Equal(new long[] { 1, 2 }, plan.Of(DoorTagStatus.Retained).Select(i => i.DoorId));
        Assert.Equal(new long[] { 3, 4, 5, 6 }, plan.Of(DoorTagStatus.Proposed).Select(i => i.DoorId));
        var stuck = Assert.Single(plan.Of(DoorTagStatus.Unresolved));
        Assert.Equal(7, stuck.DoorId);
        Assert.Equal(new long[] { 9100, 9101, 9102, 9103 }, stuck.BlockedBy);
        Assert.Contains("no collision-free position", stuck.Reason);
        Assert.Equal("2 retained, 4 proposed, 1 unresolved", plan.Summary());
        // Each proposal at the example's offset: 6 mm on paper = 300 mm at 1:50.
        Assert.All(plan.Of(DoorTagStatus.Proposed), i => { Assert.Equal(0, i.Candidate); Assert.Equal(300, i.Y); });
        Assert.Equal(0, host.Writes);
    }

    [Fact]
    public void ApproveFour_CreatesFour_VerifiesThem_AndAnUnchangedRerunWritesNothing()
    {
        var host = new FakeHost();
        var plan = host.Plan();
        var (outcome, problems) = host.Apply(plan, new DoorTagApproval(plan.Digest, new long[] { 3, 4, 5, 6 }), out var error);

        Assert.Null(error);
        Assert.True(outcome.AllSucceeded);
        Assert.Empty(problems);
        Assert.Equal(4, host.Writes);
        Assert.Equal(6, host.Tags.Count);

        var rerun = host.Plan();
        Assert.True(rerun.NoChanges);
        Assert.Equal("6 retained, 0 proposed, 1 unresolved", rerun.Summary());
        Assert.Equal(7, rerun.Of(DoorTagStatus.Unresolved).Single().DoorId);
        Assert.Equal(4, host.Writes); // zero writes on the second run
    }

    [Fact]
    public void ManuallyMovedTag_IsPreservedByTheNextRun()
    {
        var host = new FakeHost();
        var plan = host.Plan();
        host.Apply(plan, new DoorTagApproval(plan.Digest, new long[] { 3, 4, 5, 6 }), out _);
        var tag = host.Tags.Single(t => t.DoorId == 3 && t.TagId >= 9500);
        host.MoveTag(tag.TagId, 4000 - 600, -400);

        var rerun = host.Plan();
        Assert.True(rerun.NoChanges);
        var item = rerun.Items.Single(i => i.DoorId == 3);
        Assert.Equal(DoorTagStatus.Retained, item.Status);
        Assert.Equal((3400.0, -400.0), (tag.X, tag.Y));
        Assert.NotEqual(plan.Digest, rerun.Digest);
    }

    [Fact]
    public void FailureOnTheThirdPlacement_RollsBackStrictly()
    {
        var host = new FakeHost { FailOnCreate = 5 };
        var plan = host.Plan();
        var (outcome, _) = host.Apply(plan, new DoorTagApproval(plan.Digest, new long[] { 3, 4, 5, 6 }), out _);

        Assert.True(outcome.RolledBack);
        Assert.Equal(new[] { StepOutcome.RolledBack, StepOutcome.RolledBack, StepOutcome.Failed, StepOutcome.NotStarted },
            outcome.Steps.Select(s => s.Outcome));
        Assert.Equal(2, host.Tags.Count);                    // only the two original tags
        Assert.Empty(outcome.Committed);
        var reply = outcome.ToResult();
        Assert.False(reply.Success);
        Assert.Contains("nothing changed", reply.Error!.Message);
        Assert.Equal("2 retained, 4 proposed, 1 unresolved", host.Plan().Summary());
    }

    [Fact]
    public void ApprovingASubset_AppliesOnlyThatSubset()
    {
        var host = new FakeHost();
        var plan = host.Plan();
        host.Apply(plan, new DoorTagApproval(plan.Digest, new long[] { 4, 6 }), out var error);
        Assert.Null(error);
        Assert.Equal(2, host.Writes);
        Assert.Equal(new long[] { 3, 5 }, host.Plan().Of(DoorTagStatus.Proposed).Select(i => i.DoorId));
    }

    [Fact]
    public void PlanFromOneModel_DoesNotApply_InACopyWithTheSameIds()
    {
        // A Save As copy keeps element ids and unique ids; only the open document differs.
        var original = new FakeHost();
        original.View.DocumentToken = "doc-1";
        var plan = original.Plan();
        var copy = new FakeHost();
        copy.View.DocumentToken = "doc-2";
        copy.Apply(plan, new DoorTagApproval(plan.Digest, new long[] { 3 }), out var error);
        Assert.Contains("changed since", error);
        Assert.Equal(0, copy.Writes);
    }

    [Fact]
    public void StaleApproval_OrApprovingANonProposal_IsRefused_WithoutWrites()
    {
        var host = new FakeHost();
        var plan = host.Plan();
        host.Others.Add(new Occupant(9200, "text", new Rect2(5800, 100, 6200, 500))); // someone added a note
        host.Apply(plan, new DoorTagApproval(plan.Digest, new long[] { 3 }), out var stale);
        Assert.Contains("changed since", stale);

        var fresh = host.Plan();
        host.Apply(fresh, new DoorTagApproval(fresh.Digest, new long[] { 1, 7 }), out var wrong);
        Assert.Contains("Not proposals", wrong);
        Assert.Equal(0, host.Writes);
    }

    [Fact]
    public void ANoteNearADoor_MovesItsProposalToAnAlternate()
    {
        var host = new FakeHost();
        host.Others.Add(new Occupant(9200, "text", new Rect2(5800, 100, 6200, 500)));
        var item = host.Plan().Items.Single(i => i.DoorId == 4);
        Assert.Equal(DoorTagStatus.Proposed, item.Status);
        Assert.Equal(1, item.Candidate);
        Assert.Equal(-300, item.Y);
    }

    [Theory]
    [InlineData("type")]
    [InlineData("scale")]
    [InlineData("category")]
    public void WrongPrerequisites_BlockEveryProposal(string what)
    {
        var host = new FakeHost();
        if (what == "type") host.View.TagTypeAvailable = false;
        if (what == "scale") host.View.Scale = 100;
        if (what == "category") host.Example.Category = "Windows";
        var plan = host.Plan();
        Assert.NotEmpty(plan.Blockers);
        Assert.Equal(0, plan.Count(DoorTagStatus.Proposed));
        Assert.Equal(2, plan.Count(DoorTagStatus.Retained));
    }

    [Fact]
    public void HiddenOutsideCropAndOtherFamilies_AreSkippedWithReasons()
    {
        var host = new FakeHost();
        host.Doors[2].Visible = false;
        host.Doors[3].X = 20000;
        host.Example.Families.Add("Single Flush");
        host.Doors[4].Family = "Double Glass";
        var plan = host.Plan();
        Assert.Equal(new[] { "not visible in this view", "outside the crop region", "family 'Double Glass' is not covered by the example" },
            plan.Of(DoorTagStatus.Skipped).Select(i => i.Reason));
    }

    [Fact]
    public void Verify_FlagsWrongTypeLeaderPositionAndOverlap()
    {
        var host = new FakeHost();
        var plan = host.Plan();
        var items = plan.Of(DoorTagStatus.Proposed).Take(2).ToList();
        var tags = new[]
        {
            new TagReadback { TagId = 1, DoorId = items[0].DoorId, TagTypeId = 99, ViewId = 500, X = items[0].X!.Value, Y = items[0].Y!.Value },
            new TagReadback { TagId = 2, DoorId = items[1].DoorId, TagTypeId = 77, ViewId = 500, Leader = true, X = 0, Y = 300 },
        };
        var problems = DoorTagPlanner.Verify(plan, items, tags, host.Occupied(), 50);
        Assert.Contains(problems, p => p.Contains("has type 99"));
        Assert.Contains(problems, p => p.Contains("leader is on"));
        Assert.Contains(problems, p => p.Contains("planned"));
        Assert.Contains(problems, p => p.Contains("overlaps tag 9001"));
    }

    [Fact]
    public void Plan_IsDeterministic_RegardlessOfInputOrder()
    {
        var a = new FakeHost();
        var b = new FakeHost();
        b.Doors.Reverse();
        b.Others.Reverse();
        Assert.Equal(a.Plan().Digest, b.Plan().Digest);
        Assert.Equal(a.Plan().Items.Select(i => (i.DoorId, i.Status, i.X, i.Y)), b.Plan().Items.Select(i => (i.DoorId, i.Status, i.X, i.Y)));
    }
}
