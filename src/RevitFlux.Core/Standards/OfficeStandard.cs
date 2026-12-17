using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Core.Standards;

/// <summary>
/// An office standard: rules a model should meet, kept as JSON so an office can write, share
/// and version them. Checked by <see cref="StandardEngine"/> against what the add-in reads from
/// the model; some rules carry a fix the add-in can apply.
/// </summary>
public sealed class OfficeStandard
{
    [JsonProperty("name")] public string Name { get; set; } = "";
    [JsonProperty("description", NullValueHandling = NullValueHandling.Ignore)] public string? Description { get; set; }
    [JsonProperty("rules")] public List<StandardRule> Rules { get; set; } = new List<StandardRule>();

    public static OfficeStandard FromJson(string json) =>
        JsonConvert.DeserializeObject<OfficeStandard>(json) ?? throw new JsonException("Empty standard");

    public string ToJson() => JsonConvert.SerializeObject(this, Formatting.Indented,
        new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.Ignore });

    /// <summary>The built-in standard: problems almost every office wants to hear about.</summary>
    public static OfficeStandard Default() => new OfficeStandard
    {
        Name = "RevitFlux basics",
        Description = "Common model hygiene. Copy it with audit_model save to make your office's own.",
        Rules =
        {
            new StandardRule
            {
                Id = "view-copies", Title = "Views named as copies", Check = RuleCheck.Naming, Target = "views", Severity = "warning",
                Forbid = @"(?i)\bcopy\b|\(\d+\)\s*$",
                Fix = new JObject { ["find"] = @"(?i)\s*-?\s*copy(\s*\d+)?|\s*\(\d+\)\s*$", ["replace"] = "" }
            },
            new StandardRule
            {
                Id = "room-names", Title = "Rooms with the default name", Check = RuleCheck.Naming, Target = "rooms", Severity = "warning",
                Forbid = @"^\s*Room\s*$"
            },
            new StandardRule { Id = "warnings", Title = "Revit warnings", Check = RuleCheck.Max, Measure = "warnings", Max = 50, Severity = "warning" },
            new StandardRule { Id = "in-place", Title = "In-place families", Check = RuleCheck.Max, Measure = "in_place_families", Max = 5, Severity = "warning" },
            new StandardRule { Id = "cad-imports", Title = "Imported (not linked) CAD", Check = RuleCheck.Max, Measure = "cad_imports", Max = 0, Severity = "warning" },
            new StandardRule { Id = "unplaced-rooms", Title = "Rooms not placed or not enclosed", Check = RuleCheck.Max, Measure = "unplaced_rooms", Max = 0, Severity = "warning" },
            new StandardRule { Id = "empty-sheets", Title = "Sheets without views", Check = RuleCheck.Max, Measure = "sheets_without_views", Max = 0, Severity = "info" },
            new StandardRule { Id = "unplaced-views", Title = "Views not on a sheet", Check = RuleCheck.Max, Measure = "unplaced_views", Max = 150, Severity = "info" },
            new StandardRule { Id = "unused-families", Title = "Unused families", Check = RuleCheck.Max, Measure = "unused_families", Max = 40, Severity = "info" }
        }
    };
}

/// <summary>The kinds of check a rule can make.</summary>
public static class RuleCheck
{
    /// <summary>Names of a target (views, sheets, ...) match <c>pattern</c> and do not match <c>forbid</c>.</summary>
    public const string Naming = "naming";
    /// <summary>A parameter of a target or category has a value.</summary>
    public const string Required = "required";
    /// <summary>A parameter's value matches <c>pattern</c> or is one of <c>allowed</c> (empty values are left to required).</summary>
    public const string Value = "value";
    /// <summary>A measure of the model is at most <c>max</c>.</summary>
    public const string Max = "max";
    /// <summary>Views (of <c>viewType</c>) have a view template.</summary>
    public const string Template = "template";

    public static readonly string[] All = { Naming, Required, Value, Max, Template };
}

