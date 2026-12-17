using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitFlux.Core.Graphs;

/// <summary>
/// Decides whether a graph may delete what its previous run created before running again.
/// Outputs are known by UniqueId (numeric ids are only handles for this session). Deleting
/// them can take other elements with it (tags, dimensions, hosted work someone added by hand):
/// that collateral is never deleted silently.
/// </summary>
public sealed class ReplacePlan
{
    /// <summary>Previous outputs still in the model.</summary>
    public IReadOnlyList<string> Present { get; }
    /// <summary>Previous outputs the user already deleted or that went with something else.</summary>
    public int Missing { get; }
    /// <summary>Elements the delete would also remove that the graph did not create.</summary>
    public IReadOnlyList<string> Collateral { get; }
    public bool NeedsReview => Collateral.Count > 0;

    private ReplacePlan(IReadOnlyList<string> present, int missing, IReadOnlyList<string> collateral)
    {
        Present = present;
        Missing = missing;
        Collateral = collateral;
    }

    /// <param name="owned">UniqueIds the previous run created.</param>
    /// <param name="exists">Whether an output is still in the model.</param>
    /// <param name="cascade">UniqueIds a probe delete of the present outputs removed (outputs included).</param>
    public static ReplacePlan Make(IEnumerable<string> owned, Func<string, bool> exists, Func<IReadOnlyList<string>, IEnumerable<string>> cascade)
    {
        var all = owned.Distinct(StringComparer.Ordinal).ToList();
        var present = all.Where(exists).ToList();
        if (present.Count == 0) return new ReplacePlan(present, all.Count, Array.Empty<string>());
        var mine = new HashSet<string>(all, StringComparer.Ordinal);
        var collateral = cascade(present).Where(u => !mine.Contains(u)).Distinct(StringComparer.Ordinal).ToList();
        return new ReplacePlan(present, all.Count - present.Count, collateral);
    }
}
