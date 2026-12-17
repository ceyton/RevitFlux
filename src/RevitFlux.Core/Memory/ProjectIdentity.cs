using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using RevitFlux.Core.Storage;

namespace RevitFlux.Core.Memory;

/// <summary>What Revit says about an open document, read on Revit's thread.</summary>
public sealed class ModelFacts
{
    /// <summary>RevitFlux's token for this open document (never reused).</summary>
    public string DocumentToken { get; set; } = "";
    public string Title { get; set; } = "";
    public string Path { get; set; } = "";
    public bool IsWorkshared { get; set; }
    public bool IsDetached { get; set; }
    public string? CentralGuid { get; set; }
    public string? CloudProjectGuid { get; set; }
    public string? CloudModelGuid { get; set; }
    /// <summary>Set when the model was created and kept by Save As: shared by every copy
    /// (Revit 2024 and later; null before).</summary>
    public string? CreationGuid { get; set; }
}

public enum IdentityKind { Unsaved, Path, Central, Cloud }

public enum IdentityStatus
{
    /// <summary>Seen before under this identity.</summary>
    Known,
    New,
    /// <summary>Same lineage as a known model at another path: a copy (Save As, a copied file).
    /// Its memory starts empty; nothing is carried over without the user saying so.</summary>
    Copy,
    /// <summary>A different model now sits at a path a known model used.</summary>
    PathReused,
    /// <summary>The unsaved model was just saved: its session memory moves with it.</summary>
    FirstSave,
}

public sealed class IdentityResolution
{
    public string Key { get; set; } = "";
    public string Identity { get; set; } = "";
    public IdentityKind Kind { get; set; }
    public IdentityStatus Status { get; set; }
    /// <summary>The known model this one is a copy of (status Copy).</summary>
    public string? CopyOfKey { get; set; }
    public string? CopyOfTitle { get; set; }
    /// <summary>The session key whose memory moves to <see cref="Key"/> (status FirstSave).</summary>
    public string? FromSessionKey { get; set; }
    public string? Note { get; set; }
    public bool IsSession => Kind == IdentityKind.Unsaved;
}

/// <summary>One model RevitFlux has kept memory for (projects/identities.json).</summary>
public sealed class IdentityRecord
{
    [JsonProperty("key")] public string Key { get; set; } = "";
    [JsonProperty("identity")] public string Identity { get; set; } = "";
    [JsonProperty("creationGuid", NullValueHandling = NullValueHandling.Ignore)] public string? CreationGuid { get; set; }
    [JsonProperty("title")] public string Title { get; set; } = "";
    [JsonProperty("path", NullValueHandling = NullValueHandling.Ignore)] public string? Path { get; set; }
    [JsonProperty("copyOf", NullValueHandling = NullValueHandling.Ignore)] public string? CopyOf { get; set; }
    [JsonProperty("firstSeen")] public DateTime FirstSeen { get; set; }
    [JsonProperty("lastSeen")] public DateTime LastSeen { get; set; }
}

public sealed class IdentityRegistryData
{
    [JsonProperty("schema")] public int Schema { get; set; } = 1;
    [JsonProperty("models")] public List<IdentityRecord> Models { get; set; } = new List<IdentityRecord>();
}

/// <summary>
/// Separates the open document (a session token) from the project it belongs to (a durable
/// key). Cloud models by project and model GUID, workshared models by central GUID (every local
/// copy shares it, whatever the local file is called), other saved models by path. A model never
/// saved gets an identity of its own document token: two unsaved "Project1" never share memory,
/// and it is forgotten when the document closes. The creation GUID tells a copy (same lineage,
/// another path) and a reused path (another lineage, same path) from the model itself. Trust,
/// rules and bindings never move to a copy on their own.
/// </summary>
public sealed class ProjectIdentityRegistry
{
    public const int MaxModels = 2000;
    private readonly string _file;
    private readonly Func<DateTime> _now;

    public ProjectIdentityRegistry(string folder, Func<DateTime>? now = null)
    {
        _file = System.IO.Path.Combine(folder, "identities.json");
        _now = now ?? (() => DateTime.UtcNow);
    }

    public static string SessionKey(string documentToken) => ProjectMemory.SessionPrefix + documentToken;

    /// <summary>The durable identity text, before any lineage check.</summary>
    public static (IdentityKind Kind, string Identity) IdentityOf(ModelFacts f)
    {
        if (!string.IsNullOrEmpty(f.CloudModelGuid))
            return (IdentityKind.Cloud, $"cloud:{f.CloudProjectGuid}:{f.CloudModelGuid}".ToLowerInvariant());
        if (f.IsWorkshared && !f.IsDetached && !string.IsNullOrEmpty(f.CentralGuid) && f.CentralGuid != Guid.Empty.ToString())
            return (IdentityKind.Central, "central:" + f.CentralGuid!.ToLowerInvariant());
        if (!string.IsNullOrEmpty(f.Path))
            return (IdentityKind.Path, "path:" + Normalize(f.Path));
        return (IdentityKind.Unsaved, "unsaved:" + f.DocumentToken);
    }

