using System.Linq;
using RevitFlux.Core.Results;
using Xunit;

namespace RevitFlux.Tests.Results;

/// <summary>Milestone 1 regressions: clash evidence is reported per result, and a room's
/// openings are read in the room's phase, not the project's last phase.</summary>
public class EvidenceAndPhaseTests
{
    [Fact]
    public void SolidFallback_IsReportedAsMixed_AndIncomplete()
    {
        var e = new EvidenceSummary();
        e.Count("solid");
        e.Count("bbox");
        e.Gap("the solid check failed for 1 element(s) of set A");
        Assert.Equal("mixed", e.Method);
        Assert.False(e.Complete);
        Assert.Equal(1, e.ByEvidence["bbox"]);
    }

    [Fact]
    public void AllSolid_IsSolid_AndComplete()
    {
        var e = new EvidenceSummary();
        e.Count("solid");
        e.Count("solid");
        Assert.Equal("solid", e.Method);
        Assert.True(e.Complete);
        Assert.Equal("none", new EvidenceSummary().Method);
    }

    [Fact]
    public void PhasedModel_ExistingRoom_IsReadInExistingPhase_NotTheLast()
    {
        const long existing = 10, newConstruction = 11, demolition = 12;
        // Old behaviour: always the last phase (12), which finds no FromRoom/ToRoom for a room in phase 10.
        Assert.Equal((existing, "room"), PhaseChoice.Resolve(null, existing, newConstruction, demolition));
        Assert.Equal((newConstruction, "view"), PhaseChoice.Resolve(null, null, newConstruction, demolition));
        Assert.Equal((demolition, "last"), PhaseChoice.Resolve(null, null, null, demolition));
        Assert.Equal((newConstruction, "requested"), PhaseChoice.Resolve(newConstruction, existing, null, demolition));
    }

    [Fact]
    public void RoomsInTwoPhases_AreGroupedPerPhase()
    {
        var rooms = new[] { (id: 1, phase: (long?)10), (id: 2, phase: (long?)11), (id: 3, phase: (long?)10), (id: 4, phase: (long?)null) };
        var groups = PhaseChoice.Group(rooms, r => r.phase, requested: null, viewPhase: 11, lastPhase: 12);
        Assert.Equal(new[] { 1, 3 }, groups[10].Select(r => r.id));
        Assert.Equal(new[] { 2, 4 }, groups[11].Select(r => r.id));
        Assert.False(groups.ContainsKey(12));
    }
}
