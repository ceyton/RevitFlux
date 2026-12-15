using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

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

public sealed class ProjectMemoryData
{
    [JsonProperty("title")] public string Title { get; set; } = "";
    [JsonProperty("nextId")] public int NextId { get; set; } = 1;
    [JsonProperty("notes")] public List<ProjectNote> Notes { get; set; } = new List<ProjectNote>();
    [JsonProperty("audits")] public List<AuditRecord> Audits { get; set; } = new List<AuditRecord>();
}

/// <summary>
/// What the assistant learned about a model (conventions, decisions, where things are),
/// stored per model in ~/.revitflux/projects/&lt;key&gt;.json. The add-in keys a workshared model by
/// its central model's GUID (every local copy shares the memory) and any other model by its
/// path. A model that was never saved has no lasting identity (every new "Project1" has the same
/// title), so its key starts with <see cref="SessionPrefix"/> and its memory lives only as long as
/// this Revit session. Small by design: at most 200 notes, 50 audits.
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

    public static ProjectMemory Default() => new ProjectMemory(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".revitflux", "projects"));

    /// <summary>A file-safe key: a short hash of the model's identity plus a readable title.</summary>
    public static string Key(string identity, string title)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(identity ?? ""));
        var hex = string.Concat(hash.Take(6).Select(b => b.ToString("x2")));
        var slug = new string((title ?? "").Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').Take(40).ToArray());
        return slug.Length > 0 ? slug + "-" + hex : hex;
    }

    private string PathOf(string key) => Path.Combine(Folder, key + ".json");

    public ProjectMemoryData Load(string key)
    {
        if (IsSessionKey(key))
            lock (_session) return _session.TryGetValue(key, out var kept) ? kept : new ProjectMemoryData();
        var path = PathOf(key);
        if (!File.Exists(path)) return new ProjectMemoryData();
        try { return JsonConvert.DeserializeObject<ProjectMemoryData>(File.ReadAllText(path)) ?? new ProjectMemoryData(); }
        catch (JsonException) { return new ProjectMemoryData(); }
    }

    public void Save(string key, ProjectMemoryData data)
    {
        if (IsSessionKey(key))
        {
            lock (_session) _session[key] = data;
            return;
        }
        Directory.CreateDirectory(Folder);
        var path = PathOf(key);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonConvert.SerializeObject(data, Formatting.Indented));
        if (File.Exists(path)) File.Delete(path);
        File.Move(temp, path);
    }

    /// <summary>Adds a note; the same text again only refreshes its date. Returns the note.</summary>
    public ProjectNote Add(string key, string title, string text, IEnumerable<string>? tags = null)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) throw new ArgumentException("A note needs text.");
        if (text.Length > MaxNoteLength) throw new ArgumentException($"A note is at most {MaxNoteLength} characters.");
        var data = Load(key);
        data.Title = title;
        var tagList = tags?.Select(t => t.Trim().ToLowerInvariant()).Where(t => t.Length > 0).Distinct().ToList();
        var note = data.Notes.FirstOrDefault(n => string.Equals(n.Text, text, StringComparison.OrdinalIgnoreCase));
        if (note == null)
        {
            if (data.Notes.Count >= MaxNotes) throw new InvalidOperationException($"This model has {MaxNotes} notes; remove some first.");
            note = new ProjectNote { Id = data.NextId++, Text = text };
            data.Notes.Add(note);
        }
        if (tagList is { Count: > 0 }) note.Tags = tagList;
        note.At = DateTime.Now;
        Save(key, data);
        return note;
    }

    public bool Remove(string key, int id)
    {
        var data = Load(key);
        if (data.Notes.RemoveAll(n => n.Id == id) == 0) return false;
        Save(key, data);
        return true;
    }

    /// <summary>Notes, newest first; with words: those containing every word (text or tag).</summary>
    public List<ProjectNote> Find(string key, string? query)
    {
        var notes = Load(key).Notes.OrderByDescending(n => n.At).ToList();
        var words = (query ?? "").ToLowerInvariant().Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return notes;
        return notes.Where(n => words.All(w => n.Text.ToLowerInvariant().Contains(w) || (n.Tags?.Any(t => t.Contains(w)) ?? false))).ToList();
    }

    public void RecordAudit(string key, string title, AuditRecord record)
    {
        var data = Load(key);
        data.Title = title;
        data.Audits.Add(record);
        if (data.Audits.Count > MaxAudits) data.Audits.RemoveRange(0, data.Audits.Count - MaxAudits);
        Save(key, data);
    }
}
