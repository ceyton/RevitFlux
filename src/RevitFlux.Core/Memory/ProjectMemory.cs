using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using RevitFlux.Core.Security;
using RevitFlux.Core.Storage;

namespace RevitFlux.Core.Memory;

/// <summary>A note about one model, kept between sessions.</summary>
public sealed class ProjectNote
{
    [JsonProperty("id")] public int Id { get; set; }
    [JsonProperty("text")] public string Text { get; set; } = "";
    [JsonProperty("tags", NullValueHandling = NullValueHandling.Ignore)] public List<string>? Tags { get; set; }
    [JsonProperty("at")] public DateTime At { get; set; }
}

/// <summary>One audit's result, so the next session sees whether the model got better.</summary>
public sealed class AuditRecord
{
    [JsonProperty("at")] public DateTime At { get; set; }
    [JsonProperty("standard")] public string Standard { get; set; } = "";
    [JsonProperty("score")] public int Score { get; set; }
    [JsonProperty("findings")] public int Findings { get; set; }
}

/// <summary>
/// Everything kept about one model. Schema 1 (notes, audits) is read as is; schema 2 adds
/// decisions, verified runs and link placements. Readers ignore fields they do not know, so an
/// older RevitFlux still reads a newer file (its notes and audits).
/// </summary>
public sealed class ProjectMemoryData
{
    public const int CurrentSchema = 2;

    [JsonProperty("schema")] public int Schema { get; set; }
    [JsonProperty("title")] public string Title { get; set; } = "";
    [JsonProperty("identity", NullValueHandling = NullValueHandling.Ignore)] public string? Identity { get; set; }
    [JsonProperty("nextId")] public int NextId { get; set; } = 1;
    [JsonProperty("notes")] public List<ProjectNote> Notes { get; set; } = new List<ProjectNote>();
    [JsonProperty("audits")] public List<AuditRecord> Audits { get; set; } = new List<AuditRecord>();
    [JsonProperty("nextDecision")] public int NextDecision { get; set; } = 1;
    [JsonProperty("decisions")] public List<Decision> Decisions { get; set; } = new List<Decision>();
    [JsonProperty("runs")] public List<VerifiedRun> Runs { get; set; } = new List<VerifiedRun>();
    /// <summary>The architect allowed corrections to be recorded and learned from (per model).</summary>
    [JsonProperty("learning", DefaultValueHandling = DefaultValueHandling.Ignore)] public bool Learning { get; set; }
    [JsonProperty("nextCase", DefaultValueHandling = DefaultValueHandling.Ignore)] public int NextCase { get; set; }
    [JsonProperty("corrections", NullValueHandling = NullValueHandling.Ignore)] public List<CorrectionCase>? Corrections { get; set; }
    [JsonProperty("learned", NullValueHandling = NullValueHandling.Ignore)] public List<LearnedRuleVersion>? Learned { get; set; }
    /// <summary>Link instance UniqueId → placement fingerprint when last looked at.</summary>
    [JsonProperty("links")] public Dictionary<string, string> Links { get; set; } = new Dictionary<string, string>();
    [JsonProperty("lastBrief", NullValueHandling = NullValueHandling.Ignore)] public DateTime? LastBrief { get; set; }
}

/// <summary>
/// What the assistant learned about a model (notes, decisions, verified runs, audit scores),
/// stored per model in ~/.revitflux/projects/&lt;title&gt;-&lt;hash&gt;.json, written whole and
/// atomically under a lock shared by every Revit (<see cref="AtomicFile"/>). The file is found by
/// the hash of the model's identity alone, so a renamed model (or a workshared local file with
/// another name) keeps its memory. Session keys (<see cref="SessionPrefix"/>) are for models never
/// saved: memory only, dropped when the model closes, moved to the model's key on first save.
/// </summary>
public sealed class ProjectMemory
{
    public const int MaxNotes = 200;
    public const int MaxAudits = 50;
    public const int MaxNoteLength = 2000;

    /// <summary>Keys starting with this are kept in memory only, never written to disk.</summary>
    public const string SessionPrefix = "~";

    private readonly Dictionary<string, ProjectMemoryData> _session = new Dictionary<string, ProjectMemoryData>();

    public ProjectMemory(string folder) => Folder = folder;

    public static bool IsSessionKey(string key) => key.StartsWith(SessionPrefix, StringComparison.Ordinal);

    public string Folder { get; }

    /// <summary>~/.revitflux/projects, or under REVITFLUX_HOME.</summary>
    public static string DefaultFolder => Path.Combine(CortexSettings.HomeFolder, "projects");

    public static ProjectMemory Default() => new ProjectMemory(DefaultFolder);

    private static ProjectMemory? _shared;
    private static readonly object SharedLock = new object();

    /// <summary>The one instance the tools and the add-in share (session memory lives here).</summary>
    public static ProjectMemory Shared
    {
        get { lock (SharedLock) return _shared ??= Default(); }
        set { lock (SharedLock) _shared = value; }
    }

    public ProjectIdentityRegistry Identities => new ProjectIdentityRegistry(Folder);

