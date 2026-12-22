using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using RevitFlux.Core.Graphs;
using RevitFlux.Core.Security;
using RevitFlux.Core.Storage;
using RevitFlux.Core.Tools;

namespace RevitFlux.Core.Widgets;

public sealed class InstalledWidget
{
    [JsonProperty("id")] public string Id { get; set; } = "";
    [JsonProperty("version")] public string Version { get; set; } = "";
    [JsonProperty("name")] public string Name { get; set; } = "";
    /// <summary>This computer's own identity for it: what it makes is bound to this, never to an
    /// id in the file, so two files cannot claim each other's elements.</summary>
    [JsonProperty("workflowId")] public string WorkflowId { get; set; } = "";
    [JsonProperty("granted"), JsonConverter(typeof(StringEnumConverter))] public ToolEffects Granted { get; set; }
    [JsonProperty("sha256")] public string Sha256 { get; set; } = "";
    [JsonProperty("installedUtc")] public DateTime InstalledUtc { get; set; }
}

/// <summary>Installed widgets: ~/.revitflux/widgets/&lt;id&gt;/&lt;version&gt;.fluxwidget and installed.json.</summary>
public sealed class WidgetStore
{
    private sealed class Index
    {
        [JsonProperty("format")] public int Format { get; set; } = 1;
        /// <summary>Widgets made here, by the graph they were made from: exporting again is a new version of the same widget.</summary>
        [JsonProperty("made")] public Dictionary<string, WidgetRef> Made { get; set; } = new Dictionary<string, WidgetRef>();
        [JsonProperty("widgets")] public List<InstalledWidget> Widgets { get; set; } = new List<InstalledWidget>();
    }

    public WidgetStore(string? folder = null) => Folder = folder ?? Path.Combine(CortexSettings.HomeFolder, "widgets");

    public string Folder { get; }
    private string IndexPath => Path.Combine(Folder, "installed.json");

    public string PathFor(string id, string version)
    {
        if (!WidgetManifest.IsId(id) || !WidgetManifest.IsVersion(version)) throw new WidgetException("Not a widget id and version");
        return Path.Combine(Folder, id, version + WidgetFile.Extension);
    }

    public IReadOnlyList<InstalledWidget> List() =>
        (AtomicFile.Read<Index>(IndexPath) ?? new Index()).Widgets.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>By id, or by name when only one has it.</summary>
    public InstalledWidget? Find(string idOrName)
    {
        var all = List();
        if (all.FirstOrDefault(w => w.Id == idOrName) is { } exact) return exact;
        var named = all.Where(w => string.Equals(w.Name, idOrName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (named.Count > 1) throw new WidgetException($"{named.Count} widgets are called '{WidgetText.Short(idOrName)}': use the id ({string.Join(", ", named.Select(w => w.Id))})");
        return named.FirstOrDefault();
    }

    /// <summary>Why this file cannot take the place of what is installed, or null.</summary>
    public static string? Conflict(InstalledWidget? installed, WidgetManifest manifest, byte[] bytes)
    {
        if (installed == null) return null;
        var order = WidgetManifest.Compare(manifest.Version, installed.Version);
        if (order < 0) return $"version {installed.Version} is installed and this file is older ({manifest.Version}). Remove the installed one first to go back";
        if (order == 0 && Hash(bytes) != installed.Sha256) return $"version {manifest.Version} is installed with other contents. A changed widget needs a new version";
        return null;
    }

    /// <summary>Keeps the file and what the user agreed to. An update keeps the local identity, so
    /// it recognises what the version before made.</summary>
    public InstalledWidget Install(byte[] bytes, ToolEffects granted)
    {
        var package = WidgetFile.Read(bytes);
        var report = WidgetCheck.Analyze(package.Manifest, package.Graph);
        if (report.Problems.Count > 0) throw new WidgetException("Not a safe widget: " + string.Join("; ", report.Problems.Take(5)));
        if ((report.Effects & ~granted) != 0) throw new WidgetException("The widget does more than was agreed to");
        var m = package.Manifest;
        InstalledWidget? made = null;
        AtomicFile.Update<Index>(IndexPath, index =>
        {
            index ??= new Index();
            var old = index.Widgets.FirstOrDefault(w => w.Id == m.Id);
            if (Conflict(old, m, bytes) is { } why) throw new WidgetException(why);
            // Only now: a refused file never touches the one that is installed.
            AtomicFile.WriteBytes(PathFor(m.Id, m.Version), bytes);
            index.Widgets.RemoveAll(w => w.Id == m.Id);
            index.Widgets.Add(made = new InstalledWidget
            {
                Id = m.Id, Version = m.Version, Name = m.Name, WorkflowId = old?.WorkflowId ?? FluxGraph.NewId("wf-"),
                Granted = report.Effects, Sha256 = Hash(bytes), InstalledUtc = DateTime.UtcNow
            });
            return index;
        });
        return made!;
    }

    /// <summary>The installed widget, checked again: the file must be the one that was installed
    /// and still do no more than was agreed to.</summary>
    public WidgetPackage Load(InstalledWidget installed)
    {
        var path = PathFor(installed.Id, installed.Version);
        if (!File.Exists(path)) throw new WidgetException($"The file of '{installed.Name}' is gone. Import it again.");
        var bytes = WidgetFile.ReadBytes(path);
        if (Hash(bytes) != installed.Sha256) throw new WidgetException($"The file of '{installed.Name}' changed since it was installed. Remove the widget and import it again.");
        var package = WidgetFile.Read(bytes);
        var report = WidgetCheck.Analyze(package.Manifest, package.Graph);
        if (report.Problems.Count > 0) throw new WidgetException($"'{installed.Name}' cannot run: {string.Join("; ", report.Problems.Take(5))}");
        if ((report.Effects & ~installed.Granted) != 0) throw new WidgetException($"'{installed.Name}' does more than you agreed to. Remove the widget and import it again.");
        package.Graph.WorkflowId = installed.WorkflowId;
        return package;
    }

    /// <summary>Forgets the widget and its files. What it made in models stays.</summary>
    public bool Remove(string id)
    {
        InstalledWidget? gone = null;
        AtomicFile.Update<Index>(IndexPath, index =>
        {
            index ??= new Index();
            gone = index.Widgets.FirstOrDefault(w => w.Id == id);
            index.Widgets.RemoveAll(w => w.Id == id);
            return index;
        });
        if (gone == null) return false;
        var folder = Path.GetDirectoryName(PathFor(gone.Id, gone.Version))!;
        if (Directory.Exists(folder))
        {
            foreach (var file in Directory.GetFiles(folder, "*" + WidgetFile.Extension + "*")) File.Delete(file);
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        return true;
    }

    /// <summary>The widget last exported from this graph, or null.</summary>
    public WidgetRef? MadeFrom(string workflowId) =>
        (AtomicFile.Read<Index>(IndexPath) ?? new Index()).Made.TryGetValue(workflowId, out var made) ? made : null;

    public void RememberMade(string workflowId, WidgetManifest manifest) => AtomicFile.Update<Index>(IndexPath, index =>
    {
        index ??= new Index();
        index.Made[workflowId] = new WidgetRef { Id = manifest.Id, Version = manifest.Version };
        return index;
    });

    public static string Hash(byte[] bytes)
    {
        using var sha = SHA256.Create();
        return string.Concat(sha.ComputeHash(bytes).Select(b => b.ToString("x2")));
    }
}
