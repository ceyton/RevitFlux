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
        var graph = FluxGraph.FromJson(File.ReadAllText(path, Encoding.UTF8));
        return graph;
    }

    /// <summary>Saves under the graph's name; returns the file path.</summary>
    public string Save(FluxGraph graph)
    {
        graph.Name = string.IsNullOrWhiteSpace(graph.Name) ? "Untitled" : graph.Name.Trim();
        Directory.CreateDirectory(Folder);
        var path = PathFor(graph.Name);
        var temp = path + ".tmp";
        File.WriteAllText(temp, graph.ToJson(), new UTF8Encoding(false));
        if (File.Exists(path)) File.Delete(path);
        File.Move(temp, path);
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
