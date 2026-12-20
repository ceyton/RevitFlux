using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using RevitFlux.Core.Security;

namespace RevitFlux.Core.Graphs;

/// <summary>Saved graphs: one JSON file each in ~/.revitflux/graphs.</summary>
public sealed class GraphStore
{
    public const string Extension = ".graph.json";

    public GraphStore(string? folder = null) => Folder = folder ?? Path.Combine(CortexSettings.HomeFolder, "graphs");

    public string Folder { get; }

    public sealed class Entry
    {
        public Entry(string name, DateTime modifiedUtc, string path)
        {
            Name = name;
            ModifiedUtc = modifiedUtc;
            Path = path;
        }

        public string Name { get; }
        public DateTime ModifiedUtc { get; }
        public string Path { get; }
    }

    /// <summary>Saved graphs, newest first.</summary>
    public IReadOnlyList<Entry> List()
    {
        if (!Directory.Exists(Folder)) return Array.Empty<Entry>();
        return Directory.GetFiles(Folder, "*" + Extension)
            .Select(f => new Entry(NameOf(f), File.GetLastWriteTimeUtc(f), f))
            .OrderByDescending(e => e.ModifiedUtc)
            .ToList();
    }

    public bool Exists(string name) => File.Exists(PathFor(name));

    public FluxGraph? Load(string name)
    {
        var path = PathFor(name);
        if (!File.Exists(path))
        {
            // Names are matched without case, and saved names may have been cleaned.
            var match = List().FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)
                                                   || string.Equals(e.Name, Clean(name), StringComparison.OrdinalIgnoreCase));
            if (match == null) return null;
            path = match.Path;
        }
        var text = File.ReadAllText(path, Encoding.UTF8);
        var graph = FluxGraph.FromJson(text);
        if (graph.LoadedFormat < FluxGraph.Version) Migrate(path, text, graph);
        else if (!HasWorkflowId(text)) KeepIdentity(path, graph);
        return graph;
    }

    /// <summary>
    /// An older graph gets its stable ids once and is saved, so the ids stay the same on every
    /// later load. The original file is kept next to it (".v1") and never overwritten; when the
    /// new file cannot be written the graph still opens, and the note says so.
    /// </summary>
    private void Migrate(string path, string original, FluxGraph graph)
    {
        try
        {
            var backup = path + ".v" + graph.LoadedFormat;
            if (!File.Exists(backup)) File.WriteAllText(backup, original, new UTF8Encoding(false));
            Storage.AtomicFile.WriteText(path, graph.ToJson());
            MigrationNote = $"Upgraded '{graph.Name}' from format {graph.LoadedFormat}; the original is kept as {Path.GetFileName(backup)}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MigrationNote = $"'{graph.Name}' is an older graph and could not be upgraded on disk ({ex.Message}): its ids change on every load until it is saved.";
        }
    }

    private static bool HasWorkflowId(string text)
    {
        try { return !string.IsNullOrEmpty(Newtonsoft.Json.Linq.JObject.Parse(text)["workflowId"]?.ToString()); }
        catch (Newtonsoft.Json.JsonException) { return false; }
    }

    /// <summary>A current-format file saved without a workflow id (0.3.0 wrote those at create)
    /// gets the id this load gave it, once, so applies and edits see the same workflow.</summary>
    private void KeepIdentity(string path, FluxGraph graph)
    {
        try { Storage.AtomicFile.WriteText(path, graph.ToJson()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MigrationNote = $"'{graph.Name}' has no workflow id on disk and could not be saved ({ex.Message}): save it to keep what it made linked.";
        }
    }

    /// <summary>What the last load did to an older file, or null.</summary>
    public string? MigrationNote { get; private set; }

    /// <summary>Saves under the graph's name; returns the file path.</summary>
    public string Save(FluxGraph graph)
    {
        graph.Name = string.IsNullOrWhiteSpace(graph.Name) ? "Untitled" : graph.Name.Trim();
        // A graph built in memory (create, save from JSON) has no ids yet: give them before
        // writing, or every load would invent a new workflow and lose what it made.
        graph.EnsureIdentity();
        Directory.CreateDirectory(Folder);
        var path = PathFor(graph.Name);
        Storage.AtomicFile.WriteText(path, graph.ToJson());
        return path;
    }

    public bool Delete(string name)
    {
        var path = PathFor(name);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    public string PathFor(string name) => Path.Combine(Folder, Clean(name) + Extension);

    private static string NameOf(string file)
    {
        var name = Path.GetFileName(file);
        return name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - Extension.Length) : name;
    }

    /// <summary>A name safe for a file: invalid characters become '-', at most 80 characters.</summary>
    public static string Clean(string name)
    {
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars());
        var chars = (name ?? "").Trim().Select(c => invalid.Contains(c) ? '-' : c).ToArray();
        var clean = new string(chars).Trim('.', ' ');
        if (clean.Length == 0) clean = "Untitled";
        return clean.Length <= 80 ? clean : clean.Substring(0, 80);
    }
}
