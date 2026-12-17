using System.Collections.Generic;
using System.Linq;
using RevitFlux.Core.Graphs;
using Xunit;

namespace RevitFlux.Tests.Graphs;

/// <summary>Milestone 1 regression: replacing a graph's last outputs never deletes manual work silently.</summary>
public class ReplacePlanTests
{
    [Fact]
    public void ManualTagOnAnOutput_IsCollateral_AndNeedsReview()
    {
        var model = new HashSet<string> { "wall-a", "wall-b", "tag-by-hand" };
        var plan = ReplacePlan.Make(new[] { "wall-a", "wall-b" }, model.Contains,
            present => present.Concat(new[] { "tag-by-hand" }));
        Assert.Equal(new[] { "wall-a", "wall-b" }, plan.Present);
        Assert.Equal(new[] { "tag-by-hand" }, plan.Collateral);
        Assert.True(plan.NeedsReview);
    }

    [Fact]
    public void OnlyOwnOutputs_NoReviewNeeded_AndDeletedOnesAreCountedMissing()
    {
        var model = new HashSet<string> { "wall-a" };
        var plan = ReplacePlan.Make(new[] { "wall-a", "wall-b" }, model.Contains, present => present);
        Assert.Equal(new[] { "wall-a" }, plan.Present);
        Assert.Equal(1, plan.Missing);
        Assert.False(plan.NeedsReview);
    }

    [Fact]
    public void NothingLeft_NoProbe()
    {
        var probed = false;
        var plan = ReplacePlan.Make(new[] { "x" }, _ => false, p => { probed = true; return p; });
        Assert.False(probed);
        Assert.Empty(plan.Present);
    }
}
