using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Project;

/// <summary>
/// Loaded families: their types with instance counts, replacing one type by another in every
/// instance, and unloading a family. Changes preview first (dryRun) and ask the user.
/// </summary>
[ToolSafety(false, true)]
public class FamiliesTool : ICortexTool
{
    public string Name => "families";
    public string Category => "Project";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "A family's types with instance counts, replace a type in all instances, or unload a family.";

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var (doc, docError) = ToolHelpers.RequireDocument(session);
        if (doc == null) return docError!;
        var action = (input["action"]?.Value<string>() ?? "types").ToLowerInvariant();
        try
        {
            return action switch
            {
                "types" => Types(doc, input),
                "replace_type" => ReplaceType(doc, input, session),
                "unload" => Unload(doc, input, session),
                _ => CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'",
                    suggestion: "Use types, replace_type or unload (list families with load_family).")
            };
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"families {action} failed: {ex.Message}");
        }
    }

    private static Family? FindFamily(Document doc, JObject input)
    {
        if (input["familyId"] != null) return Spec.Get(doc, input["familyId"]) as Family;
        var name = input["familyName"]?.Value<string>();
        return name == null ? null : new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>()
            .FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private static Dictionary<ElementId, int> InstanceCounts(Document doc, Family family)
    {
        var typeIds = new HashSet<ElementId>(family.GetFamilySymbolIds());
        return new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).WhereElementIsNotElementType()
            .Select(e => e.GetTypeId()).Where(typeIds.Contains)
            .GroupBy(id => id).ToDictionary(g => g.Key, g => g.Count());
    }

    private static CortexResult<object> Types(Document doc, JObject input)
    {
        var family = FindFamily(doc, input);
        if (family == null) return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, "familyId or familyName not found");
        var counts = InstanceCounts(doc, family);
        var types = family.GetFamilySymbolIds().Select(id => doc.GetElement(id)).Where(t => t != null)
            .Select(t => new JObject { ["id"] = Spec.Id(t.Id), ["name"] = t.Name, ["instances"] = counts.TryGetValue(t.Id, out var n) ? n : 0 })
            .OrderBy(o => (string?)o["name"]).ToList();
        return CortexResult<object>.Ok(new JObject
        {
            ["family"] = family.Name,
            ["category"] = family.FamilyCategory?.Name,
            ["inPlace"] = family.IsInPlace,
            ["types"] = new JArray(types)
        });
    }

    private static CortexResult<object> ReplaceType(Document doc, JObject input, CortexSession session)
    {
        var from = Spec.Get(doc, input["fromTypeId"]) as ElementType;
        var to = Spec.Get(doc, input["toTypeId"]) as ElementType;
        if (from == null || to == null) return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, "fromTypeId and toTypeId must be types");
        if (from.Id == to.Id) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "fromTypeId and toTypeId are the same");
        if (from.Category?.Id != to.Category?.Id)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Types are in different categories ({from.Category?.Name} vs {to.Category?.Name})");

        var instances = new FilteredElementCollector(doc).WhereElementIsNotElementType()
            .Where(e => e.GetTypeId() == from.Id).ToList();
        if (instances.Count == 0) return CortexResult<object>.Ok(new JObject { ["replaced"] = 0, ["note"] = $"No instances of {from.Name}" });
        if (ToolHelpers.GetDryRun(input))
            return CortexResult<object>.Ok(new JObject { ["dryRun"] = true, ["wouldReplace"] = instances.Count, ["from"] = from.Name, ["to"] = to.Name });
        if (!session.RequestConfirmation($"replace type {from.Name} with {to.Name}", instances.Count))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Cancelled by the user");

        using var tx = new Transaction(doc, "RevitFlux: Replace Type");
        var failures = TransactionFailureHandling.SuppressWarnings(tx);
        tx.Start();
        var failed = new List<long>();
        foreach (var e in instances)
        {
            try { e.ChangeTypeId(to.Id); }
            catch { failed.Add(Spec.Id(e.Id)); }
        }
        if (tx.Commit() != TransactionStatus.Committed)
            return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, $"Revit rolled back the change: {TransactionFailureHandling.Describe(failures)}");
        var result = new JObject { ["replaced"] = instances.Count - failed.Count, ["from"] = from.Name, ["to"] = to.Name };
        if (failed.Count > 0) result["failedIds"] = new JArray(failed.Take(20));
        return CortexResult<object>.Ok(result);
    }

    private static CortexResult<object> Unload(Document doc, JObject input, CortexSession session)
    {
        var family = FindFamily(doc, input);
        if (family == null) return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, "familyId or familyName not found");
        var instances = InstanceCounts(doc, family).Values.Sum();
        if (ToolHelpers.GetDryRun(input))
            return CortexResult<object>.Ok(new JObject
            {
                ["dryRun"] = true,
                ["family"] = family.Name,
                ["types"] = family.GetFamilySymbolIds().Count,
                ["instancesDeleted"] = instances
            });
        if (!session.RequestConfirmation($"unload family {family.Name} and delete its {instances} instance(s)", Math.Max(1, instances)))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Cancelled by the user");

        using var tx = new Transaction(doc, "RevitFlux: Unload Family");
        var failures = TransactionFailureHandling.SuppressWarnings(tx);
        tx.Start();
        var familyName = family.Name; // the element is gone after Delete
        var deleted = doc.Delete(family.Id);
        if (tx.Commit() != TransactionStatus.Committed)
            return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, $"Revit rolled back the change: {TransactionFailureHandling.Describe(failures)}");
        return CortexResult<object>.Ok(new JObject { ["unloaded"] = familyName, ["elementsDeleted"] = deleted.Count });
    }
}
