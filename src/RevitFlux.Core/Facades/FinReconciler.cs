using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Security;
using RevitFlux.Core.Storage;

namespace RevitFlux.Core.Facades;

/// <summary>A fin this workflow placed: what it was told to be and what the element was then.</summary>
public sealed class FinRecord
{
    [JsonProperty("fin")] public Fin Fin { get; set; } = new Fin();
    [JsonProperty("element")] public string ElementUid { get; set; } = "";
    /// <summary>The element's fingerprint after placing it: a different one later is a hand edit.</summary>
    [JsonProperty("fingerprint")] public string Fingerprint { get; set; } = "";
}

/// <summary>The fins built on one façade in one model, and what the architect fixed.</summary>
public sealed class FacadeStudy
{
    [JsonProperty("format")] public int Format { get; set; } = 1;
    [JsonProperty("model")] public string Model { get; set; } = "";
    [JsonProperty("facade")] public string FacadeUid { get; set; } = "";
    [JsonProperty("facadeFingerprint")] public string FacadeFingerprint { get; set; } = "";
    [JsonProperty("option", NullValueHandling = NullValueHandling.Ignore)] public string? Option { get; set; }
    [JsonProperty("settings", NullValueHandling = NullValueHandling.Ignore)] public FinSettings? Settings { get; set; }
    [JsonProperty("overrides")] public FinOverrides Overrides { get; set; } = new FinOverrides();
    /// <summary>Family type the fins are placed with ("Family: Type").</summary>
    [JsonProperty("type", NullValueHandling = NullValueHandling.Ignore)] public string? FamilyType { get; set; }
    [JsonProperty("fins")] public Dictionary<string, FinRecord> Fins { get; set; } = new Dictionary<string, FinRecord>();
    /// <summary>The options of the last study, by name: apply picks one of them.</summary>
    [JsonProperty("studied")] public List<FinSettings> Studied { get; set; } = new List<FinSettings>();
    [JsonProperty("version")] public int Version { get; set; }
}

[JsonConverter(typeof(StringEnumConverter), true)]
public enum FinAction
{
    /// <summary>Built and as planned: nothing written.</summary>
    Keep,
    Create,
    /// <summary>Built by this workflow and planned elsewhere: moved or reshaped in place (same element).</summary>
    Update,
    /// <summary>Built by this workflow and no longer planned.</summary>
    Delete,
    /// <summary>Someone edited it by hand since: left as it is (resolve to replace).</summary>
    HandEdited,
    /// <summary>Someone deleted it: not made again unless asked (restore).</summary>
    Missing
}

public sealed class FinStep
{
    public FinAction Action { get; set; }
    public string Key { get; set; } = "";
    public Fin? Planned { get; set; }
    public FinRecord? Record { get; set; }
    public string Bay => Planned?.Bay ?? Record?.Fin.Bay ?? "";
}

public sealed class FinPlan
{
    public List<FinStep> Steps { get; } = new List<FinStep>();
    public int Writes => Steps.Count(s => s.Action is FinAction.Create or FinAction.Update or FinAction.Delete);
    public Dictionary<FinAction, int> Counts => Steps.GroupBy(s => s.Action).ToDictionary(g => g.Key, g => g.Count());
    /// <summary>Bays with any write: what the architect looks at.</summary>
    public List<string> AffectedBays => Steps.Where(s => s.Action is FinAction.Create or FinAction.Update or FinAction.Delete)
        .Select(s => s.Bay).Where(b => b.Length > 0).Distinct().OrderBy(b => b, StringComparer.Ordinal).ToList();
}

