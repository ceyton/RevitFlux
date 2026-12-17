using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitFlux.Core.Tasks;

/// <summary>How much the assistant may do without asking.</summary>
public enum AuthorityMode
{
    /// <summary>Reads only.</summary>
    Inspect,
    /// <summary>Each change set is reviewed and approved by the user (default).</summary>
    Review,
    /// <summary>Named low-risk operations in a defined scope run under a short-lived policy.</summary>
    Delegated
}

/// <summary>Effects that always need a fresh, explicit review, whatever the mode.</summary>
[Flags]
public enum CriticalEffect
{
    None = 0,
    Delete = 1,
    /// <summary>Changes beyond the elements named (dependents, cascades).</summary>
    Collateral = 2,
    /// <summary>A type parameter: every instance of the type changes.</summary>
    TypeWide = 4,
    /// <summary>Replaces or recreates many elements.</summary>
    BroadReplace = 8,
    /// <summary>Files, exports, saves, syncs, anything outside the model.</summary>
    External = 16,
}

/// <summary>One change the assistant wants to make.</summary>
public sealed class ChangeRequest
{
    public string Operation { get; set; } = "";
    public ScopeToken Scope { get; set; } = null!;
    public int Elements { get; set; }
    public CriticalEffect Effects { get; set; }
    /// <summary>Digest of the exact plan the change carries out.</summary>
    public string PlanDigest { get; set; } = "";
    public string PlanId { get; set; } = "";
    public int PlanRevision { get; set; }
}

/// <summary>
/// The user's approval of one exact plan revision in one scope. It is consumed by use and
/// never stored: approvals are not reusable credentials.
/// </summary>
public sealed class PlanApproval
{
    public PlanApproval(string planId, int revision, string digest, ScopeToken scope, DateTime expiresUtc)
    {
        PlanId = planId; Revision = revision; Digest = digest; Scope = scope; ExpiresUtc = expiresUtc;
    }

    public string PlanId { get; }
    public int Revision { get; }
    public string Digest { get; }
    public ScopeToken Scope { get; }
    public DateTime ExpiresUtc { get; }
    public bool Used { get; internal set; }
    public bool Revoked { get; internal set; }
}

/// <summary>
/// A short-lived, revocable permission for named low-risk operations in one document (and
/// optionally one view), with element, use and warning limits. Never covers critical effects.
/// </summary>
public sealed class DelegatedPolicy
{
    public string Id { get; } = "pol-" + Guid.NewGuid().ToString("N").Substring(0, 10);
    public HashSet<string> Operations { get; }
    public ScopeToken Scope { get; }
    public bool SameViewOnly { get; set; }
    public int MaxElementsPerChange { get; set; } = 50;
    public int MaxElementsTotal { get; set; } = 500;
    public int MaxNewWarnings { get; set; }
    public DateTime ExpiresUtc { get; }
    public int ElementsUsed { get; internal set; }
    public int WarningsSeen { get; internal set; }
    public bool Revoked { get; internal set; }
    public string? RevokedBecause { get; internal set; }

    public DelegatedPolicy(IEnumerable<string> operations, ScopeToken scope, DateTime expiresUtc)
    {
        Operations = new HashSet<string>(operations, StringComparer.OrdinalIgnoreCase);
        Scope = scope;
        ExpiresUtc = expiresUtc;
    }
}

public enum AuthorityVerdict { Allowed, NeedsReview, Refused }

public sealed class AuthorityDecision
{
    public AuthorityDecision(AuthorityVerdict verdict, string reason) { Verdict = verdict; Reason = reason; }
    public AuthorityVerdict Verdict { get; }
    public string Reason { get; }
    public override string ToString() => $"{Verdict}: {Reason}";
}

/// <summary>
/// Decides whether a change may run now, must be reviewed, or is refused. Policy comes from the
/// registered operation and its arguments (effects), never from a saved node flag or a tool
/// name prefix. Missing approval is never consent.
/// </summary>
public sealed class Authority
{
    /// <summary>Longest a delegated policy may live.</summary>
    public static readonly TimeSpan MaxDelegation = TimeSpan.FromHours(2);
    /// <summary>How long an approval stays good if unused.</summary>
    public static readonly TimeSpan ApprovalLife = TimeSpan.FromMinutes(30);

    private readonly object _lock = new object();
    private readonly List<DelegatedPolicy> _policies = new List<DelegatedPolicy>();
    private readonly Func<DateTime> _now;

    public Authority(Func<DateTime>? now = null) => _now = now ?? (() => DateTime.UtcNow);

    public AuthorityMode Mode { get; set; } = AuthorityMode.Review;

    public IReadOnlyList<DelegatedPolicy> Policies { get { lock (_lock) return _policies.ToList(); } }

