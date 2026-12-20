using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using RevitFlux.Core.Security;
using RevitFlux.Core.Storage;

namespace RevitFlux.Core.Packages;

/// <summary>What packages a model holds: kept per model so a new task reuses them.</summary>
public sealed class PackageLedger
{
    [JsonProperty("format")] public int Format { get; set; } = 1;
    [JsonProperty("model")] public string Model { get; set; } = "";
    /// <summary>By room UniqueId.</summary>
    [JsonProperty("records")] public Dictionary<string, PackageRecord> Records { get; set; } = new Dictionary<string, PackageRecord>();
    /// <summary>Rooms the architect protected (an issued package), with the reason.</summary>
    [JsonProperty("protected")] public Dictionary<string, string> Protected { get; set; } = new Dictionary<string, string>();
}

/// <summary>
/// Learned rules in ~/.revitflux/packages/&lt;name&gt;.rules.json, and per model which rooms have
/// a package (ledger-&lt;model hash&gt;.json). Writes are atomic: a damaged file is set aside.
/// Rules are this computer's: they never travel with the model.
/// </summary>
public sealed class PackageStore
{
    public PackageStore(string? folder = null) =>
        Folder = folder ?? Path.Combine(CortexSettings.HomeFolder, "packages");

    public string Folder { get; }

    public static bool ValidName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 80 && Regex.IsMatch(name, @"^[\w][\w .\-()]*$");

    private string RulesPath(string name) => Path.Combine(Folder, name.Trim() + ".rules.json");
    private string LedgerPath(string model) => Path.Combine(Folder, "ledger-" + Hash(model) + ".json");

    public PackageRules? LoadRules(string name) => ValidName(name) ? AtomicFile.Read<PackageRules>(RulesPath(name)) : null;

    public void SaveRules(PackageRules rules)
    {
        if (!ValidName(rules.Name)) throw new ArgumentException($"'{rules.Name}' is not a valid name (letters, digits, space, . - ( ) _)");
        AtomicFile.Write(RulesPath(rules.Name), rules);
    }

    public bool DeleteRules(string name)
    {
        if (!ValidName(name) || !File.Exists(RulesPath(name))) return false;
        File.Delete(RulesPath(name));
        return true;
    }

    public List<string> List() => !Directory.Exists(Folder) ? new List<string>()
        : Directory.GetFiles(Folder, "*.rules.json").Select(f => Path.GetFileName(f).Replace(".rules.json", "")).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

    public PackageLedger Ledger(string model) => AtomicFile.Read<PackageLedger>(LedgerPath(model)) ?? new PackageLedger { Model = model };

    public PackageLedger UpdateLedger(string model, Action<PackageLedger> change) =>
        AtomicFile.Update<PackageLedger>(LedgerPath(model), l =>
        {
            var ledger = l ?? new PackageLedger { Model = model };
            change(ledger);
            return ledger;
        });

    /// <summary>The model was saved for the first time: its packages are kept under the new key.</summary>
    public bool MoveModel(string from, string to) =>
        AtomicFile.Rekey<PackageLedger>(LedgerPath(from), LedgerPath(to), l => l.Model = to);

    private static string Hash(string text)
    {
        using var sha = SHA256.Create();
        return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(text)).Take(8).Select(b => b.ToString("x2")));
    }
}
