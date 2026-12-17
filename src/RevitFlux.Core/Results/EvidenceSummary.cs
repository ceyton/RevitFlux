using System.Collections.Generic;
using System.Linq;

namespace RevitFlux.Core.Results;

/// <summary>
/// What a search actually checked. Each candidate carries the evidence it was judged by
/// (for example "solid" or "bbox"), and anything not searched is named, so a reply never
/// claims a stronger method than it used or a complete search when it stopped early.
/// </summary>
public sealed class EvidenceSummary
{
    private readonly Dictionary<string, int> _byEvidence = new Dictionary<string, int>();
    private readonly List<string> _gaps = new List<string>();

    public void Count(string evidence)
    {
        _byEvidence.TryGetValue(evidence, out var n);
        _byEvidence[evidence] = n + 1;
    }

    /// <summary>Something the search did not cover, in words ("12 elements have no bounding box").</summary>
    public void Gap(string text) => _gaps.Add(text);

    public IReadOnlyDictionary<string, int> ByEvidence => _byEvidence;
    public IReadOnlyList<string> Gaps => _gaps;
    public bool Complete => _gaps.Count == 0;

    /// <summary>The one method every result used, "mixed" when they differ, "none" without results.</summary>
    public string Method => _byEvidence.Count switch
    {
        0 => "none",
        1 => _byEvidence.Keys.First(),
        _ => "mixed"
    };
}
