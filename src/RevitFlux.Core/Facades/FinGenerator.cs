using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace RevitFlux.Core.Facades;

/// <summary>
/// Lays fins out on a façade, deterministically: the same façade, settings and overrides give
/// the same fins with the same keys. Keys name the bay and the place in it, so moving one grid
/// changes only the bays on either side of it.
/// </summary>
public static class FinGenerator
{
    public const string StartName = "start";
    public const string EndName = "end";

    public static FinOption Generate(FacadeInfo facade, FinSettings settings, FinOverrides? overrides = null, IEnumerable<Fin>? previous = null)
    {
        overrides ??= new FinOverrides();
        var option = new FinOption { Name = settings.Name ?? settings.Strategy, Settings = settings };
        var start = Math.Max(settings.StartOffset, settings.Corner);
        var end = facade.Length - Math.Max(settings.EndOffset, settings.Corner);
        var v0 = settings.BottomOffset;
        var v1 = facade.Height - settings.TopOffset;

        if (settings.Spacing < settings.Width * 2 || settings.Spacing <= 0)
            return Infeasible(option, facade, $"spacing {F(settings.Spacing)} mm is less than two fin widths ({F(settings.Width * 2)} mm)");
        if (end - start < settings.Width)
            return Infeasible(option, facade, $"no room for a fin: the offsets and corner zones ({F(start)} + {F(facade.Length - end)} mm) take the whole {F(facade.Length)} mm façade");
        if (v1 - v0 <= 0)
            return Infeasible(option, facade, "the top and bottom offsets leave no height for a fin");
        if (settings.EndCondition != "full")
            option.Unresolved.Add($"end condition '{settings.EndCondition}' is not built: fins run the full height");

        // Bays: the grids inside the usable range, with the range's ends.
        var grids = facade.Grids.Where(g => g.U > start + 1 && g.U < end - 1).OrderBy(g => g.U).ThenBy(g => g.Name, StringComparer.Ordinal).ToList();
        var bounds = new List<(string name, double u)> { (StartName, start) };
        bounds.AddRange(grids.Select(g => (g.Name, g.U)));
        bounds.Add((EndName, end));
        for (var i = 0; i + 1 < bounds.Count; i++)
            option.Bays.Add(new FinBay { Key = bounds[i].name + "|" + bounds[i + 1].name, U0 = bounds[i].u, U1 = bounds[i + 1].u });
        string BayOf(double u) => option.Bays.FirstOrDefault(b => u >= b.U0 - 0.5 && u < b.U1 - 0.5)?.Key ?? option.Bays.Last().Key;

        // Candidates.
        var candidates = new List<(string key, double u, string bay)>();
        switch (settings.Strategy)
        {
            case "bays":
                if (grids.Count == 0) option.Unresolved.Add("no grid axis crosses the façade: the bays layout is the even layout here");
                for (var i = 0; i < bounds.Count; i++)
                    candidates.Add(("@" + bounds[i].name, bounds[i].u, i == bounds.Count - 1 ? option.Bays.Last().Key : option.Bays[i].Key));
                foreach (var bay in option.Bays)
                {
                    var w = bay.U1 - bay.U0;
                    var n = Math.Max(0, (int)Math.Round(w / settings.Spacing) - 1);
                    for (var k = 1; k <= n; k++) candidates.Add((bay.Key + "#" + k, bay.U0 + w * k / (n + 1), bay.Key));
                    if (w < settings.Width * 2 + 20)
                        option.Unresolved.Add($"bay {bay.Key} is {F(w)} mm: too narrow for fins on both grids");
                }
                break;
            case "module":
            {
                var n = (int)Math.Floor((end - start) / settings.Spacing + 1e-9);
                var first = start + ((end - start) - n * settings.Spacing) / 2;
                for (var k = 0; k <= n; k++) candidates.Add(("m#" + k, first + k * settings.Spacing, ""));
                break;
            }
            case "even":
            {
                var n = Math.Max(1, (int)Math.Round((end - start) / settings.Spacing));
                for (var k = 0; k <= n; k++) candidates.Add(("e#" + k, start + (end - start) * k / n, ""));
                break;
            }
            default:
                return Infeasible(option, facade, $"unknown strategy '{settings.Strategy}': even, bays or module");
        }

        // Clear zones: corners, exclusions, openings of the kinds kept clear.
        var zones = new List<(double u0, double u1, string why)>();
        if (settings.Corner > 0)
        {
            zones.Add((0, settings.Corner, "corner"));
            zones.Add((facade.Length - settings.Corner, facade.Length, "corner"));
        }
        foreach (var x in settings.Exclude.Where(x => x != null && x.Length == 2)) zones.Add((Math.Min(x[0], x[1]), Math.Max(x[0], x[1]), "excluded"));
        foreach (var o in facade.Openings.Where(o => settings.ClearKinds.Contains(o.Kind, StringComparer.OrdinalIgnoreCase)))
            zones.Add((o.U0 - settings.Clearance, o.U1 + settings.Clearance, $"{o.Kind} {o.Name}".Trim()));

        var locked = new HashSet<string>(overrides.LockedBays, StringComparer.Ordinal);
        var prior = (previous ?? Enumerable.Empty<Fin>()).ToList();
        foreach (var bay in locked)
        {
            if (option.Bays.All(b => b.Key != bay))
                option.Unresolved.Add($"locked bay {bay} no longer exists (a grid was renamed or left the façade): its fins are not kept");
            else if (prior.All(f => f.Bay != bay))
                option.Unresolved.Add($"bay {bay} is locked but has no fins yet: lock it after the first apply");
        }

        foreach (var (key, u, bayHint) in candidates)
        {
            var bay = settings.Strategy == "bays" ? bayHint : BayOf(u);
            if (locked.Contains(bay)) continue;
            var fin = new Fin { Key = key, U = Math.Round(u, 1), Depth = settings.Depth, Width = settings.Width, Angle = settings.Angle, V0 = v0, V1 = v1, Bay = bay };
            if (overrides.Fins.TryGetValue(key, out var ov))
            {
                if (ov.Omit) { Flag(option, bay, "fin omitted by hand"); continue; }
                if (ov.Depth is double d) fin.Depth = d;
                if (ov.Angle is double a) fin.Angle = a;
                if (ov.Width is double wd) fin.Width = wd;
                fin.Source = "override";
                Flag(option, bay, "overridden");
            }
            var hit = zones.FirstOrDefault(z => fin.U + fin.Width / 2 > z.u0 && fin.U - fin.Width / 2 < z.u1);
            if (hit.why != null)
            {
                option.Metrics.ClearanceConflicts++;
                Flag(option, bay, "clear zone: " + hit.why);
                continue;
            }
            option.Fins.Add(fin);
        }
        foreach (var f in prior.Where(f => locked.Contains(f.Bay) && option.Bays.Any(b => b.Key == f.Bay)))
        {
            var copy = JsonConvert.DeserializeObject<Fin>(JsonConvert.SerializeObject(f))!;
            copy.Source = "locked";
            option.Fins.Add(copy);
            Flag(option, f.Bay, "locked");
        }
        option.Fins.Sort((a, b) => a.U != b.U ? a.U.CompareTo(b.U) : string.CompareOrdinal(a.Key, b.Key));
        if (option.Fins.Count == 0)
            return Infeasible(option, facade, "every fin falls in a clear zone: reduce the clearance or the corner zones, or add exclusions elsewhere");

        Measure(option, facade);
        option.Digest = Hash(JsonConvert.SerializeObject(option.Fins) + "|" + JsonConvert.SerializeObject(settings) + "|" + facade.Fingerprint);
        return option;
    }

