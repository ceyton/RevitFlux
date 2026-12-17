using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using RevitFlux.Core.Packages;

namespace RevitFlux.Core.Facades;

/// <summary>
/// A straight façade in its own frame: u runs along it from its start (mm), v up from its base,
/// and the outward side is the exterior. Everything is computed here in (u, v, out); only the
/// add-in turns a fin into model coordinates, at the very end.
/// </summary>
public sealed class FacadeInfo
{
    public long Id { get; set; }
    public string UniqueId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Plan point of u = 0 on the exterior face (mm).</summary>
    public P2 Origin { get; set; }
    /// <summary>Unit vector of +u in plan.</summary>
    public P2 Direction { get; set; } = new P2(1, 0);
    /// <summary>Unit vector out of the building (the exterior side) in plan.</summary>
    public P2 Outward { get; set; } = new P2(0, -1);
    public double Length { get; set; }
    public double Height { get; set; }
    /// <summary>Base elevation (mm, internal origin).</summary>
    public double BaseZ { get; set; }
    /// <summary>Compass bearing of the outward side (degrees from true north, clockwise), when known.</summary>
    public double? Bearing { get; set; }
    public List<FacadeGrid> Grids { get; set; } = new List<FacadeGrid>();
    public List<FacadeOpening> Openings { get; set; } = new List<FacadeOpening>();
    /// <summary>Changes when the façade moves, turns, or its length or height changes.</summary>
    public string Fingerprint { get; set; } = "";

    public P2 ToModel(double u, double outward) => Origin + Direction * u + Outward * outward;

    public string Orientation => Bearing is double b
        ? new[] { "N", "NE", "E", "SE", "S", "SW", "W", "NW" }[(int)Math.Round(((b % 360) + 360) % 360 / 45) % 8]
        : "unknown";
}

/// <summary>A grid axis crossing the façade (host or linked structure, already transformed).</summary>
public sealed class FacadeGrid
{
    public string Name { get; set; } = "";
    public long Id { get; set; }
    public double U { get; set; }
    /// <summary>The link it came from, or null for the host model.</summary>
    public string? Link { get; set; }
}

public sealed class FacadeOpening
{
    public long Id { get; set; }
    /// <summary>door, window, or other.</summary>
    public string Kind { get; set; } = "window";
    public string Name { get; set; } = "";
    public double U0 { get; set; }
    public double U1 { get; set; }
    public double V0 { get; set; }
    public double V1 { get; set; }
}

/// <summary>How fins are laid out. One set of settings is one option.</summary>
public sealed class FinSettings
{
    /// <summary>even (equal over the whole façade), bays (on the grids, even inside each bay), module (a fixed module, centred).</summary>
    [JsonProperty("strategy")] public string Strategy { get; set; } = "even";
    [JsonProperty("name", NullValueHandling = NullValueHandling.Ignore)] public string? Name { get; set; }
    [JsonProperty("spacing")] public double Spacing { get; set; } = 1200;
    [JsonProperty("depth")] public double Depth { get; set; } = 300;
    /// <summary>Fin thickness along the façade.</summary>
    [JsonProperty("width")] public double Width { get; set; } = 50;
    /// <summary>Degrees off square to the façade (positive turns toward +u).</summary>
    [JsonProperty("angle")] public double Angle { get; set; }
    /// <summary>Gap between the façade face and the fin.</summary>
    [JsonProperty("standoff")] public double Standoff { get; set; } = 50;
    [JsonProperty("startOffset")] public double StartOffset { get; set; } = 300;
    [JsonProperty("endOffset")] public double EndOffset { get; set; } = 300;
    /// <summary>Fin height below the façade top and above its base.</summary>
    [JsonProperty("topOffset")] public double TopOffset { get; set; }
    [JsonProperty("bottomOffset")] public double BottomOffset { get; set; }
    /// <summary>full (fins over the whole height) or clearOpenings (stop above door heads: not built, reported).</summary>
    [JsonProperty("endCondition")] public string EndCondition { get; set; } = "full";
    /// <summary>Opening kinds kept clear, and how far (mm) each side.</summary>
    [JsonProperty("clearKinds")] public List<string> ClearKinds { get; set; } = new List<string> { "door" };
    [JsonProperty("clearance")] public double Clearance { get; set; } = 300;
    /// <summary>Distance kept clear at each end of the façade (a corner detail).</summary>
    [JsonProperty("corner")] public double Corner { get; set; }
    /// <summary>More u ranges to keep clear [[u0, u1]].</summary>
    [JsonProperty("exclude")] public List<double[]> Exclude { get; set; } = new List<double[]>();
    /// <summary>The widest gap tolerated where a clear zone removed fins: spacing × this.</summary>
    [JsonProperty("maxGapFactor")] public double MaxGapFactor { get; set; } = 1.6;

