using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using RevitFlux.Core.Security;
using RevitFlux.Core.Storage;

namespace RevitFlux.Core.Monitors;

/// <summary>What a monitor watches for. Each runs only after the architect turned it on for a scope.</summary>
public static class MonitorKinds
{
    public const string UndocumentedDoors = "undocumented_doors";
    public const string RoomBoundaries = "room_boundaries";
    public const string BrokenTags = "broken_tags";
    public const string SheetDrift = "sheet_drift";
    public const string TemplateExceptions = "template_exceptions";
    public const string LinkOpenings = "link_openings";

    public static readonly string[] All = { UndocumentedDoors, RoomBoundaries, BrokenTags, SheetDrift, TemplateExceptions, LinkOpenings };

    public static string Describe(string kind) => kind switch
    {
        UndocumentedDoors => "doors with no tag in any view",
        RoomBoundaries => "rooms whose boundary changed since the monitor started",
        BrokenTags => "tags that tag nothing or show nothing",
        SheetDrift => "viewports moved on their sheets since the monitor started",
        TemplateExceptions => "views without the template their siblings use",
        LinkOpenings => "openings that clash with structure in a linked model",
        _ => kind
    };
}

/// <summary>Where a monitor looks: empty lists mean the whole model.</summary>
public sealed class MonitorScope
{
    [JsonProperty("levels", NullValueHandling = NullValueHandling.Ignore)] public List<string>? Levels { get; set; }
    [JsonProperty("sheets", NullValueHandling = NullValueHandling.Ignore)] public List<string>? Sheets { get; set; }

    public bool HasLevel(string? level) => Levels == null || Levels.Count == 0 || (level != null && Levels.Contains(level, StringComparer.OrdinalIgnoreCase));
    public bool HasSheet(string? sheet) => Sheets == null || Sheets.Count == 0 || (sheet != null && Sheets.Contains(sheet, StringComparer.OrdinalIgnoreCase));
    public override string ToString() =>
        (Levels?.Count > 0 ? "levels " + string.Join(", ", Levels) : "") + (Sheets?.Count > 0 ? (Levels?.Count > 0 ? "; " : "") + "sheets " + string.Join(", ", Sheets) : "") is { Length: > 0 } s ? s : "whole model";
}

public sealed class MonitorDef
{
    [JsonProperty("kind")] public string Kind { get; set; } = "";
    [JsonProperty("scope")] public MonitorScope Scope { get; set; } = new MonitorScope();
    [JsonProperty("since")] public DateTime Since { get; set; }
    /// <summary>State the monitor compares against: key -> digest (room boundaries, viewport boxes, link state).</summary>
    [JsonProperty("baseline")] public Dictionary<string, string> Baseline { get; set; } = new Dictionary<string, string>();
}

/// <summary>One thing a monitor saw. Several findings with the same cause become one issue.</summary>
public sealed class Finding
{
    public string Kind { get; set; } = "";
    /// <summary>The root cause: findings that share it are one issue (a view with no door tags, a deleted host...).</summary>
    public string Cause { get; set; } = "";
    public string CauseText { get; set; } = "";
    public string? Element { get; set; }
    public long ElementId { get; set; }
    public List<string> Views { get; set; } = new List<string>();
    public List<string> Sheets { get; set; } = new List<string>();
    public string Evidence { get; set; } = "";
    /// <summary>verified (stored reference), geometric (computed overlap or position), possible (inferred).</summary>
    public string Confidence { get; set; } = "verified";
    /// <summary>The smallest change that would clear it, said plainly, with the tool call when there is one.</summary>
    public string Repair { get; set; } = "";
}

[JsonConverter(typeof(StringEnumConverter), true)]
public enum IssueState { Open, Deferred, Resolved, Excepted }

/// <summary>An accepted exception: holds while the elements it was about stay as they were.</summary>
public sealed class IssueException
{
    [JsonProperty("reason")] public string Reason { get; set; } = "";
    [JsonProperty("at")] public DateTime At { get; set; }
    /// <summary>Element UniqueId -> fingerprint when it was accepted.</summary>
    [JsonProperty("assumptions")] public Dictionary<string, string> Assumptions { get; set; } = new Dictionary<string, string>();
}