    /// <summary>Several options on one façade, same overrides; their names are made unique.</summary>
    public static List<FinOption> Study(FacadeInfo facade, IEnumerable<FinSettings> variants, FinOverrides? overrides = null, IEnumerable<Fin>? previous = null)
    {
        var result = new List<FinOption>();
        var prior = previous?.ToList();
        foreach (var s in variants)
        {
            var o = Generate(facade, s, overrides, prior);
            var name = o.Name;
            for (var n = 2; result.Any(r => r.Name == name); n++) name = o.Name + " " + n;
            o.Name = name;
            result.Add(o);
        }
        return result;
    }

    /// <summary>Three layouts to compare when the architect names none: even, on the structural bays, a fixed module.</summary>
    public static List<FinSettings> DefaultVariants(FinSettings basis) =>
        new[] { "even", "bays", "module" }.Select(s => { var c = basis.Copy(); c.Strategy = s; c.Name = s; return c; }).ToList();

    private static void Measure(FinOption option, FacadeInfo facade)
    {
        var s = option.Settings;
        var m = option.Metrics;
        var fins = option.Fins;
        m.Count = fins.Count;
        var gaps = fins.Zip(fins.Skip(1), (a, b) => (a, b, gap: b.U - a.U)).ToList();
        m.UniqueWidths = gaps.Select(g => Math.Round(g.gap)).Distinct().Count();
        if (gaps.Count > 0)
        {
            m.MaxDeviation = Math.Round(gaps.Max(g => Math.Abs(g.gap - s.Spacing)), 1);
            m.MeanDeviation = Math.Round(gaps.Average(g => Math.Abs(g.gap - s.Spacing)), 1);
        }
        foreach (var (a, b, gap) in gaps)
        {
            if (gap < (a.Width + b.Width) / 2 + 1)
                option.Unresolved.Add($"fins {a.Key} and {b.Key} collide ({F(gap)} mm apart)");
            else if (gap > s.Spacing * s.MaxGapFactor)
            {
                m.WideGaps++;
                option.Unresolved.Add($"{F(gap)} mm gap between {a.Key} and {b.Key} (more than {F(s.Spacing * s.MaxGapFactor)})");
            }
        }
        m.VolumeM3 = Math.Round(fins.Sum(f => f.Depth * f.Width * (f.V1 - f.V0)) / 1e9, 3);
        m.LengthM = Math.Round(fins.Sum(f => f.V1 - f.V0) / 1000, 2);
        foreach (var bay in option.Bays) bay.Fins = fins.Count(f => f.Bay == bay.Key);
    }

    private static void Flag(FinOption option, string bay, string flag)
    {
        var b = option.Bays.FirstOrDefault(x => x.Key == bay);
        if (b != null && !b.Flags.Contains(flag)) b.Flags.Add(flag);
    }

    private static FinOption Infeasible(FinOption option, FacadeInfo facade, string why)
    {
        option.Infeasible = true;
        option.Unresolved.Insert(0, "infeasible: " + why);
        option.Fins.Clear();
        option.Digest = Hash("infeasible|" + why + "|" + facade.Fingerprint);
        return option;
    }

    internal static string F(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);

    public static string Hash(string text)
    {
        using var sha = SHA256.Create();
        return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(text)).Take(6).Select(b => b.ToString("x2")));
    }
}
