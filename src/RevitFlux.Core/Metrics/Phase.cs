using System;
using System.Diagnostics;

namespace RevitFlux.Core.Metrics;

/// <summary>Times named parts of a call into the current <see cref="Session.CallReport"/>.</summary>
public static class Phase
{
    /// <summary>using (Phase.Time("index")) { ... } adds the elapsed ms to the call's phase.</summary>
    public static IDisposable Time(string name) => new Timer(name);

    private sealed class Timer : IDisposable
    {
        private readonly string _name;
        private readonly Session.CallReport? _report;
        private readonly long _start = Stopwatch.GetTimestamp();
        public Timer(string name) { _name = name; _report = Session.CallReport.Current; }
        public void Dispose() => _report?.AddPhase(_name, (Stopwatch.GetTimestamp() - _start) * 1000 / Stopwatch.Frequency);
    }
}