    private static string Normalize(string path)
    {
        try { return System.IO.Path.GetFullPath(path).TrimEnd('\\', '/').ToLowerInvariant(); }
        catch (Exception) { return path.Trim().ToLowerInvariant(); }
    }

    /// <summary>Resolves the open model to its memory key and records it. <paramref name="hasSessionMemory"/>
    /// says whether the document has memory under its session key (for the first save).</summary>
    public IdentityResolution Resolve(ModelFacts facts, Func<string, bool>? hasSessionMemory = null)
    {
        var (kind, identity) = IdentityOf(facts);
        if (kind == IdentityKind.Unsaved)
            return new IdentityResolution
            {
                Kind = kind, Identity = identity, Key = SessionKey(facts.DocumentToken), Status = IdentityStatus.New,
                Note = "Not saved: memory is kept until this model closes."
            };

        var creation = string.IsNullOrEmpty(facts.CreationGuid) || facts.CreationGuid == Guid.Empty.ToString()
            ? null : facts.CreationGuid!.ToLowerInvariant();
        IdentityResolution result = null!;
        AtomicFile.Update<IdentityRegistryData>(_file, data =>
        {
            data ??= new IdentityRegistryData();
            result = ResolveIn(data, facts, kind, identity, creation, hasSessionMemory);
            return data;
        });
        return result;
    }

    private IdentityResolution ResolveIn(IdentityRegistryData data, ModelFacts facts, IdentityKind kind, string identity,
        string? creation, Func<string, bool>? hasSessionMemory)
    {
        var now = _now();
        var status = IdentityStatus.Known;
        string? note = null;
        var record = data.Models.FirstOrDefault(m => m.Identity == identity);

        // A different model at a path a known one used (deleted and replaced, or overwritten).
        if (record != null && kind == IdentityKind.Path && creation != null && record.CreationGuid != null && record.CreationGuid != creation)
        {
            identity += "#" + creation.Substring(0, 8);
            note = $"A different model now has this path (the earlier one was created separately): its memory is not used here.";
            status = IdentityStatus.PathReused;
            record = data.Models.FirstOrDefault(m => m.Identity == identity);
            if (record != null) { status = IdentityStatus.Known; note = null; }
        }

        IdentityRecord? copyOf = null;
        if (record == null)
        {
            if (status != IdentityStatus.PathReused) status = IdentityStatus.New;
            // Same lineage elsewhere: a copy. A workshared local file is not a copy (central key).
            if (creation != null && kind == IdentityKind.Path)
                copyOf = data.Models.Where(m => m.CreationGuid == creation && m.Identity != identity)
                    .OrderByDescending(m => m.LastSeen).FirstOrDefault();
            if (copyOf != null)
            {
                status = IdentityStatus.Copy;
                note = $"This looks like a copy of \"{copyOf.Title}\" (same origin, other file). Its notes and rules are not used here; " +
                       "say so to adopt them (rules then need approving again).";
            }
            var key = ProjectMemory.Key(identity, facts.Title);
            if (copyOf == null && status == IdentityStatus.New && hasSessionMemory?.Invoke(SessionKey(facts.DocumentToken)) == true)
                status = IdentityStatus.FirstSave;
            record = new IdentityRecord
            {
                Key = key, Identity = identity, CreationGuid = creation, Title = facts.Title, FirstSeen = now,
                Path = string.IsNullOrEmpty(facts.Path) ? null : facts.Path, CopyOf = copyOf?.Key
            };
            data.Models.Add(record);
        }
        else
        {
            // Known: the title may change (a renamed local file, a central renamed); the key does not.
            record.Title = facts.Title;
            if (!string.IsNullOrEmpty(facts.Path)) record.Path = facts.Path;
            if (record.CreationGuid == null && creation != null) record.CreationGuid = creation;
        }
        record.LastSeen = now;
        if (data.Models.Count > MaxModels)
            data.Models = data.Models.OrderByDescending(m => m.LastSeen).Take(MaxModels).ToList();

        return new IdentityResolution
        {
            Key = record.Key, Identity = identity, Kind = kind, Status = status, Note = note,
            CopyOfKey = copyOf?.Key, CopyOfTitle = copyOf?.Title,
            FromSessionKey = status == IdentityStatus.FirstSave ? SessionKey(facts.DocumentToken) : null
        };
    }

    public IReadOnlyList<IdentityRecord> All() => AtomicFile.Read<IdentityRegistryData>(_file)?.Models ?? new List<IdentityRecord>();

    public IdentityRecord? Find(string key) => All().FirstOrDefault(m => m.Key == key);
}
