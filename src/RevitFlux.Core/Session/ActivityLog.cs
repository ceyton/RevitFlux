using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;

namespace RevitFlux.Core.Session;

/// <summary>Declined: the user cancelled a confirmation. Not a failure, not counted as one.</summary>
public enum ActivityState { Running, Background, Done, Warning, Failed, Declined }

/// <summary>One tool call as the status panel shows it.</summary>
public sealed class ActivityItem
{
    internal ActivityItem(int id, string tool, DateTime startedUtc)
    {
        Id = id;
        Tool = tool;
        StartedUtc = startedUtc;
    }

    public int Id { get; }
    public string Tool { get; }
    public string Title => ActivityLog.Friendly(Tool);
    public DateTime StartedUtc { get; }
    public DateTime? FinishedUtc { get; internal set; }
    public ActivityState State { get; internal set; } = ActivityState.Running;
    /// <summary>Short outcome: "2 added · 1 modified", "1 Revit warning", or the error message.</summary>
    public string? Summary { get; internal set; }
    /// <summary>Set while the call runs on as a background job (waitSeconds).</summary>
    public string? JobId { get; internal set; }
    /// <summary>The whole error message of a failed call.</summary>
    public string? Error { get; internal set; }
    /// <summary>Changes, warnings, dialogs and approvals, set on the Revit thread when the tool ends.</summary>
    public ActivityDetail? Detail { get; internal set; }

    public TimeSpan Elapsed(DateTime nowUtc) => (FinishedUtc ?? nowUtc) - StartedUtc;

    internal ActivityItem Copy() => (ActivityItem)MemberwiseClone();
}

/// <summary>What the status panel needs at one moment. Items are copies.</summary>
public sealed class ActivitySnapshot
{
    public IReadOnlyList<ActivityItem> Active { get; internal set; } = Array.Empty<ActivityItem>();
    public IReadOnlyList<ActivityItem> Recent { get; internal set; } = Array.Empty<ActivityItem>();
    public int Calls { get; internal set; }
    public int Warnings { get; internal set; }
    public int Errors { get; internal set; }
}

/// <summary>
/// Calls of this Revit session, for the status panel. Written from socket and Revit threads,
/// read from the panel's own thread; <see cref="Changed"/> fires on the writing thread.
/// </summary>
public sealed class ActivityLog
{
    public const int RecentCount = 20;

    /// <summary>The call the current socket thread is routing; the queue copies it onto the request.</summary>
    [ThreadStatic] public static ActivityItem? Ambient;

    private readonly object _lock = new object();
    private readonly List<ActivityItem> _active = new List<ActivityItem>();
    private readonly LinkedList<ActivityItem> _recent = new LinkedList<ActivityItem>();
    private int _counter, _calls, _warnings, _errors;

    public event Action? Changed;

    public ActivityItem Begin(string tool)
    {
        ActivityItem item;
        lock (_lock)
        {
            item = new ActivityItem(++_counter, tool, DateTime.UtcNow);
            _active.Add(item);
            _calls++;
        }
        Raise();
        return item;
    }

    /// <summary>Records the outcome. A reply that hands back a job id keeps the call active
    /// until <see cref="JobFinished"/>.</summary>
    public void End(ActivityItem item, CortexResult<object> result)
    {
        lock (_lock)
        {
            var data = result.Success ? AsObject(result.Data) : null;
            var status = data?["status"]?.ToString();
            if (data?["jobId"] != null && (status == "queued" || status == "running"))
            {
                item.State = ActivityState.Background;
                item.JobId = data["jobId"]!.ToString();
                item.Summary = "Running in the background";
            }
            else
            {
                Finish(item, result);
            }
        }
        Raise();
    }

    /// <summary>A background job finished; ends the call that started it.</summary>
    public void JobFinished(string jobId, CortexResult<object> result)
    {
        lock (_lock)
        {
            var item = _active.FirstOrDefault(i => i.JobId == jobId);
            if (item == null) return;
            Finish(item, result);
        }
        Raise();
    }

    public ActivitySnapshot Snapshot()
    {
        lock (_lock)
        {
            return new ActivitySnapshot
            {
                Active = _active.Select(i => i.Copy()).ToList(),
                Recent = _recent.Select(i => i.Copy()).ToList(),
                Calls = _calls,
                Warnings = _warnings,
                Errors = _errors
            };
        }
    }

