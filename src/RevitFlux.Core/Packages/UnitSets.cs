using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using RevitFlux.Core.Security;
using RevitFlux.Core.Storage;
using RevitFlux.Core.Workflows;

namespace RevitFlux.Core.Packages;

/// <summary>What happens to one thing on a sample sheet when the sheet is made for another unit.</summary>
public static class UnitKinds
{
    /// <summary>The same on every unit: placed or copied again.</summary>
    public const string Shared = "shared";
    /// <summary>A view of the unit: made again on the new unit.</summary>
    public const string Moved = "moved";
    /// <summary>A view of the surroundings (a location plan): made again, same crop.</summary>
    public const string Context = "context";
    /// <summary>A schedule that filters on the unit's number: made again with the new number.</summary>
    public const string Filtered = "filtered";
    /// <summary>Never copied: a person makes it, and the check list says so.</summary>
    public const string Manual = "manual";

    /// <summary>The kinds that make sense for a thing.</summary>
    public static string[] For(string what)
    {
        switch (what)
        {
            case "plan": return new[] { Moved, Context, Manual };
            case "section": case "elevation": return new[] { Moved, Manual };
            case "schedule": return new[] { Filtered, Shared, Manual };
            case "legend": case "drafting": case "text": case "symbol": case "lines": return new[] { Shared, Manual };
            default: return new[] { Manual };
        }
    }
}

/// <summary>One thing on a sample sheet.</summary>
public sealed class UnitItem
{
    /// <summary>Sheet and place in it, e.g. 2.3: stays the same for the life of the set.</summary>
    [JsonProperty("key")] public string Key { get; set; } = "";
    [JsonProperty("kind")] public string Kind { get; set; } = UnitKinds.Manual;
    /// <summary>plan | section | elevation | schedule | legend | drafting | text | symbol | lines | other</summary>
    [JsonProperty("what")] public string What { get; set; } = "other";
    [JsonProperty("name")] public string Name { get; set; } = "";
    [JsonProperty("why")] public string Why { get; set; } = "";
    /// <summary>The user set the kind: learning again keeps it.</summary>
    [JsonProperty("byUser")] public bool ByUser { get; set; }
    /// <summary>The view or schedule shown; empty for things drawn on the sheet itself.</summary>
    [JsonProperty("view")] public string ViewUid { get; set; } = "";
    /// <summary>The viewport, schedule or drawn elements on the sheet.</summary>
    [JsonProperty("ids")] public List<string> Uids { get; set; } = new List<string>();
    [JsonProperty("pattern")] public string NamePattern { get; set; } = "";
    /// <summary>On the sheet, mm.</summary>
    [JsonProperty("box")] public Rect2 Box { get; set; }
    [JsonProperty("turned")] public bool Turned { get; set; }
    [JsonProperty("scale")] public int Scale { get; set; }
    [JsonProperty("rule", NullValueHandling = NullValueHandling.Ignore)] public ViewRule? Rule { get; set; }
    /// <summary>Tags, dimensions and so on drawn in the sample's view: not made, told on the check list.</summary>
    [JsonProperty("drawn", NullValueHandling = NullValueHandling.Ignore)] public SortedDictionary<string, int>? Drawn { get; set; }
    /// <summary>What a person has to look at in this view on every unit.</summary>
    [JsonProperty("look", NullValueHandling = NullValueHandling.Ignore)] public string? Look { get; set; }
}

public sealed class UnitSheet
{
    [JsonProperty("sheet")] public string Uid { get; set; } = "";
    [JsonProperty("number")] public string Number { get; set; } = "";
    [JsonProperty("name")] public string Name { get; set; } = "";
    [JsonProperty("numberPattern")] public string NumberPattern { get; set; } = "";
    [JsonProperty("namePattern")] public string NamePattern { get; set; } = "";
    [JsonProperty("paper")] public Rect2 Paper { get; set; }
    [JsonProperty("items")] public List<UnitItem> Items { get; set; } = new List<UnitItem>();
}

/// <summary>The sheets of one finished unit, sorted into what changes from unit to unit.</summary>
public sealed class UnitSet
{
    [JsonProperty("format")] public int Format { get; set; } = 1;
    [JsonProperty("name")] public string Name { get; set; } = "";
    [JsonProperty("model")] public string Model { get; set; } = "";
    [JsonProperty("sample")] public UnitInfo Sample { get; set; } = new UnitInfo();
    [JsonProperty("sheets")] public List<UnitSheet> Sheets { get; set; } = new List<UnitSheet>();
    /// <summary>Digest of the set the user approved in Revit; any later edit makes it differ.</summary>
    [JsonProperty("approved", NullValueHandling = NullValueHandling.Ignore)] public string? Approved { get; set; }

    [JsonIgnore] public IEnumerable<UnitItem> Items => Sheets.SelectMany(s => s.Items);
    [JsonIgnore] public bool IsApproved => Approved != null && Approved == Digest();

    public string Digest() => UnitStore.Hash(JsonConvert.SerializeObject(new { Sample = Sample.State(), Sheets }));