    public FinSettings Copy() => JsonConvert.DeserializeObject<FinSettings>(JsonConvert.SerializeObject(this))!;
}

/// <summary>What the architect fixed on top of an option: locked bays, per-fin overrides.</summary>
public sealed class FinOverrides
{
    /// <summary>Bays whose fins stay exactly as they are (bay key, e.g. "B|C").</summary>
    [JsonProperty("locked")] public List<string> LockedBays { get; set; } = new List<string>();
    /// <summary>Per fin key: depth, angle, width, or omit.</summary>
    [JsonProperty("fins")] public Dictionary<string, FinOverride> Fins { get; set; } = new Dictionary<string, FinOverride>();
}

public sealed class FinOverride
{
    [JsonProperty("depth", NullValueHandling = NullValueHandling.Ignore)] public double? Depth { get; set; }
    [JsonProperty("angle", NullValueHandling = NullValueHandling.Ignore)] public double? Angle { get; set; }
    [JsonProperty("width", NullValueHandling = NullValueHandling.Ignore)] public double? Width { get; set; }
    [JsonProperty("omit", DefaultValueHandling = DefaultValueHandling.Ignore)] public bool Omit { get; set; }
}

public sealed class Fin
{
    /// <summary>Stable identity: bay and index (bays), or the strategy's index. Never a position.</summary>
    [JsonProperty("key")] public string Key { get; set; } = "";
    [JsonProperty("u")] public double U { get; set; }
    [JsonProperty("depth")] public double Depth { get; set; }
    [JsonProperty("width")] public double Width { get; set; }
    [JsonProperty("angle")] public double Angle { get; set; }
    [JsonProperty("v0")] public double V0 { get; set; }
    [JsonProperty("v1")] public double V1 { get; set; }
    [JsonProperty("bay")] public string Bay { get; set; } = "";
    [JsonProperty("source", DefaultValueHandling = DefaultValueHandling.Ignore)] public string? Source { get; set; }

    public bool SameShape(Fin o, double tol = 0.5) =>
        Math.Abs(U - o.U) <= tol && Math.Abs(Depth - o.Depth) <= tol && Math.Abs(Width - o.Width) <= tol
        && Math.Abs(Angle - o.Angle) <= 0.05 && Math.Abs(V0 - o.V0) <= tol && Math.Abs(V1 - o.V1) <= tol;
}

public sealed class FinBay
{
    public string Key { get; set; } = "";
    public double U0 { get; set; }
    public double U1 { get; set; }
    public int Fins { get; set; }
    public List<string> Flags { get; } = new List<string>();
}

public sealed class FinMetrics
{
    [JsonProperty("count")] public int Count { get; set; }
    /// <summary>Distinct gaps between fins (1 mm): each is a different panel or bracket.</summary>
    [JsonProperty("uniqueWidths")] public int UniqueWidths { get; set; }
    [JsonProperty("maxDeviation")] public double MaxDeviation { get; set; }
    [JsonProperty("meanDeviation")] public double MeanDeviation { get; set; }
    /// <summary>Fins the layout would have put in a clear zone, left out.</summary>
    [JsonProperty("clearanceConflicts")] public int ClearanceConflicts { get; set; }
    /// <summary>Gaps wider than spacing × maxGapFactor.</summary>
    [JsonProperty("wideGaps")] public int WideGaps { get; set; }
    [JsonProperty("volumeM3")] public double VolumeM3 { get; set; }
    [JsonProperty("lengthM")] public double LengthM { get; set; }

    public static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
}

public sealed class FinOption
{
    public string Name { get; set; } = "";
    public FinSettings Settings { get; set; } = new FinSettings();
    public List<Fin> Fins { get; } = new List<Fin>();
    public List<FinBay> Bays { get; } = new List<FinBay>();
    public FinMetrics Metrics { get; set; } = new FinMetrics();
    /// <summary>Constraints the option does not meet, each explained.</summary>
    public List<string> Unresolved { get; } = new List<string>();
    /// <summary>True when the option cannot be built at all.</summary>
    public bool Infeasible { get; set; }
    public string Digest { get; set; } = "";
}
