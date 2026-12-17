using System.Collections.Generic;
using System.Linq;

namespace RevitFlux.Core.Results;

/// <summary>
/// Which phase a phase-dependent read uses, and why. A door's FromRoom/ToRoom only finds a
/// room that exists in the phase asked: the room's own phase is the relevant one, never simply
/// the last phase of the project.
/// </summary>
public static class PhaseChoice
{
    /// <param name="requested">Phase the caller named, if any (wins).</param>
    /// <param name="itemPhase">The phase the item (room) lives in, if known.</param>
    /// <param name="viewPhase">The active view's phase, if it has one.</param>
    /// <param name="lastPhase">The project's last phase: the old behaviour, now only a fallback.</param>
    public static (long phaseId, string source) Resolve(long? requested, long? itemPhase, long? viewPhase, long lastPhase)
    {
        if (requested is > 0) return (requested.Value, "requested");
        if (itemPhase is > 0) return (itemPhase.Value, "room");
        if (viewPhase is > 0) return (viewPhase.Value, "view");
        return (lastPhase, "last");
    }

    /// <summary>Groups items by the phase each resolves to, keeping item order.</summary>
    public static Dictionary<long, List<T>> Group<T>(IEnumerable<T> items, System.Func<T, long?> itemPhase,
        long? requested, long? viewPhase, long lastPhase) =>
        items.GroupBy(i => Resolve(requested, itemPhase(i), viewPhase, lastPhase).phaseId)
             .ToDictionary(g => g.Key, g => g.ToList());
}