    /// <summary>Grants a delegated policy. Call only after the user confirmed it in Revit.</summary>
    public DelegatedPolicy Delegate(IEnumerable<string> operations, ScopeToken scope, TimeSpan life, int maxPerChange = 50, int maxTotal = 500, bool sameViewOnly = true)
    {
        if (life <= TimeSpan.Zero || life > MaxDelegation) throw new ArgumentException($"A delegation lasts at most {MaxDelegation.TotalHours:0} hours");
        var ops = operations.ToList();
        if (ops.Count == 0) throw new ArgumentException("Name the operations to delegate");
        var p = new DelegatedPolicy(ops, scope, _now() + life) { MaxElementsPerChange = maxPerChange, MaxElementsTotal = maxTotal, SameViewOnly = sameViewOnly };
        lock (_lock) _policies.Add(p);
        Mode = AuthorityMode.Delegated;
        return p;
    }

    public void Revoke(string policyId, string because)
    {
        lock (_lock)
            foreach (var p in _policies.Where(p => p.Id == policyId && !p.Revoked)) { p.Revoked = true; p.RevokedBecause = because; }
    }

    /// <summary>Stop: every delegation ends.</summary>
    public void RevokeAll(string because)
    {
        lock (_lock)
            foreach (var p in _policies.Where(p => !p.Revoked)) { p.Revoked = true; p.RevokedBecause = because; }
        if (Mode == AuthorityMode.Delegated) Mode = AuthorityMode.Review;
    }

    /// <summary>The scope moved on (document switched, reconnect): delegations bound to the old one end.</summary>
    public void ScopeChanged(ScopeToken? now)
    {
        lock (_lock)
            foreach (var p in _policies.Where(p => !p.Revoked))
            {
                var drift = p.Scope.Drift(now, ScopeDependency.Document);
                if (drift.Count > 0) { p.Revoked = true; p.RevokedBecause = drift[0]; }
            }
    }

    /// <summary>Records an approval the user just gave in a review.</summary>
    public PlanApproval Approve(string planId, int revision, string digest, ScopeToken scope) =>
        new PlanApproval(planId, revision, digest, scope, _now() + ApprovalLife);

    public AuthorityDecision Decide(ChangeRequest change, ScopeToken? current, PlanApproval? approval = null, int newWarnings = 0)
    {
        if (Mode == AuthorityMode.Inspect)
            return new AuthorityDecision(AuthorityVerdict.Refused, "Inspect mode allows reads only");
        var drift = change.Scope.Drift(current, ScopeDependency.Document);
        if (drift.Count > 0)
            return new AuthorityDecision(AuthorityVerdict.Refused, $"The task's scope is gone: {drift[0]}. Nothing was changed.");

        if (approval != null)
        {
            if (approval.Revoked) return new AuthorityDecision(AuthorityVerdict.NeedsReview, "The approval was revoked");
            if (approval.Used) return new AuthorityDecision(AuthorityVerdict.NeedsReview, "The approval was already used");
            if (_now() > approval.ExpiresUtc) return new AuthorityDecision(AuthorityVerdict.NeedsReview, "The approval expired");
            if (approval.PlanId != change.PlanId || approval.Revision != change.PlanRevision || approval.Digest != change.PlanDigest)
                return new AuthorityDecision(AuthorityVerdict.NeedsReview, "The plan changed since it was approved");
            var moved = approval.Scope.Drift(current, ScopeDependency.Document | ScopeDependency.View);
            if (moved.Count > 0) return new AuthorityDecision(AuthorityVerdict.NeedsReview, $"Approved in another scope: {moved[0]}");
            approval.Used = true;
            return new AuthorityDecision(AuthorityVerdict.Allowed, "Approved by the user for this plan revision");
        }

        if (change.Effects != CriticalEffect.None)
            return new AuthorityDecision(AuthorityVerdict.NeedsReview, $"{change.Effects} always needs your review");

        if (Mode == AuthorityMode.Delegated)
        {
            lock (_lock)
            {
                foreach (var p in _policies.Where(p => !p.Revoked))
                {
                    if (_now() > p.ExpiresUtc) { p.Revoked = true; p.RevokedBecause = "expired"; continue; }
                    if (!p.Operations.Contains(change.Operation)) continue;
                    if (p.Scope.Drift(current, p.SameViewOnly ? ScopeDependency.View : ScopeDependency.None).Count > 0) continue;
                    if (change.Elements > p.MaxElementsPerChange)
                        return new AuthorityDecision(AuthorityVerdict.NeedsReview, $"{change.Elements} elements is over the delegated limit of {p.MaxElementsPerChange}");
                    if (p.ElementsUsed + change.Elements > p.MaxElementsTotal)
                        return new AuthorityDecision(AuthorityVerdict.NeedsReview, "The delegation's element budget is used up");
                    if (newWarnings > p.MaxNewWarnings)
                    {
                        p.Revoked = true; p.RevokedBecause = $"{newWarnings} new warning(s)";
                        return new AuthorityDecision(AuthorityVerdict.NeedsReview, "New warnings ended the delegation");
                    }
                    p.ElementsUsed += change.Elements;
                    return new AuthorityDecision(AuthorityVerdict.Allowed, $"Delegated ({p.Id}, until {p.ExpiresUtc:HH:mm} UTC)");
                }
            }
        }
        return new AuthorityDecision(AuthorityVerdict.NeedsReview, "Needs your review");
    }
}
