using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Core.Tasks;

public enum OutcomeState
{
    /// <summary>Recorded before dispatch; not yet known to have run.</summary>
    Pending,
    Committed,
    RolledBack,
    /// <summary>Refused or failed before changing anything.</summary>
    NotRun,
    Partial,
    /// <summary>Dispatched, but whether the model changed is not known (timeout, crash).
    /// Must be reconciled against the model before anything is retried.</summary>
    Unknown,
}

/// <summary>One write's record, by idempotency key.</summary>
public sealed class OutcomeEntry
{
    [JsonProperty("key")] public string Key { get; set; } = "";
    [JsonProperty("correlationId")] public string CorrelationId { get; set; } = "";
    [JsonProperty("tool")] public string Tool { get; set; } = "";
    [JsonProperty("argsDigest")] public string ArgsDigest { get; set; } = "";
    [JsonProperty("document")] public string DocumentToken { get; set; } = "";
    [JsonProperty("state")] public OutcomeState State { get; set; }
    [JsonProperty("summary", NullValueHandling = NullValueHandling.Ignore)] public string? Summary { get; set; }
    /// <summary>A compact copy of the reply, handed back when the same key is sent again.</summary>
    [JsonProperty("result", NullValueHandling = NullValueHandling.Ignore)] public JToken? Result { get; set; }
    [JsonProperty("startedUtc")] public DateTime StartedUtc { get; set; }
    [JsonProperty("finishedUtc", NullValueHandling = NullValueHandling.Ignore)] public DateTime? FinishedUtc { get; set; }
}

public enum JournalAdmission
{
    /// <summary>New key: run it.</summary>
    Run,
    /// <summary>The key already changed the model (or partly): return its recorded outcome, write nothing.</summary>
    Replay,
    /// <summary>Same key, different arguments: refuse.</summary>
    Conflict,
    /// <summary>The key is pending or unknown: reconcile before running again.</summary>
    Unresolved,
}

/// <summary>
/// Durable record of model writes by idempotency key. An entry is written as Pending before
/// dispatch and finished after; a Pending entry found at start-up (a crash between commit and
/// bookkeeping) becomes Unknown. Sending the same key again never writes twice. Reading a status
/// is always safe. Approval credentials are never stored here. Bounded: oldest finished entries go.
/// </summary>
public sealed class OutcomeJournal
{
    public const int MaxEntries = 500;
    public static readonly TimeSpan Retention = TimeSpan.FromDays(14);

    private readonly object _lock = new object();
    private readonly Dictionary<string, OutcomeEntry> _entries = new Dictionary<string, OutcomeEntry>(StringComparer.Ordinal);
    private readonly string? _file;
    private readonly Func<DateTime> _now;

    /// <param name="file">JSON-lines file; null keeps the journal in memory (tests).</param>
    public OutcomeJournal(string? file, Func<DateTime>? now = null)
    {
        _file = file;
        _now = now ?? (() => DateTime.UtcNow);
        Load();
    }

    public static string DefaultFile => Path.Combine(Security.CortexSettings.HomeFolder, "journal", "outcomes.jsonl");

    /// <summary>Entries that need reconciling (unknown outcomes).</summary>
    public IReadOnlyList<OutcomeEntry> Unresolved()
    {
        lock (_lock) return _entries.Values.Where(e => e.State is OutcomeState.Unknown or OutcomeState.Pending).OrderBy(e => e.StartedUtc).ToList();
    }

    public OutcomeEntry? Get(string key)
    {
        lock (_lock) return _entries.TryGetValue(key, out var e) ? Clone(e) : null;
    }

