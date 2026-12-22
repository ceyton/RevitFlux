using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;

namespace RevitFlux.Core.Widgets;

/// <summary>A widget as read from a file: well formed and clean, not yet judged (<see cref="WidgetCheck"/>).</summary>
public sealed class WidgetPackage
{
    public WidgetPackage(WidgetManifest manifest, FluxGraph graph)
    {
        Manifest = manifest;
        Graph = graph;
    }

    public WidgetManifest Manifest { get; }
    public FluxGraph Graph { get; }
}

/// <summary>
/// The .fluxwidget file: a zip with manifest.json and graph.json, nothing else. Entries are read
/// in memory by exact name, so nothing is ever unpacked to a path, and sizes are counted while
/// reading, never taken from the file's word.
/// </summary>
public static class WidgetFile
{
    public const string Extension = ".fluxwidget";
    public const int MaxFileBytes = 2 * 1024 * 1024;
    public const int MaxUnpackedBytes = 8 * 1024 * 1024;
    public const int MaxNodes = 200;
    public const int MaxWires = 1000;

    private const string ManifestName = "manifest.json", GraphName = "graph.json";
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

    public static byte[] Write(WidgetManifest manifest, FluxGraph cleaned)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, ManifestName, JsonConvert.SerializeObject(manifest, Formatting.Indented));
            Add(zip, GraphName, cleaned.ToJson());
        }
        var bytes = stream.ToArray();
        // What is written is what a stranger's RevitFlux will read, by the same rules.
        Read(bytes);
        return bytes;
    }

    private static void Add(ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        // A fixed time: when and in which time zone it was made is nobody's business.
        entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var target = entry.Open();
        var bytes = Utf8.GetBytes(text);
        target.Write(bytes, 0, bytes.Length);
    }

    /// <summary>Reads a file from disk, never more than the limit.</summary>
    public static byte[] ReadBytes(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var budget = MaxFileBytes;
        return Drain(file, ref budget, $"The file is larger than {MaxFileBytes / 1024 / 1024} MB");
    }

    public static WidgetPackage Read(byte[] bytes)
    {
        if (bytes.Length > MaxFileBytes) throw new WidgetException($"The file is larger than {MaxFileBytes / 1024 / 1024} MB");
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var zip = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
            var budget = MaxUnpackedBytes;
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName == "signature.json")
                    throw new WidgetException("This widget is signed by the gallery. This RevitFlux cannot check signatures yet: a newer version is needed.");
                if (entry.FullName is not (ManifestName or GraphName)) throw new WidgetException($"The file holds something a widget may not: '{WidgetText.Short(entry.FullName)}'");
                if (texts.ContainsKey(entry.FullName)) throw new WidgetException($"The file holds {entry.FullName} twice");
                using var content = entry.Open();
                texts[entry.FullName] = Utf8.GetString(Drain(content, ref budget, $"The file unpacks to more than {MaxUnpackedBytes / 1024 / 1024} MB"));
            }
        }
        catch (InvalidDataException) { throw new WidgetException("This is not a widget file, or it is damaged"); }
        catch (Exception ex) when (ex is DecoderFallbackException or NotSupportedException or EndOfStreamException)
        {
            throw new WidgetException("The file is damaged: " + WidgetText.Short(ex.Message, 120));
        }
        if (!texts.TryGetValue(ManifestName, out var manifestText)) throw new WidgetException($"The file has no {ManifestName}");
        if (!texts.TryGetValue(GraphName, out var graphText)) throw new WidgetException($"The file has no {GraphName}");

        var manifest = WidgetJson.Read<WidgetManifest>(manifestText, ManifestName, (raw, m) =>
        {
            m.Inputs ??= new List<WidgetInput>();
            return JObject.FromObject(m);
        });
        var problems = manifest.Problems();
        if (problems.Count > 0) throw new WidgetException(ManifestName + ": " + string.Join("; ", problems.Take(5)));

        FluxGraph? graph = null;
        WidgetJson.Read<FluxGraph>(graphText, GraphName, (raw, _) =>
        {
            // Counted before anything walks the graph.
            if (raw["nodes"] is not JArray nodes || nodes.Count == 0) throw new WidgetException("The widget's graph is empty");
            if (nodes.Count > MaxNodes) throw new WidgetException($"At most {MaxNodes} nodes ({nodes.Count})");
            if (raw["wires"] is JArray { Count: > MaxWires } wires) throw new WidgetException($"At most {MaxWires} wires ({wires.Count})");
            foreach (var node in nodes)
                if (node["inputs"] is JArray { Count: > ArgPaths.MaxInputs }) throw new WidgetException($"At most {ArgPaths.MaxInputs} inputs on a node");
            graph = FluxGraph.FromJson(graphText);
            return ArgsDigest.Parse(WidgetClean.Clean(graph, manifest.Name).ToJson());
        });
        return new WidgetPackage(manifest, graph!);
    }

    private static byte[] Drain(Stream source, ref int budget, string tooLarge)
    {
        using var all = new MemoryStream();
        var buffer = new byte[81920];
        int n;
        while ((n = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            if ((budget -= n) < 0) throw new WidgetException(tooLarge);
            all.Write(buffer, 0, n);
        }
        return all.ToArray();
    }
}
