using RevitFlux.Core.Tasks;
using Xunit;

namespace RevitFlux.Tests.Tasks;

/// <summary>Milestone 2: Inspect, Review and Delegated authority; approvals bind one plan revision.</summary>
public class AuthorityTests
{
    private static readonly ScopeToken A = new ScopeToken("r1", 1, "doc-A", "m", 5, viewId: 10);
    private DateTime _now = new DateTime(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);

    private Authority New() => new Authority(() => _now);

    private static ChangeRequest Change(string op = "tag_elements", int n = 4, CriticalEffect fx = CriticalEffect.None, string digest = "d1", int rev = 1) =>
        new ChangeRequest { Operation = op, Scope = A, Elements = n, Effects = fx, PlanDigest = digest, PlanId = "p1", PlanRevision = rev };

    [Fact]
    public void Review_IsTheDefault_AndAsks()
    {
        var auth = New();
        Assert.Equal(AuthorityMode.Review, auth.Mode);
        Assert.Equal(AuthorityVerdict.NeedsReview, auth.Decide(Change(), A).Verdict);
    }

    [Fact]
    public void Inspect_RefusesEveryChange()
    {
        var auth = New();
        auth.Mode = AuthorityMode.Inspect;
        var approval = auth.Approve("p1", 1, "d1", A);
        Assert.Equal(AuthorityVerdict.Refused, auth.Decide(Change(), A, approval).Verdict);
    }

    [Fact]
    public void Approval_IsSingleUse_AndBoundToThePlanRevision()
    {
        var auth = New();
        var approval = auth.Approve("p1", 1, "d1", A);
        Assert.Equal(AuthorityVerdict.NeedsReview, auth.Decide(Change(rev: 2, digest: "d2"), A, approval).Verdict);
        Assert.Equal(AuthorityVerdict.Allowed, auth.Decide(Change(), A, approval).Verdict);
        Assert.Equal(AuthorityVerdict.NeedsReview, auth.Decide(Change(), A, approval).Verdict); // used
    }

    [Fact]
    public void Approval_Expires()
    {
        var auth = New();
        var approval = auth.Approve("p1", 1, "d1", A);
        _now += Authority.ApprovalLife + TimeSpan.FromSeconds(1);
        Assert.Equal(AuthorityVerdict.NeedsReview, auth.Decide(Change(), A, approval).Verdict);
    }

    [Fact]
    public void Approval_GivenInAnotherModel_IsRefused()
    {
        var auth = New();
        var approval = auth.Approve("p1", 1, "d1", A);
        var other = A.With(documentToken: "doc-B");
        var change = Change();
        change.Scope = other;
        var d = auth.Decide(change, other, approval);
        Assert.Equal(AuthorityVerdict.NeedsReview, d.Verdict);
        Assert.Contains("different model", d.Reason);
    }

    [Fact]
    public void ChangeBoundToAClosedModel_IsRefused()
    {
        var auth = New();
        var d = auth.Decide(Change(), null, auth.Approve("p1", 1, "d1", A));
        Assert.Equal(AuthorityVerdict.Refused, d.Verdict);
        Assert.Contains("Nothing was changed", d.Reason);
    }

    [Fact]
    public void Delegated_RunsNamedLowRiskOperations_WithinLimits()
    {
        var auth = New();
        auth.Delegate(new[] { "tag_elements" }, A, TimeSpan.FromMinutes(30), maxPerChange: 10, maxTotal: 12);
        Assert.Equal(AuthorityVerdict.Allowed, auth.Decide(Change(n: 8), A).Verdict);
        Assert.Equal(AuthorityVerdict.NeedsReview, auth.Decide(Change(n: 11), A).Verdict);   // over per-change
        Assert.Equal(AuthorityVerdict.NeedsReview, auth.Decide(Change(n: 5), A).Verdict);    // over total
        Assert.Equal(AuthorityVerdict.NeedsReview, auth.Decide(Change(op: "move_element", n: 1), A).Verdict); // not named
    }

    [Theory]
    [InlineData(CriticalEffect.Delete)]
    [InlineData(CriticalEffect.Collateral)]
    [InlineData(CriticalEffect.TypeWide)]
    [InlineData(CriticalEffect.BroadReplace)]
    [InlineData(CriticalEffect.External)]
    public void Delegated_NeverCoversCriticalEffects(CriticalEffect fx)
    {
        var auth = New();
        auth.Delegate(new[] { "tag_elements" }, A, TimeSpan.FromMinutes(30));
        Assert.Equal(AuthorityVerdict.NeedsReview, auth.Decide(Change(n: 1, fx: fx), A).Verdict);
    }

    [Fact]
    public void Delegated_EndsOnScopeChange_StopExpiryAndNewWarnings()
    {
        var auth = New();
        var p = auth.Delegate(new[] { "tag_elements" }, A, TimeSpan.FromMinutes(30));
        auth.ScopeChanged(A.With(documentToken: "doc-B"));
        Assert.True(p.Revoked);
        Assert.Equal(AuthorityVerdict.NeedsReview, auth.Decide(Change(n: 1), A).Verdict);

        var q = auth.Delegate(new[] { "tag_elements" }, A, TimeSpan.FromMinutes(30));
        Assert.Equal(AuthorityVerdict.NeedsReview, auth.Decide(Change(n: 1), A, newWarnings: 1).Verdict);
        Assert.True(q.Revoked);

        auth.Delegate(new[] { "tag_elements" }, A, TimeSpan.FromMinutes(5));
        _now += TimeSpan.FromMinutes(6);
        Assert.Equal(AuthorityVerdict.NeedsReview, auth.Decide(Change(n: 1), A).Verdict);

        auth.Delegate(new[] { "tag_elements" }, A, TimeSpan.FromMinutes(5));
        auth.RevokeAll("Stop");
        Assert.Equal(AuthorityMode.Review, auth.Mode);
        Assert.Equal(AuthorityVerdict.NeedsReview, auth.Decide(Change(n: 1), A).Verdict);
    }

    [Fact]
    public void Delegated_SameViewOnly_DoesNotFollowTheUserToAnotherView()
    {
        var auth = New();
        auth.Delegate(new[] { "tag_elements" }, A, TimeSpan.FromMinutes(30));
        var otherView = A.With(viewId: 11);
        var change = Change(n: 1);
        change.Scope = otherView;
        Assert.Equal(AuthorityVerdict.NeedsReview, auth.Decide(change, otherView).Verdict);
    }

    [Fact]
    public void Delegation_LongerThanTheMaximum_IsRefused()
    {
        var auth = New();
        Assert.Throws<ArgumentException>(() => auth.Delegate(new[] { "tag_elements" }, A, TimeSpan.FromHours(3)));
        Assert.Throws<ArgumentException>(() => auth.Delegate(Array.Empty<string>(), A, TimeSpan.FromMinutes(1)));
    }
}