/// <summary>
/// What applying an option changes, fin by fin, against what was built before. Unchanged fins
/// are kept (an unchanged rerun writes nothing); hand-edited and deleted fins are left as the
/// architect left them unless told otherwise.
/// </summary>
public static class FinReconciler
{
    /// <param name="current">Element UniqueId -> its fingerprint now, or null when it is gone.</param>
    public static FinPlan Plan(FinOption option, FacadeStudy study, Func<string, string?> current, FacadeInfo facade, bool replaceEdited = false, bool restore = false)
    {
        var plan = new FinPlan();
        var moved = study.FacadeFingerprint.Length > 0 && study.FacadeFingerprint != facade.Fingerprint;
        var planned = option.Fins.ToDictionary(f => f.Key, StringComparer.Ordinal);
        foreach (var fin in option.Fins)
        {
            if (!study.Fins.TryGetValue(fin.Key, out var record))
            {
                plan.Steps.Add(new FinStep { Action = FinAction.Create, Key = fin.Key, Planned = fin });
                continue;
            }
            var now = current(record.ElementUid);
            if (now == null)
            {
                plan.Steps.Add(new FinStep { Action = restore ? FinAction.Create : FinAction.Missing, Key = fin.Key, Planned = fin, Record = record });
                continue;
            }
            if (now != record.Fingerprint && !replaceEdited)
            {
                plan.Steps.Add(new FinStep { Action = FinAction.HandEdited, Key = fin.Key, Planned = fin, Record = record });
                continue;
            }
            var same = !moved && now == record.Fingerprint && record.Fin.SameShape(fin);
            plan.Steps.Add(new FinStep { Action = same ? FinAction.Keep : FinAction.Update, Key = fin.Key, Planned = fin, Record = record });
        }
        foreach (var pair in study.Fins.Where(p => !planned.ContainsKey(p.Key)).OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var now = current(pair.Value.ElementUid);
            if (now == null) continue; // already gone: nothing to delete, the record is dropped
            plan.Steps.Add(new FinStep
            {
                Action = now != pair.Value.Fingerprint && !replaceEdited ? FinAction.HandEdited : FinAction.Delete,
                Key = pair.Key, Record = pair.Value
            });
        }
        return plan;
    }
}

/// <summary>Studies in ~/.revitflux/facades/study-&lt;hash of model + façade&gt;.json.</summary>
public sealed class FacadeStore
{
    public FacadeStore(string? folder = null) => Folder = folder ?? Path.Combine(CortexSettings.HomeFolder, "facades");
    public string Folder { get; }

    private string PathOf(string model, string facade)
    {
        using var sha = SHA256.Create();
        var hash = string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(model + "|" + facade)).Take(8).Select(b => b.ToString("x2")));
        return Path.Combine(Folder, "study-" + hash + ".json");
    }

    public FacadeStudy Load(string model, string facade) =>
        AtomicFile.Read<FacadeStudy>(PathOf(model, facade)) ?? new FacadeStudy { Model = model, FacadeUid = facade };

    /// <summary>The model was saved for the first time: what was built on its façades is kept under the new key.</summary>
    public int MoveModel(string from, string to)
    {
        if (!Directory.Exists(Folder)) return 0;
        return Directory.GetFiles(Folder, "study-*.json").Count(file =>
            AtomicFile.Read<FacadeStudy>(file) is { } s && s.Model == from
            && AtomicFile.Rekey<FacadeStudy>(file, PathOf(to, s.FacadeUid), x => x.Model = to));
    }

    public FacadeStudy Update(string model, string facade, Action<FacadeStudy> change) =>
        AtomicFile.Update<FacadeStudy>(PathOf(model, facade), s =>
        {
            var study = s ?? new FacadeStudy { Model = model, FacadeUid = facade };
            change(study);
            return study;
        });
}

/// <summary>Compact comparison and an elevation sketch of the options.</summary>
public static class FinReport
{
    public static JObject Compare(IList<FinOption> options, FinOption? current = null)
    {
        var rows = new JArray();
        foreach (var o in options)
        {
            var m = o.Metrics;
            var row = new JObject
            {
                ["option"] = o.Name, ["strategy"] = o.Settings.Strategy, ["fins"] = m.Count, ["uniqueWidths"] = m.UniqueWidths,
                ["maxDeviation"] = m.MaxDeviation, ["clearanceConflicts"] = m.ClearanceConflicts, ["wideGaps"] = m.WideGaps,
                ["volumeM3"] = m.VolumeM3, ["lengthM"] = m.LengthM, ["digest"] = o.Digest
            };
            if (o.Infeasible) row["infeasible"] = true;
            if (o.Unresolved.Count > 0) row["unresolved"] = new JArray(o.Unresolved.Take(10));
            if (o.Unresolved.Count > 10) row["unresolvedOmitted"] = o.Unresolved.Count - 10;
            var flagged = o.Bays.Where(b => b.Flags.Count > 0).ToList();
            if (flagged.Count > 0) row["bays"] = new JArray(flagged.Select(b => $"{b.Key}: {b.Fins} fins, {string.Join(", ", b.Flags)}"));
            rows.Add(row);
        }
        return new JObject
        {
            ["options"] = rows,
            ["notAssessed"] = "daylight, cost, code compliance and constructability need their own analysis and inputs; these numbers are geometry only"
        };
    }