    /// <summary>A file-safe key: a readable title plus a short hash of the model's identity.
    /// Only the hash identifies the model.</summary>
    public static string Key(string identity, string title)
    {
        var hex = Hash(identity);
        var slug = new string((title ?? "").Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').Take(40).ToArray());
        return slug.Length > 0 ? slug + "-" + hex : hex;
    }

    private static string Hash(string identity)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(identity ?? ""));
        return string.Concat(hash.Take(6).Select(b => b.ToString("x2")));
    }

    private static string HashOf(string key)
    {
        var i = key.LastIndexOf('-');
        return i >= 0 ? key.Substring(i + 1) : key;
    }

    /// <summary>The model's file. Older RevitFlux named files by the title of the moment, so the
    /// same model may have several (one per local file name): they are merged once into the newest
    /// and the others kept as <c>.merged</c>.</summary>
    private string FileOf(string key)
    {
        var path = Path.Combine(Folder, key + ".json");
        if (!Directory.Exists(Folder)) return path;
        var hex = HashOf(key);
        var found = Directory.GetFiles(Folder, "*" + hex + ".json")
            .Where(f => Path.GetFileNameWithoutExtension(f) == hex || Path.GetFileNameWithoutExtension(f).EndsWith("-" + hex, StringComparison.Ordinal))
            .OrderByDescending(File.GetLastWriteTimeUtc).ToList();
        if (found.Count == 0) return path;
        if (found.Count == 1) return found[0];
        var target = found[0];
        AtomicFile.WithLock(target, () =>
        {
            var merged = AtomicFile.Read<ProjectMemoryData>(target) ?? new ProjectMemoryData();
            foreach (var other in found.Skip(1))
            {
                if (AtomicFile.Read<ProjectMemoryData>(other) is { } data) Merge(merged, data);
                try { File.Move(other, other + ".merged"); } catch (IOException) { }
            }
            File.WriteAllText(target + ".mergetmp", JsonConvert.SerializeObject(Migrate(merged), Formatting.Indented));
            File.Replace(target + ".mergetmp", target, target + ".bak", true);
        });
        return target;
    }

    private static void Merge(ProjectMemoryData into, ProjectMemoryData from)
    {
        foreach (var n in from.Notes)
            if (!into.Notes.Any(x => string.Equals(x.Text, n.Text, StringComparison.OrdinalIgnoreCase)))
                into.Notes.Add(new ProjectNote { Id = into.NextId++, Text = n.Text, Tags = n.Tags, At = n.At });
        into.Audits = into.Audits.Concat(from.Audits).OrderBy(a => a.At).ToList();
        if (into.Audits.Count > MaxAudits) into.Audits.RemoveRange(0, into.Audits.Count - MaxAudits);
        foreach (var d in from.Decisions)
        {
            var copy = JsonConvert.DeserializeObject<Decision>(JsonConvert.SerializeObject(d))!;
            copy.Id = into.NextDecision++;
            copy.Supersedes = null; copy.SupersededBy = null;
            into.Decisions.Add(copy);
        }
        foreach (var r in from.Runs) VerifiedRunLog.Add(into.Runs, r);
    }

    private static ProjectMemoryData Migrate(ProjectMemoryData data)
    {
        if (data.Schema >= ProjectMemoryData.CurrentSchema) return data;
        // Schema 1 had notes and audits only; the new lists start empty.
        data.Decisions ??= new List<Decision>();
        data.Runs ??= new List<VerifiedRun>();
        data.Links ??= new Dictionary<string, string>();
        if (data.NextDecision < 1) data.NextDecision = 1;
        data.Schema = ProjectMemoryData.CurrentSchema;
        return data;
    }

    public ProjectMemoryData Load(string key) => Load(key, out _);

    /// <summary>The model's memory; <paramref name="problem"/> says when a damaged file was set
    /// aside (and the backup used).</summary>
    public ProjectMemoryData Load(string key, out string? problem)
    {
        problem = null;
        if (IsSessionKey(key))
            lock (_session) return _session.TryGetValue(key, out var kept) ? Clone(kept) : Migrate(new ProjectMemoryData());
        return Migrate(AtomicFile.Read<ProjectMemoryData>(FileOf(key), out problem) ?? new ProjectMemoryData());
    }

    public bool Exists(string key)
    {
        if (IsSessionKey(key)) lock (_session) return _session.ContainsKey(key);
        return File.Exists(FileOf(key));
    }

    /// <summary>Read, change, write as one step (other Revits wait for it).</summary>
    public ProjectMemoryData Update(string key, Action<ProjectMemoryData> change)
    {
        if (IsSessionKey(key))
            lock (_session)
            {
                var data = _session.TryGetValue(key, out var kept) ? kept : Migrate(new ProjectMemoryData());
                change(data);
                _session[key] = data;
                return Clone(data);
            }
        var file = FileOf(key);
        // Schema 1 files are kept once as they were, so a downgrade can go back to them.
        if (File.Exists(file) && !File.Exists(file + ".v1") && (AtomicFile.Read<ProjectMemoryData>(file)?.Schema ?? 2) < 2)
            try { File.Copy(file, file + ".v1"); } catch (IOException) { }
        return AtomicFile.Update<ProjectMemoryData>(file, data =>
        {
            data = Migrate(data ?? new ProjectMemoryData());
            change(data);
            return data;
        });
    }

    public void Save(string key, ProjectMemoryData data) => Update(key, d =>
    {
        var copy = Clone(data);
        d.Title = copy.Title; d.Identity = copy.Identity; d.NextId = copy.NextId; d.Notes = copy.Notes; d.Audits = copy.Audits;
        d.NextDecision = copy.NextDecision; d.Decisions = copy.Decisions; d.Runs = copy.Runs; d.Links = copy.Links; d.LastBrief = copy.LastBrief;
    });

    /// <summary>The model closed: its session memory goes.</summary>
    public void DropSession(string key)
    {
        if (!IsSessionKey(key)) return;
        lock (_session) _session.Remove(key);
    }

    /// <summary>First save: the session memory of this document moves to its new key.</summary>
    public void MoveSession(string sessionKey, string key, string title)
    {
        ProjectMemoryData? data;
        lock (_session)
        {
            if (!_session.TryGetValue(sessionKey, out data)) return;
            _session.Remove(sessionKey);
        }
        Update(key, d =>
        {
            Merge(d, data);
            d.Title = title;
            d.Links = data.Links.Count > 0 ? new Dictionary<string, string>(data.Links) : d.Links;
        });
    }

    /// <summary>The architect chose to carry another model's memory over (a copy, a moved file).
    /// Notes and decisions come along; approvals do not: rules need approving again here.</summary>
    public int Adopt(string fromKey, string toKey, string fromTitle)
    {
        var from = Load(fromKey);
        var count = 0;
        Update(toKey, d =>
        {
            foreach (var n in from.Notes)
                if (!d.Notes.Any(x => string.Equals(x.Text, n.Text, StringComparison.OrdinalIgnoreCase)))
                {
                    d.Notes.Add(new ProjectNote { Id = d.NextId++, Text = n.Text, Tags = n.Tags, At = n.At });
                    count++;
                }
            foreach (var dec in from.Decisions.Where(x => x.Status != DecisionStatus.Superseded))
            {
                var copy = JsonConvert.DeserializeObject<Decision>(JsonConvert.SerializeObject(dec))!;
                copy.Id = d.NextDecision++;
                copy.Approved = false; copy.ApprovedAt = null;
                copy.Supersedes = null; copy.SupersededBy = null;
                copy.Reason = ((copy.Reason ?? "") + $" (adopted from \"{fromTitle}\")").Trim();
                d.Decisions.Add(copy);
                count++;
            }
        });
        return count;
    }

    /// <summary>Adds a note; the same text again only refreshes its date. Returns the note.</summary>
    public ProjectNote Add(string key, string title, string text, IEnumerable<string>? tags = null)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) throw new ArgumentException("A note needs text.");
        if (text.Length > MaxNoteLength) throw new ArgumentException($"A note is at most {MaxNoteLength} characters.");
        var tagList = tags?.Select(t => t.Trim().ToLowerInvariant()).Where(t => t.Length > 0).Distinct().ToList();
        ProjectNote result = null!;
        Update(key, data =>
        {
            data.Title = title;
            var note = data.Notes.FirstOrDefault(n => string.Equals(n.Text, text, StringComparison.OrdinalIgnoreCase));
            if (note == null)
            {
                if (data.Notes.Count >= MaxNotes) throw new InvalidOperationException($"This model has {MaxNotes} notes; remove some first.");
                note = new ProjectNote { Id = data.NextId++, Text = text };
                data.Notes.Add(note);
            }
            if (tagList is { Count: > 0 }) note.Tags = tagList;
            note.At = DateTime.Now;
            result = note;
        });
        return result;
    }

    public bool Remove(string key, int id)
    {
        var removed = false;
        Update(key, data => removed = data.Notes.RemoveAll(n => n.Id == id) > 0);
        return removed;
    }

    /// <summary>Notes, newest first; with words: those containing every word (text or tag).</summary>
    public List<ProjectNote> Find(string key, string? query)
    {
        var notes = Load(key).Notes.OrderByDescending(n => n.At).ToList();
        var words = (query ?? "").ToLowerInvariant().Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return notes;
        return notes.Where(n => words.All(w => n.Text.ToLowerInvariant().Contains(w) || (n.Tags?.Any(t => t.Contains(w)) ?? false))).ToList();
    }

    public void RecordAudit(string key, string title, AuditRecord record) => Update(key, data =>
    {
        data.Title = title;
        data.Audits.Add(record);
        if (data.Audits.Count > MaxAudits) data.Audits.RemoveRange(0, data.Audits.Count - MaxAudits);
    });

    public void RecordRun(string key, string title, VerifiedRun run) => Update(key, data =>
    {
        data.Title = title;
        VerifiedRunLog.Add(data.Runs, run);
    });

    private static ProjectMemoryData Clone(ProjectMemoryData d) =>
        JsonConvert.DeserializeObject<ProjectMemoryData>(JsonConvert.SerializeObject(d))!;
}