    /// <summary>The first guess of a kind. Everything not understood is left to a person.</summary>
    public static (string Kind, string Why) Guess(string what, bool carriesNumber, ViewPlace? place, UnitFrame unit)
    {
        switch (what)
        {
            case "legend": case "drafting": case "symbol": return (UnitKinds.Shared, "the same on every unit");
            case "text": return (UnitKinds.Shared, carriesNumber ? "the unit's number in it is replaced" : "the same on every unit");
            case "schedule": return carriesNumber ? (UnitKinds.Filtered, "filters on the unit's number") : (UnitKinds.Shared, "does not filter on the unit's number");
            case "plan":
                if (place == null) return (UnitKinds.Context, "not cropped to the unit");
                var across = unit.Reach(place.Right);
                var along = unit.Reach(place.Axis);
                bool holds = place.Left <= across.Lo + 1 && place.RightEdge >= across.Hi - 1 && place.Bottom <= along.Lo + 1 && place.Top >= along.Hi - 1;
                var times = place.Wide * place.High / Math.Max(1, (across.Hi - across.Lo) * (along.Hi - along.Lo));
                if (holds) return times > 6 ? (UnitKinds.Context, "shows far more than the unit") : (UnitKinds.Moved, "cropped to the unit");
                var apart = place.RightEdge < across.Lo || place.Left > across.Hi || place.Top < along.Lo || place.Bottom > along.Hi;
                return apart ? (UnitKinds.Manual, "does not show the unit") : (UnitKinds.Manual, "shows only a part of the unit");
            case "section": case "elevation":
                return place == null ? (UnitKinds.Manual, "is not cropped") : (UnitKinds.Moved, "looks at the unit");
            case "lines": return (UnitKinds.Manual, "drawn by hand on the sheet");
            default: return (UnitKinds.Manual, "not a kind of view this tool makes");
        }
    }
}

/// <summary>What was made for one unit.</summary>
public sealed class UnitRecord
{
    [JsonProperty("unit")] public string Unit { get; set; } = "";
    [JsonProperty("set")] public string Set { get; set; } = "";
    [JsonProperty("state")] public string UnitState { get; set; } = "";
    /// <summary>By the sample sheet's UniqueId.</summary>
    [JsonProperty("sheets")] public Dictionary<string, MadeSheet> Sheets { get; set; } = new Dictionary<string, MadeSheet>();
    /// <summary>What was seen while making it that a person has to look at.</summary>
    [JsonProperty("look")] public List<CheckLine> Look { get; set; } = new List<CheckLine>();
    [JsonProperty("madeUtc")] public DateTime MadeUtc { get; set; }
}

public sealed class MadeSheet
{
    [JsonProperty("sheet")] public string Uid { get; set; } = "";
    [JsonProperty("number")] public string Number { get; set; } = "";
    /// <summary>Item key -> the view made for it.</summary>
    [JsonProperty("views")] public Dictionary<string, string> Views { get; set; } = new Dictionary<string, string>();
    /// <summary>How the sheet and its views were left: anything else now means somebody worked on it.</summary>
    [JsonProperty("left")] public string LeftAs { get; set; } = "";
}

/// <summary>The units of one model and what was made for them.</summary>
public sealed class UnitBook
{
    [JsonProperty("format")] public int Format { get; set; } = 1;
    [JsonProperty("model")] public string Model { get; set; } = "";
    /// <summary>By number.</summary>
    [JsonProperty("units")] public Dictionary<string, UnitInfo> Units { get; set; } = new Dictionary<string, UnitInfo>();
    [JsonProperty("records")] public Dictionary<string, UnitRecord> Records { get; set; } = new Dictionary<string, UnitRecord>();
}

/// <summary>Sets in ~/.revitflux/packages/&lt;name&gt;.unitset.json, units per model in units-&lt;model hash&gt;.json.</summary>
public sealed class UnitStore
{
    public UnitStore(string? folder = null) => Folder = folder ?? Path.Combine(CortexSettings.HomeFolder, "packages");

    public string Folder { get; }

    private string SetPath(string name) => Path.Combine(Folder, name.Trim() + ".unitset.json");
    private string BookPath(string model) => Path.Combine(Folder, "units-" + Hash(model) + ".json");

    public UnitSet? Load(string name) => PackageStore.ValidName(name) ? AtomicFile.Read<UnitSet>(SetPath(name)) : null;

    public void Save(UnitSet set)
    {
        if (!PackageStore.ValidName(set.Name)) throw new ArgumentException($"'{set.Name}' is not a valid name (letters, digits, space, . - ( ) _)");
        AtomicFile.Write(SetPath(set.Name), set);
    }

    public bool Delete(string name)
    {
        if (!PackageStore.ValidName(name) || !File.Exists(SetPath(name))) return false;
        File.Delete(SetPath(name));
        return true;
    }

    public List<string> List() => !Directory.Exists(Folder) ? new List<string>()
        : Directory.GetFiles(Folder, "*.unitset.json").Select(f => Path.GetFileName(f).Replace(".unitset.json", "")).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

    public UnitBook Book(string model) => AtomicFile.Read<UnitBook>(BookPath(model)) ?? new UnitBook { Model = model };

    public UnitBook Update(string model, Action<UnitBook> change) => AtomicFile.Update<UnitBook>(BookPath(model), b =>
    {
        var book = b ?? new UnitBook { Model = model };
        change(book);
        return book;
    });

    /// <summary>The model was saved for the first time: units, records and the sets learned in it follow.</summary>
    public bool MoveModel(string from, string to)
    {
        foreach (var set in List().Select(Load).Where(s => s != null && s.Model == from)) { set!.Model = to; Save(set); }
        return AtomicFile.Rekey<UnitBook>(BookPath(from), BookPath(to), b => b.Model = to);
    }

    internal static string Hash(string text)
    {
        using var sha = SHA256.Create();
        return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(text)).Take(8).Select(b => b.ToString("x2")));
    }
}