    /// <summary>Admits a write under <paramref name="key"/>: records it Pending when new.</summary>
    public JournalAdmission Begin(string key, string tool, string argsDigest, string documentToken, string correlationId, out OutcomeEntry? existing)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("An idempotency key is required");
        lock (_lock)
        {
            // Another Revit (or an earlier run) may have recorded this key since we loaded.
            MergeFromDisk();
            if (_entries.TryGetValue(key, out var e))
            {
                existing = Clone(e);
                // An unknown outcome comes first: it must be settled whatever is sent now.
                if (e.State is OutcomeState.Pending or OutcomeState.Unknown) return JournalAdmission.Unresolved;
                if (e.Tool != tool || e.ArgsDigest != argsDigest) return JournalAdmission.Conflict;
                // Nothing changed the first time (refused, failed, or reconciled as not done):
                // running it again cannot write twice.
                if (e.State != OutcomeState.NotRun) return JournalAdmission.Replay;
            }
            existing = null;
            var entry = new OutcomeEntry
            {
                Key = key, Tool = tool, ArgsDigest = argsDigest, DocumentToken = documentToken,
                CorrelationId = correlationId, State = OutcomeState.Pending, StartedUtc = _now()
            };
            _entries[key] = entry;
            Trim();
            Save();
            return JournalAdmission.Run;
        }
    }

    public void Finish(string key, OutcomeState state, string? summary = null, JToken? result = null)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(key, out var e)) return;
            e.State = state;
            e.Summary = summary;
            e.Result = Compact(result);
            e.FinishedUtc = _now();
            Save();
        }
    }

    /// <summary>Recent entries, newest first.</summary>
    public IReadOnlyList<OutcomeEntry> Recent(int take)
    {
        lock (_lock)
        {
            MergeFromDisk();
            return _entries.Values.OrderByDescending(e => e.FinishedUtc ?? e.StartedUtc).Take(Math.Max(0, take)).Select(Clone).ToList();
        }
    }

    /// <summary>Entries kept now (finished and unresolved).</summary>
    public int Count
    {
        get { lock (_lock) return _entries.Count; }
    }

    /// <summary>The user or a model check settled an unknown outcome. Committed (or Partial)
    /// makes the key replay; NotRun lets the same key run again.</summary>
    public bool Reconcile(string key, OutcomeState actual, string summary)
    {
        if (actual is OutcomeState.Pending or OutcomeState.Unknown) throw new ArgumentException("Reconcile to a known state");
        lock (_lock)
        {
            MergeFromDisk();
            if (!_entries.TryGetValue(key, out var e) || e.State is not (OutcomeState.Unknown or OutcomeState.Pending)) return false;
            e.State = actual;
            e.Summary = "Reconciled: " + summary;
            e.FinishedUtc = _now();
            Save();
            return true;
        }
    }

    private static JToken? Compact(JToken? result)
    {
        if (result == null) return null;
        var text = result.ToString(Formatting.None);
        return text.Length <= 4000 ? result.DeepClone() : new JValue(text.Substring(0, 3990) + "…");
    }

    private void Trim()
    {
        var cutoff = _now() - Retention;
        foreach (var k in _entries.Values.Where(e => e.FinishedUtc != null && e.FinishedUtc < cutoff).Select(e => e.Key).ToList())
            _entries.Remove(k);
        // Unresolved entries are never dropped: they must be reconciled.
        while (_entries.Count > MaxEntries)
        {
            var oldest = _entries.Values.Where(e => e.FinishedUtc != null).OrderBy(e => e.FinishedUtc).FirstOrDefault();
            if (oldest == null) break;
            _entries.Remove(oldest.Key);
        }
    }

    private void Load()
    {
        if (_file == null || !File.Exists(_file)) return;
        foreach (var line in ReadLines(_file))
        {
            try
            {
                var e = JsonConvert.DeserializeObject<OutcomeEntry>(line);
                if (e == null || string.IsNullOrEmpty(e.Key)) continue;
                // A write that was dispatched but never finished: the process stopped in between.
                if (e.State == OutcomeState.Pending)
                {
                    e.State = OutcomeState.Unknown;
                    e.Summary = "RevitFlux stopped before this write was recorded as finished: check the model";
                }
                _entries[e.Key] = e;
            }
            catch (JsonException) { /* a torn last line from an interrupted write: skipped */ }
        }
        Trim();
    }

    /// <summary>Adds entries other processes wrote, and takes their settlement of an entry
    /// ours still has open (a reconcile done in another Revit).</summary>
    private void MergeFromDisk()
    {
        if (_file == null || !File.Exists(_file)) return;
        foreach (var line in ReadLines(_file))
        {
            try
            {
                var e = JsonConvert.DeserializeObject<OutcomeEntry>(line);
                if (e == null || string.IsNullOrEmpty(e.Key)) continue;
                if (!_entries.TryGetValue(e.Key, out var ours) || Newer(e, ours)) _entries[e.Key] = e;
            }
            catch (JsonException) { }
        }
    }

    /// <summary>A finished entry beats an open one; of two finished, the later wins. Two open
    /// entries: ours stays (it may be running here).</summary>
    internal static bool Newer(OutcomeEntry candidate, OutcomeEntry current)
    {
        if (candidate.FinishedUtc == null) return false;
        return current.FinishedUtc == null || candidate.FinishedUtc > current.FinishedUtc;
    }

    private static IEnumerable<string> ReadLines(string file)
    {
        try { return File.ReadAllLines(file).Where(l => !string.IsNullOrWhiteSpace(l)).ToList(); }
        catch (IOException) { return Array.Empty<string>(); }
    }

    /// <summary>
    /// Whole-file replace through a temp file, so a crash leaves the old or the new file. Several
    /// Revit processes share the file: under a machine-wide mutex the file is read again and
    /// entries other processes wrote are kept.
    /// </summary>
    private void Save()
    {
        if (_file == null) return;
        using var mutex = new System.Threading.Mutex(false, MutexName(_file));
        var owned = false;
        try
        {
            try { owned = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
            catch (System.Threading.AbandonedMutexException) { owned = true; }
            if (!owned) return;
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var merged = new Dictionary<string, OutcomeEntry>(StringComparer.Ordinal);
            if (File.Exists(_file))
                foreach (var line in ReadLines(_file))
                {
                    try
                    {
                        var other = JsonConvert.DeserializeObject<OutcomeEntry>(line);
                        if (other != null && !string.IsNullOrEmpty(other.Key)) merged[other.Key] = other;
                    }
                    catch (JsonException) { }
                }
            // Ours wins unless the file holds a later settlement (another Revit reconciled it).
            foreach (var e in _entries.Values.ToList())
            {
                if (merged.TryGetValue(e.Key, out var other) && Newer(other, e)) _entries[e.Key] = other;
                else merged[e.Key] = e;
            }
            var tmp = _file + "." + Guid.NewGuid().ToString("N").Substring(0, 6) + ".tmp";
            File.WriteAllLines(tmp, merged.Values.OrderBy(e => e.StartedUtc).Select(e => JsonConvert.SerializeObject(e, Formatting.None)));
            if (File.Exists(_file)) File.Replace(tmp, _file, null);
            else File.Move(tmp, _file);
        }
        catch (IOException) { /* the journal is a safety net; the call result still stands */ }
        catch (UnauthorizedAccessException) { }
        finally
        {
            if (owned) mutex.ReleaseMutex();
        }
    }

    private static string MutexName(string file)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(file).ToLowerInvariant()));
        return "Local\\RevitFlux.Journal." + string.Concat(hash.Take(8).Select(x => x.ToString("x2")));
    }

    private static OutcomeEntry Clone(OutcomeEntry e) => JsonConvert.DeserializeObject<OutcomeEntry>(JsonConvert.SerializeObject(e))!;
}
