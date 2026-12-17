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
    public AuthorityDecision(AuthorityVerdict verdict, string reason, string? policyId = null) { Verdict = verdict; Reason = reason; PolicyId = policyId; }
    public AuthorityVerdict Verdict { get; }
    public string Reason { get; }
    /// <summary>The delegation that allowed the change, when one did.</summary>
    public string? PolicyId { get; }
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

    /// <summary>Operations that check a delegation before asking. Only these can be delegated:
    /// any other change keeps its own confirmation.</summary>
    public static readonly IReadOnlyDictionary<string, string> Delegable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["tag_elements"] = "place tags like an approved example (tag_elements exampleTagId)",
    };

    /// <summary>Short names for the status panel.</summary>
    public static readonly IReadOnlyDictionary<string, string> DelegableLabel = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["tag_elements"] = "tags like the example",
    };

    private readonly object _lock = new object();
    private readonly List<DelegatedPolicy> _policies = new List<DelegatedPolicy>();

    /// <summary>A delegation started, ended or used some of its budget. Raised outside the lock,
    /// on the thread that made the change.</summary>
    public event Action? Changed;

    private void Raise()
    {
        try { Changed?.Invoke(); } catch { /* UI only */ }
    }

    /// <summary>Delegations in force now (expired ones end here).</summary>
    public IReadOnlyList<DelegatedPolicy> Active()
    {
        bool ended;
        List<DelegatedPolicy> live;
        lock (_lock)
        {
            ended = ExpireLocked();
            live = _policies.Where(p => !p.Revoked).ToList();
        }
        if (ended) Raise();
        return live;
    }

    /// <summary>The delegation that ended last, and why (for the panel and status).</summary>
    public DelegatedPolicy? LastEnded()
    {
        lock (_lock) return _policies.LastOrDefault(p => p.Revoked);
    }

    private bool ExpireLocked()
    {
        var ended = false;
        foreach (var p in _policies.Where(p => !p.Revoked && _now() > p.ExpiresUtc))
        {
            p.Revoked = true; p.RevokedBecause = "time is up"; ended = true;
        }
        if (ended && Mode == AuthorityMode.Delegated && _policies.All(p => p.Revoked)) Mode = AuthorityMode.Review;
        // Keep the list short: the last few ended ones are enough to say why.
        while (_policies.Count > 20 && _policies.FindIndex(p => p.Revoked) is var i && i >= 0) _policies.RemoveAt(i);
        return ended;
    }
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
        if (maxPerChange < 1 || maxTotal < maxPerChange) throw new ArgumentException("Limits: at least 1 per change, and the total at least that");
        if (Mode == AuthorityMode.Inspect) throw new InvalidOperationException("Inspect mode allows reads only");
        var p = new DelegatedPolicy(ops, scope, _now() + life) { MaxElementsPerChange = maxPerChange, MaxElementsTotal = maxTotal, SameViewOnly = sameViewOnly };
        lock (_lock)
        {
            _policies.Add(p);
            Mode = AuthorityMode.Delegated;
        }
        Raise();
        return p;
    }

    /// <summary>Ends one delegation. False when it is unknown or already over.</summary>
    public bool Revoke(string policyId, string because)
    {
        var ended = false;
        lock (_lock)
        {
            foreach (var p in _policies.Where(p => p.Id == policyId && !p.Revoked)) { p.Revoked = true; p.RevokedBecause = because; ended = true; }
            if (ended && Mode == AuthorityMode.Delegated && _policies.All(p => p.Revoked)) Mode = AuthorityMode.Review;
        }
        if (ended) Raise();
        return ended;
    }

    /// <summary>Stop: every delegation ends.</summary>
    public void RevokeAll(string because)
    {
        var ended = false;
        lock (_lock)
        {
            foreach (var p in _policies.Where(p => !p.Revoked)) { p.Revoked = true; p.RevokedBecause = because; ended = true; }
            if (Mode == AuthorityMode.Delegated) Mode = AuthorityMode.Review;
        }
        if (ended) Raise();
    }

    /// <summary>The scope moved on (document switched, reconnect): delegations bound to the old one end.</summary>
    public void ScopeChanged(ScopeToken? now)
    {
        var ended = false;
        lock (_lock)
        {
            foreach (var p in _policies.Where(p => !p.Revoked))
            {
                var drift = p.Scope.Drift(now, ScopeDependency.Document);
                if (drift.Count > 0) { p.Revoked = true; p.RevokedBecause = drift[0]; ended = true; }
            }
            if (ended && Mode == AuthorityMode.Delegated && _policies.All(p => p.Revoked)) Mode = AuthorityMode.Review;
        }
        if (ended) Raise();
    }

    /// <summary>After a delegated change: more new warnings than the policy allows end it.</summary>
    public bool NoteWarnings(string? policyId, int newWarnings)
    {
        if (policyId == null || newWarnings <= 0) return false;
        var ended = false;
        lock (_lock)
        {
            foreach (var p in _policies.Where(p => p.Id == policyId && !p.Revoked))
            {
                p.WarningsSeen += newWarnings;
                if (p.WarningsSeen > p.MaxNewWarnings) { p.Revoked = true; p.RevokedBecause = $"{p.WarningsSeen} new warning(s)"; ended = true; }
            }
            if (ended && Mode == AuthorityMode.Delegated && _policies.All(p => p.Revoked)) Mode = AuthorityMode.Review;
        }
        if (ended) Raise();
        return ended;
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
            AuthorityDecision? decided = null;
            var changed = false;
            lock (_lock)
            {
                changed = ExpireLocked();
                foreach (var p in _policies.Where(p => !p.Revoked))
                {
                    if (!p.Operations.Contains(change.Operation)) continue;
                    if (p.Scope.Drift(current, p.SameViewOnly ? ScopeDependency.View : ScopeDependency.None).Count > 0) continue;
                    if (change.Elements > p.MaxElementsPerChange)
                        decided = new AuthorityDecision(AuthorityVerdict.NeedsReview, $"{change.Elements} elements is over the delegated limit of {p.MaxElementsPerChange}");
                    else if (p.ElementsUsed + change.Elements > p.MaxElementsTotal)
                        decided = new AuthorityDecision(AuthorityVerdict.NeedsReview, "The delegation's element budget is used up");
                    else if (newWarnings > p.MaxNewWarnings)
                    {
                        p.Revoked = true; p.RevokedBecause = $"{newWarnings} new warning(s)";
                        if (_policies.All(x => x.Revoked)) Mode = AuthorityMode.Review;
                        decided = new AuthorityDecision(AuthorityVerdict.NeedsReview, "New warnings ended the delegation");
                    }
                    else
                    {
                        p.ElementsUsed += change.Elements;
                        decided = new AuthorityDecision(AuthorityVerdict.Allowed, $"Delegated ({p.Id}, until {p.ExpiresUtc:HH:mm} UTC)", p.Id);
                    }
                    changed = true;
                    break;
                }
            }
            if (changed) Raise();
            if (decided != null) return decided;
        }
        return new AuthorityDecision(AuthorityVerdict.NeedsReview, "Needs your review");
    }
}
