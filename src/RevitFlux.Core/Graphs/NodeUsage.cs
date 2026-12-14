using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

namespace RevitFlux.Core.Graphs;

/// <summary>
/// How often each library entry was added, so the search menu and wire suggestions can put the
/// nodes someone uses first. A small JSON file of counts; losing it only loses the ordering.
/// </summary>
public sealed class NodeUsage
{
    private readonly string? _path;
    private readonly Dictionary<string, int> _counts;

    public NodeUsage(string? path = null)
    {
        _path = path;
        _counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (path == null || !File.Exists(path)) return;
        try
        {
            var saved = JsonConvert.DeserializeObject<Dictionary<string, int>>(File.ReadAllText(path));
            if (saved != null) foreach (var pair in saved) _counts[pair.Key] = Math.Max(0, pair.Value);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    public int Count(LibraryEntry entry) => _counts.TryGetValue(Key(entry), out var n) ? n : 0;

    public void Bump(LibraryEntry entry)
    {
        var key = Key(entry);
        _counts[key] = Count(entry) + 1;
        if (_path == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonConvert.SerializeObject(_counts));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string Key(LibraryEntry entry) => entry.Category + "/" + entry.Title;
}