public sealed class Issue
{
    [JsonProperty("id")] public string Id { get; set; } = "";
    [JsonProperty("kind")] public string Kind { get; set; } = "";
    [JsonProperty("cause")] public string Cause { get; set; } = "";
    [JsonProperty("text")] public string Text { get; set; } = "";
    [JsonProperty("state")] public IssueState State { get; set; }
    [JsonProperty("elements")] public List<string> Elements { get; set; } = new List<string>();
    [JsonProperty("elementIds")] public List<long> ElementIds { get; set; } = new List<long>();
    [JsonProperty("views")] public List<string> Views { get; set; } = new List<string>();
    [JsonProperty("sheets")] public List<string> Sheets { get; set; } = new List<string>();
    [JsonProperty("evidence")] public List<string> Evidence { get; set; } = new List<string>();
    [JsonProperty("confidence")] public string Confidence { get; set; } = "verified";
    [JsonProperty("repair")] public string Repair { get; set; } = "";
    [JsonProperty("firstSeen")] public DateTime FirstSeen { get; set; }
    [JsonProperty("lastSeen")] public DateTime LastSeen { get; set; }
    [JsonProperty("deferredUntil", NullValueHandling = NullValueHandling.Ignore)] public DateTime? DeferredUntil { get; set; }
    [JsonProperty("exception", NullValueHandling = NullValueHandling.Ignore)] public IssueException? Exception { get; set; }
    [JsonProperty("note", NullValueHandling = NullValueHandling.Ignore)] public string? Note { get; set; }
}

/// <summary>The monitors and issues of one model, kept on this computer.</summary>
public sealed class IssueBook
{
    public const int MaxEvidence = 8;
    public const int MaxElements = 500;

    [JsonProperty("format")] public int Format { get; set; } = 1;
    [JsonProperty("model")] public string Model { get; set; } = "";
    [JsonProperty("monitors")] public List<MonitorDef> Monitors { get; set; } = new List<MonitorDef>();
    [JsonProperty("issues")] public Dictionary<string, Issue> Issues { get; set; } = new Dictionary<string, Issue>();

