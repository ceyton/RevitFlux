using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Elements;

/// <summary>
/// Loads a .rfa family, lists loaded families, or duplicates a family type.
/// </summary>
[ToolSafety(false, false)]
public class LoadFamilyTool : ICortexTool
{
    public string Name => "load_family";
    public string Category => "Elements";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Load (or reload with overwrite) a .rfa family without dialogs, list loaded families, or duplicate a family type.";
    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No active document in session");

        var action = input["action"]?.Value<string>() ?? "list";

        try
        {
            return action.ToLowerInvariant() switch
            {
                "load" => LoadFamily(doc, input, session),
                "list" => ListFamilies(doc, input),
                "duplicate_type" => DuplicateType(doc, input),
                _ => CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                    $"Unknown action: {action}", suggestion: "Use: load, list, duplicate_type")
            };
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"Failed: {ex.Message}");
        }
    }

    // Loading needs no confirmation: it adds types and is one undoable transaction. A dialog here
    // froze every later call when nobody was at the PC.
    private static CortexResult<object> LoadFamily(Document doc, JObject input, CortexSession session)
    {
        var familyPath = input["familyPath"]?.Value<string>();
        if (string.IsNullOrEmpty(familyPath))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "familyPath is required for load");
        if (!System.IO.File.Exists(familyPath))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"File not found: {familyPath}");

        var overwrite = input["overwrite"]?.Value<bool>() ?? false;
        var overwriteValues = input["overwriteParameterValues"]?.Value<bool>() ?? false;
        var name = System.IO.Path.GetFileNameWithoutExtension(familyPath);
        var existing = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>()
            .FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing != null && !overwrite)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                $"Family '{existing.Name}' (id {ToolHelpers.GetElementIdValue(existing.Id)}) is already loaded.",
                suggestion: "Pass overwrite=true to reload it from the file (overwriteParameterValues=true also resets type parameter values).");

        using var tx = new Transaction(doc, "RevitFlux: Load Family");
        var txFailures = TransactionFailureHandling.SuppressWarnings(tx);
        tx.Start();

        var options = new SilentLoadOptions(overwrite, overwriteValues);
        var loaded = doc.LoadFamily(familyPath, options, out var family);
        // A reload that changes nothing returns false with no family; the loaded one is current.
        if (!loaded && existing != null && overwrite) family = existing;
        if (family == null)
        {
            tx.RollBack();
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                $"Revit did not load '{familyPath}'. Check that it is a family file saved in this Revit version or older.");
        }
        if (tx.Commit() != TransactionStatus.Committed)
            return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                $"Revit rolled back the transaction: {TransactionFailureHandling.Describe(txFailures)}",
                suggestion: "Fix the reported model errors and retry.");

        var types = family.GetFamilySymbolIds()
            .Select(id => doc.GetElement(id) as FamilySymbol)
            .Where(fs => fs != null)
            .Select(fs => new { id = ToolHelpers.GetElementIdValue(fs!.Id), name = fs.Name })
            .ToList();

        return CortexResult<object>.Ok(new
        {
            familyId = ToolHelpers.GetElementIdValue(family.Id),
            familyName = family.Name,
            categoryName = family.FamilyCategory?.Name,
            status = existing == null ? "loaded" : loaded ? "reloaded" : "unchanged (file matches the loaded family)",
            fileModified = System.IO.File.GetLastWriteTime(familyPath).ToString("yyyy-MM-dd HH:mm"),
            typeCount = types.Count,
            types
        });
    }

    private sealed class SilentLoadOptions : IFamilyLoadOptions
    {
        private readonly bool _overwrite;
        private readonly bool _values;
        public SilentLoadOptions(bool overwrite, bool values) { _overwrite = overwrite; _values = values; }

        public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
        {
            overwriteParameterValues = _values;
            return _overwrite;
        }

        public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source,
            out bool overwriteParameterValues)
        {
            source = FamilySource.Family;
            overwriteParameterValues = _values;
            return _overwrite;
        }
    }

    private static CortexResult<object> ListFamilies(Document doc, JObject input)
    {
        var categoryFilter = input["categoryFilter"]?.Value<string>();
        var families = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>();

        if (!string.IsNullOrEmpty(categoryFilter))
        {
            var catId = Utilities.CategoryResolver.ResolveToId(doc, categoryFilter!);
            if (catId != ElementId.InvalidElementId)
                families = families.Where(f => f.FamilyCategory?.Id == catId);
        }

        var result = families.Select(f => new
        {
            id = ToolHelpers.GetElementIdValue(f.Id),
            name = f.Name,
            category = f.FamilyCategory?.Name,
            isEditable = f.IsEditable,
            typeCount = f.GetFamilySymbolIds().Count
        }).ToList();

        return CortexResult<object>.Ok(new { familyCount = result.Count, families = result });
    }

    private static CortexResult<object> DuplicateType(Document doc, JObject input)
    {
        var sourceTypeId = input["sourceTypeId"]?.Value<long>() ?? 0;
        var newTypeName = input["newTypeName"]?.Value<string>();

        if (sourceTypeId <= 0 || string.IsNullOrEmpty(newTypeName))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "sourceTypeId and newTypeName required");

#if REVIT2024_OR_GREATER
        var sourceType = doc.GetElement(new ElementId(sourceTypeId)) as FamilySymbol;
#else
        var sourceType = doc.GetElement(new ElementId((int)sourceTypeId)) as FamilySymbol;
#endif
        if (sourceType == null)
            return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, "Source family type not found");

        using var tx = new Transaction(doc, "RevitFlux: Duplicate Family Type");
        var txFailures = TransactionFailureHandling.SuppressWarnings(tx);
        tx.Start();
        var newType = sourceType.Duplicate(newTypeName) as FamilySymbol;
        if (tx.Commit() != TransactionStatus.Committed)
            return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                $"Revit rolled back the transaction: {TransactionFailureHandling.Describe(txFailures)}",
                suggestion: "Fix the reported model errors and retry.");

        return CortexResult<object>.Ok(new
        {
            newTypeId = newType != null ? ToolHelpers.GetElementIdValue(newType.Id) : 0,
            newTypeName = newType?.Name,
            familyName = sourceType.FamilyName
        });
    }
}