public sealed class StandardRule
{
    [JsonProperty("id")] public string Id { get; set; } = "";
    [JsonProperty("title", NullValueHandling = NullValueHandling.Ignore)] public string? Title { get; set; }
    /// <summary>error, warning or info.</summary>
    [JsonProperty("severity")] public string Severity { get; set; } = "warning";
    [JsonProperty("check")] public string Check { get; set; } = "";
    /// <summary>views, sheets, levels, grids, rooms, families, types, materials, filters, worksets; or a category (Walls, OST_Doors).</summary>
    [JsonProperty("target", NullValueHandling = NullValueHandling.Ignore)] public string? Target { get; set; }
    [JsonProperty("pattern", NullValueHandling = NullValueHandling.Ignore)] public string? Pattern { get; set; }
    [JsonProperty("forbid", NullValueHandling = NullValueHandling.Ignore)] public string? Forbid { get; set; }
    [JsonProperty("parameter", NullValueHandling = NullValueHandling.Ignore)] public string? Parameter { get; set; }
    [JsonProperty("allowed", NullValueHandling = NullValueHandling.Ignore)] public List<string>? Allowed { get; set; }
    /// <summary>max: warnings, in_place_families, cad_imports, unplaced_rooms, unplaced_views, sheets_without_views, unused_families, groups, imported_line_patterns.</summary>
    [JsonProperty("measure", NullValueHandling = NullValueHandling.Ignore)] public string? Measure { get; set; }
    [JsonProperty("max", NullValueHandling = NullValueHandling.Ignore)] public int? Max { get; set; }
    /// <summary>naming and template on views: only views of this type (FloorPlan, Section, ThreeD...).</summary>
    [JsonProperty("viewType", NullValueHandling = NullValueHandling.Ignore)] public string? ViewType { get; set; }
    /// <summary>naming: {find, replace} (regex). required: {value}. template: {template: name}.</summary>
    [JsonProperty("fix", NullValueHandling = NullValueHandling.Ignore)] public JObject? Fix { get; set; }
    [JsonProperty("enabled")] public bool Enabled { get; set; } = true;

    [JsonIgnore] public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? Id : Title!;
}

/// <summary>Standards in ~/.revitflux/standards/*.standard.json; the built-in one is always there.</summary>
public sealed class StandardStore
{
    public StandardStore(string folder) => Folder = folder;

    public string Folder { get; }

    /// <summary>~/.revitflux/standards, or under REVITFLUX_HOME.</summary>
    public static StandardStore Default() => new StandardStore(Path.Combine(Security.CortexSettings.HomeFolder, "standards"));

    private string PathOf(string name)
    {
        var safe = new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim();
        if (safe.Length == 0) throw new ArgumentException("A standard needs a name.");
        return Path.Combine(Folder, safe + ".standard.json");
    }

    public IReadOnlyList<string> List()
    {
        var names = new List<string> { OfficeStandard.Default().Name };
        if (Directory.Exists(Folder))
        {
            foreach (var file in Directory.GetFiles(Folder, "*.standard.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var s = OfficeStandard.FromJson(File.ReadAllText(file));
                    if (!names.Contains(s.Name, StringComparer.OrdinalIgnoreCase)) names.Add(s.Name);
                }
                catch (Exception ex) when (ex is JsonException or IOException) { /* a broken file is skipped */ }
            }
        }
        return names;
    }

    /// <summary>A saved standard by name; null or the built-in name gives the built-in one (unless saved over).</summary>
    public OfficeStandard? Load(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) name = OfficeStandard.Default().Name;
        var path = PathOf(name!);
        if (File.Exists(path)) return OfficeStandard.FromJson(File.ReadAllText(path));
        if (string.Equals(name, OfficeStandard.Default().Name, StringComparison.OrdinalIgnoreCase)) return OfficeStandard.Default();
        // A file whose name differs from the standard's name.
        if (Directory.Exists(Folder))
            foreach (var file in Directory.GetFiles(Folder, "*.standard.json"))
            {
                try
                {
                    var s = OfficeStandard.FromJson(File.ReadAllText(file));
                    if (string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) return s;
                }
                catch (Exception ex) when (ex is JsonException or IOException) { }
            }
        return null;
    }

    public string Save(OfficeStandard standard)
    {
        var problems = StandardEngine.Validate(standard);
        if (problems.Count > 0) throw new ArgumentException(string.Join(" ", problems));
        Directory.CreateDirectory(Folder);
        var path = PathOf(standard.Name);
        Storage.AtomicFile.WriteText(path, standard.ToJson());
        return path;
    }

    public bool Delete(string name)
    {
        var path = PathOf(name);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }
}