    public static string IssueId(string kind, string cause)
    {
        using var sha = SHA256.Create();
        return kind.Substring(0, Math.Min(4, kind.Length)) + "-" + string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(kind + "|" + cause)).Take(4).Select(b => b.ToString("x2")));
    }

    /// <summary>Findings grouped by root cause, one issue each. Element lists are capped; the count stays true.</summary>
    public static List<Issue> Group(IEnumerable<Finding> findings, DateTime now)
    {
        var issues = new List<Issue>();
        foreach (var g in findings.GroupBy(f => (f.Kind, f.Cause)).OrderBy(g => g.Key.Kind, StringComparer.Ordinal).ThenBy(g => g.Key.Cause, StringComparer.Ordinal))
        {
            var list = g.ToList();
            var issue = new Issue
            {
                Id = IssueId(g.Key.Kind, g.Key.Cause), Kind = g.Key.Kind, Cause = g.Key.Cause, Text = list[0].CauseText,
                Confidence = list.Select(f => f.Confidence).OrderBy(Rank).First(), Repair = list[0].Repair, FirstSeen = now, LastSeen = now
            };
            foreach (var f in list.Where(f => f.Element != null).GroupBy(f => f.Element).Select(x => x.First()).Take(MaxElements))
            {
                issue.Elements.Add(f.Element!);
                issue.ElementIds.Add(f.ElementId);
            }
            var elementCount = list.Where(f => f.Element != null).Select(f => f.Element).Distinct().Count();
            if (elementCount > MaxElements) issue.Note = $"{elementCount} elements, the first {MaxElements} listed";
            issue.Views = list.SelectMany(f => f.Views).Distinct().OrderBy(v => v, StringComparer.Ordinal).ToList();
            issue.Sheets = list.SelectMany(f => f.Sheets).Distinct().OrderBy(v => v, StringComparer.Ordinal).ToList();
            issue.Evidence = list.Select(f => f.Evidence).Where(e => e.Length > 0).Distinct().Take(MaxEvidence).ToList();
            issues.Add(issue);
        }
        return issues;
    }

    private static int Rank(string confidence) => confidence switch { "verified" => 0, "geometric" => 1, _ => 2 };

    /// <summary>
    /// Folds a run's issues into the book. A fixed issue resolves itself; a deferred one stays
    /// quiet until its date; an exception holds while the elements it assumed are unchanged and
    /// expires (reopens, with a note) when one of them changed or went.
    /// </summary>
    /// <param name="kinds">The monitor kinds that ran: issues of other kinds are left as they are.</param>
    /// <param name="fingerprint">Element UniqueId -> fingerprint now, null when gone.</param>
    public RunSummary Merge(IEnumerable<Issue> found, IEnumerable<string> kinds, DateTime now, Func<string, string?> fingerprint)
    {
        var summary = new RunSummary();
        var ran = new HashSet<string>(kinds);
        var seen = new HashSet<string>();
        foreach (var issue in found)
        {
            seen.Add(issue.Id);
            if (!Issues.TryGetValue(issue.Id, out var old))
            {
                Issues[issue.Id] = issue;
                summary.New.Add(issue.Id);
                continue;
            }
            issue.FirstSeen = old.FirstSeen;
            issue.State = old.State;
            issue.DeferredUntil = old.DeferredUntil;
            issue.Exception = old.Exception;
            if (old.State == IssueState.Resolved) { issue.State = IssueState.Open; issue.Note = "came back after it was resolved"; summary.Reopened.Add(issue.Id); }
            if (issue.State == IssueState.Deferred && issue.DeferredUntil <= now) { issue.State = IssueState.Open; issue.DeferredUntil = null; summary.Reopened.Add(issue.Id); }
            if (issue.State == IssueState.Excepted && issue.Exception != null)
            {
                var changed = issue.Exception.Assumptions.Where(a => fingerprint(a.Key) != a.Value).Select(a => a.Key).ToList();
                var added = issue.Elements.Except(issue.Exception.Assumptions.Keys).ToList();
                if (changed.Count > 0 || added.Count > 0)
                {
                    issue.State = IssueState.Open;
                    issue.Note = $"the exception '{issue.Exception.Reason}' expired: {changed.Count + added.Count} element(s) it assumed changed or are new";
                    issue.Exception = null;
                    summary.Reopened.Add(issue.Id);
                }
            }
            Issues[issue.Id] = issue;
        }
        foreach (var old in Issues.Values.Where(i => ran.Contains(i.Kind) && !seen.Contains(i.Id) && i.State is IssueState.Open or IssueState.Deferred))
        {
            old.State = IssueState.Resolved;
            old.Note = "no longer found: resolved by a change in the model";
            summary.Resolved.Add(old.Id);
        }
        // Resolved issues are kept a while for "came back"; the book stays bounded.
        foreach (var stale in Issues.Values.Where(i => i.State == IssueState.Resolved && i.LastSeen < now.AddDays(-30)).Select(i => i.Id).ToList()) Issues.Remove(stale);
        return summary;
    }
}

public sealed class RunSummary
{
    public List<string> New { get; } = new List<string>();
    public List<string> Reopened { get; } = new List<string>();
    public List<string> Resolved { get; } = new List<string>();
}

/// <summary>~/.revitflux/monitors/book-&lt;hash of the model key&gt;.json.</summary>
public sealed class IssueStore
{
    public IssueStore(string? folder = null) => Folder = folder ?? Path.Combine(CortexSettings.HomeFolder, "monitors");
    public string Folder { get; }

    private string PathOf(string model)
    {
        using var sha = SHA256.Create();
        return Path.Combine(Folder, "book-" + string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(model)).Take(8).Select(b => b.ToString("x2"))) + ".json");
    }

    public IssueBook Load(string model) => AtomicFile.Read<IssueBook>(PathOf(model)) ?? new IssueBook { Model = model };

    /// <summary>The model was saved for the first time: its issues are kept under the new key.</summary>
    public bool MoveModel(string from, string to) =>
        AtomicFile.Rekey<IssueBook>(PathOf(from), PathOf(to), b => b.Model = to);

    public IssueBook Update(string model, Action<IssueBook> change) =>
        AtomicFile.Update<IssueBook>(PathOf(model), b =>
        {
            var book = b ?? new IssueBook { Model = model };
            change(book);
            return book;
        });
}