    /// <summary>An SVG elevation of each option, one strip per option: façade, grids, openings, clear zones, fins, changed bays.</summary>
    public static string Svg(FacadeInfo facade, IList<FinOption> options, IDictionary<string, FinPlan>? plans = null)
    {
        const double W = 1000, strip = 140, pad = 30;
        var k = (W - 2 * pad) / Math.Max(1, facade.Length);
        var vk = Math.Min(k, (strip - 50) / Math.Max(1, facade.Height));
        var sb = new StringBuilder();
        var h = options.Count * strip + 20;
        sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{W}\" height=\"{N(h)}\" font-family=\"Segoe UI, sans-serif\" font-size=\"11\">");
        sb.Append($"<rect width=\"{W}\" height=\"{N(h)}\" fill=\"#fff\"/>");
        for (var i = 0; i < options.Count; i++)
        {
            var o = options[i];
            var top = i * strip + 24;
            var baseY = top + facade.Height * vk;
            double X(double u) => pad + u * k;
            sb.Append($"<text x=\"{pad}\" y=\"{N(top - 8)}\" font-weight=\"600\">{Esc(o.Name)}: {o.Metrics.Count} fins, {o.Metrics.UniqueWidths} widths, max deviation {N(o.Metrics.MaxDeviation)} mm{(o.Infeasible ? " (infeasible)" : "")}</text>");
            if (plans != null && plans.TryGetValue(o.Name, out var plan))
                foreach (var bay in o.Bays.Where(b => plan.AffectedBays.Contains(b.Key)))
                    sb.Append($"<rect x=\"{N(X(bay.U0))}\" y=\"{N(top)}\" width=\"{N((bay.U1 - bay.U0) * k)}\" height=\"{N(facade.Height * vk)}\" fill=\"#0D99FF\" fill-opacity=\"0.12\"/>");
            sb.Append($"<rect x=\"{N(X(0))}\" y=\"{N(top)}\" width=\"{N(facade.Length * k)}\" height=\"{N(facade.Height * vk)}\" fill=\"none\" stroke=\"#555\"/>");
            foreach (var op in facade.Openings)
            {
                var fill = o.Settings.ClearKinds.Contains(op.Kind, StringComparer.OrdinalIgnoreCase) ? "#F24822" : "#BBB";
                sb.Append($"<rect x=\"{N(X(op.U0))}\" y=\"{N(baseY - op.V1 * vk)}\" width=\"{N((op.U1 - op.U0) * k)}\" height=\"{N((op.V1 - op.V0) * vk)}\" fill=\"{fill}\" fill-opacity=\"0.35\"/>");
            }
            foreach (var g in facade.Grids)
            {
                sb.Append($"<line x1=\"{N(X(g.U))}\" y1=\"{N(top - 4)}\" x2=\"{N(X(g.U))}\" y2=\"{N(baseY + 6)}\" stroke=\"#888\" stroke-dasharray=\"4 3\"/>");
                sb.Append($"<text x=\"{N(X(g.U))}\" y=\"{N(baseY + 18)}\" text-anchor=\"middle\" fill=\"#666\">{Esc(g.Name)}</text>");
            }
            foreach (var f in o.Fins)
            {
                var color = f.Source == "locked" ? "#8A2BE2" : f.Source == "override" ? "#E08A00" : "#222";
                sb.Append($"<line x1=\"{N(X(f.U))}\" y1=\"{N(baseY - f.V1 * vk)}\" x2=\"{N(X(f.U))}\" y2=\"{N(baseY - f.V0 * vk)}\" stroke=\"{color}\" stroke-width=\"{N(Math.Max(1.5, f.Width * k))}\"/>");
            }
        }
        sb.Append("</svg>");
        return sb.ToString();
    }

    private static string N(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);
    private static string Esc(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}
