using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Core.Graphs;

/// <summary>A tool call that changed the model, kept so it can become a node.</summary>
public sealed class RecordedCall
{
    public int Id { get; internal set; }
    /// <summary>Calls close together in time form one task.</summary>
    public int Task { get; internal set; }
    public string Tool { get; }
    public JObject Args { get; }
    public DateTime AtUtc { get; }
    public IReadOnlyList<long> Added { get; }
    public IReadOnlyList<long> Modified { get; }
    public string? Summary { get; }
    public string? Document { get; }
    /// <summary>The model's identity key ("path:...", "central:..."): what its element ids belong to.</summary>
    public string? Model { get; set; }

    public RecordedCall(string tool, JObject args, DateTime atUtc, IReadOnlyList<long>? added = null,
        IReadOnlyList<long>? modified = null, string? summary = null, string? document = null)
    {
        Tool = tool;
        Args = args;
        AtUtc = atUtc;
        Added = added ?? Array.Empty<long>();
        Modified = modified ?? Array.Empty<long>();
        Summary = summary;
        Document = document;
    }

    public string Title => GraphNode.Friendly(Tool);
}

/// <summary>
/// The model-changing calls of this Revit session, newest last, for the canvas and the graph
/// tool. Kept in memory only: the arguments hold project data. Thread-safe.
/// </summary>
public sealed class CallHistory
{
    public const int Capacity = 300;
    /// <summary>A pause longer than this starts a new task.</summary>
    public static readonly TimeSpan TaskGap = TimeSpan.FromMinutes(5);

    /// <summary>Tools that never become nodes: meta tools, reads, the graph tool itself.</summary>
    private static readonly HashSet<string> Skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "graph", "widget", "batch_execute", "get_job_result", "dialog_answers", "document", "find_tools", "run_tool", "log_issue",
        "say_hello", "clear_cache"
    };

    private readonly object _lock = new object();
    private readonly List<RecordedCall> _calls = new List<RecordedCall>();
    private int _next, _task;

    public event Action? Changed;

    public static bool Records(string tool) => !Skipped.Contains(tool);

    /// <summary>Keeps a call. Dry runs are skipped. Returns the stored call or null.</summary>
    public RecordedCall? Add(RecordedCall call)
    {
        if (!Records(call.Tool)) return null;
        if (call.Args["dryRun"]?.Type == JTokenType.Boolean && call.Args["dryRun"]!.Value<bool>()) return null;
        lock (_lock)
        {
            var last = _calls.LastOrDefault();
            if (last == null || _forceNewTask || call.AtUtc - last.AtUtc > TaskGap || (call.Document != null && last.Document != null && call.Document != last.Document)) _task++;
            _forceNewTask = false;
            call.Id = ++_next;
            call.Task = _task;
            _calls.Add(call);
            if (_calls.Count > Capacity) _calls.RemoveAt(0);
        }
        try { Changed?.Invoke(); } catch { /* listeners must not break a call */ }
        return call;
    }

    /// <summary>Starts a new task with the next call (the canvas "New task" mark).</summary>
    public void NewTask()
    {
        lock (_lock) _forceNewTask = true;
    }

    private bool _forceNewTask;

    public IReadOnlyList<RecordedCall> Snapshot()
    {
        lock (_lock) return _calls.ToList();
    }

    public IReadOnlyList<RecordedCall> Find(IEnumerable<int> ids)
    {
        var wanted = new HashSet<int>(ids);
        lock (_lock) return _calls.Where(c => wanted.Contains(c.Id)).ToList();
    }

    /// <summary>The calls of one task; <paramref name="task"/> 0 or less means the latest task.</summary>
    public IReadOnlyList<RecordedCall> Task(int task)
    {
        lock (_lock)
        {
            if (_calls.Count == 0) return Array.Empty<RecordedCall>();
            var t = task > 0 ? task : _calls[_calls.Count - 1].Task;
            return _calls.Where(c => c.Task == t).ToList();
        }
    }
}