    private void Finish(ActivityItem item, CortexResult<object> result)
    {
        item.FinishedUtc = DateTime.UtcNow;
        _active.Remove(item);
        if (result.Success)
        {
            var data = AsObject(result.Data);
            var warnings = WarningCount(data);
            item.State = warnings > 0 ? ActivityState.Warning : ActivityState.Done;
            item.Summary = Describe(data, warnings);
            _warnings += warnings;
        }
        else if (result.Error?.Code == CortexErrorCode.Cancelled)
        {
            item.State = ActivityState.Declined;
            item.Summary = "You declined: nothing changed";
        }
        else
        {
            item.State = ActivityState.Failed;
            item.Summary = FirstLine(result.Error?.Message);
            var message = result.Error?.Message;
            item.Error = message == null ? null : message.Length <= 2000 ? message : message.Substring(0, 2000) + "…";
            _errors++;
        }
        _recent.AddFirst(item);
        while (_recent.Count > RecentCount) _recent.RemoveLast();
    }

    private void Raise()
    {
        try { Changed?.Invoke(); } catch { /* the panel must never break a call */ }
    }

    private static JObject? AsObject(object? data)
    {
        try { return data as JObject ?? (data == null ? null : JToken.FromObject(data) as JObject); }
        catch { return null; }
    }

    private static int WarningCount(JObject? data)
    {
        if (data?["revitWarnings"] is not JArray groups) return 0;
        return groups.Sum(w => w["count"]?.Value<int>() ?? 1) + (data["revitWarningsOmitted"]?.Value<int>() ?? 0);
    }

    internal static string? Describe(JObject? data, int warnings)
    {
        var parts = new List<string>();
        if (data?["modelChanges"] is JObject c)
        {
            foreach (var key in new[] { "added", "modified", "deleted" })
                if (c[key]?.Value<int>() is int n && n > 0) parts.Add($"{n} {key}");
        }
        if (warnings > 0) parts.Add(warnings == 1 ? "1 Revit warning" : $"{warnings} Revit warnings");
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    private static string? FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "Failed";
        var line = text!.Split('\n')[0].Trim();
        return line.Length <= 140 ? line : line.Substring(0, 139) + "…";
    }

    /// <summary>"set_element_parameters" becomes "Set element parameters".</summary>
    public static string Friendly(string tool)
    {
        if (string.IsNullOrEmpty(tool)) return tool;
        var text = tool.Replace('_', ' ');
        return CultureInfo.InvariantCulture.TextInfo.ToUpper(text[0]) + text.Substring(1);
    }
}

/// <summary>A Revit warning raised by a call.</summary>
public sealed class ActivityWarning
{
    public ActivityWarning(string text, int count, IReadOnlyList<long> ids)
    {
        Text = text;
        Count = count;
        Ids = ids;
    }

    public string Text { get; }
    public int Count { get; }
    public IReadOnlyList<long> Ids { get; }
}

/// <summary>What one call did, for the status panel. Never sent to the assistant.</summary>
public sealed class ActivityDetail
{
    public const int MaxIds = 1000;

    public ActivityDetail(string? document,
        IReadOnlyList<long> added, int addedCount,
        IReadOnlyList<long> modified, int modifiedCount,
        IReadOnlyList<long> deleted, int deletedCount,
        IReadOnlyList<ActivityWarning> warnings, IReadOnlyList<string> dialogs, IReadOnlyList<string> approvals,
        IReadOnlyList<Tasks.TaskStep>? steps = null)
    {
        Steps = steps ?? Array.Empty<Tasks.TaskStep>();
        Document = document;
        Added = added; AddedCount = addedCount;
        Modified = modified; ModifiedCount = modifiedCount;
        Deleted = deleted; DeletedCount = deletedCount;
        Warnings = warnings;
        Dialogs = dialogs;
        Approvals = approvals;
    }

    public string? Document { get; }
    public IReadOnlyList<long> Added { get; }
    public int AddedCount { get; }
    public IReadOnlyList<long> Modified { get; }
    public int ModifiedCount { get; }
    public IReadOnlyList<long> Deleted { get; }
    public int DeletedCount { get; }
    public IReadOnlyList<ActivityWarning> Warnings { get; }
    public IReadOnlyList<string> Dialogs { get; }
    public IReadOnlyList<string> Approvals { get; }
    /// <summary>The task's steps (plan, preview, approval, run, check, undo), earlier calls of
    /// the same plan included. Shown when there are two or more.</summary>
    public IReadOnlyList<Tasks.TaskStep> Steps { get; }
    public bool ShowsSteps => Steps.Count >= 2;

    /// <summary>Elements that still exist after the call: added, then modified.</summary>
    public IReadOnlyList<long> Selectable => Added.Concat(Modified).ToList();

    public bool IsEmpty => AddedCount + ModifiedCount + DeletedCount == 0 && Warnings.Count == 0
                           && Dialogs.Count == 0 && Approvals.Count == 0 && !ShowsSteps;
}
