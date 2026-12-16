using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Annotations;

/// <summary>
/// Lists, creates and edits filled region types (fill patterns, colors, line weight, masking)
/// and assigns a type to existing filled regions.
/// </summary>
[ToolSafety(false, false)]
public class FilledRegionTypesTool : ICortexTool
{
    public string Name => "filled_region_types";
    public string Category => "Annotations";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "List, create or edit filled region types (patterns, colors, line weight, masking); assign a type to regions.";

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No active document in session");

        var action = (input["action"]?.Value<string>() ?? "list").ToLowerInvariant();
        var types = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>().ToList();
        if (action == "list") return CortexResult<object>.Ok(List(doc, types));
        if (action is not ("create" or "set" or "assign"))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'",
                suggestion: "Use list, create, set or assign.");

        try
        {
            using var tx = new Transaction(doc, "RevitFlux: Filled Region Types");
            var failures = TransactionFailureHandling.SuppressWarnings(tx);
            tx.Start();
            var result = action switch
            {
                "create" => Create(doc, types, input),
                "set" => Set(doc, types, input),
                _ => Assign(doc, types, input),
            };
            if (!result.Success)
            {
                tx.RollBack();
                return result;
            }
            if (tx.Commit() != TransactionStatus.Committed)
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                    $"Revit rolled back the change: {TransactionFailureHandling.Describe(failures)}");
            return result;
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"filled_region_types failed: {ex.Message}");
        }
    }

    private static FilledRegionType? Find(List<FilledRegionType> types, JObject input, string idKey = "typeId", string nameKey = "typeName")
    {
        var id = input[idKey]?.Value<long>() ?? 0;
        if (id > 0) return types.FirstOrDefault(t => ToolHelpers.GetElementIdValue(t.Id) == id);
        var name = input[nameKey]?.Value<string>();
        return string.IsNullOrEmpty(name) ? null
            : types.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    private static CortexResult<object> NotFound(List<FilledRegionType> types) =>
        CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, "Filled region type not found",
            suggestion: "Types: " + string.Join(", ", types.Select(t => t.Name).Take(12)) + (types.Count > 12 ? $" (+{types.Count - 12} more)" : ""));

    private static CortexResult<object> Create(Document doc, List<FilledRegionType> types, JObject input)
    {
        var name = input["name"]?.Value<string>();
        if (string.IsNullOrWhiteSpace(name))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "name required");
        if (types.Any(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Type '{name}' already exists", suggestion: "Use action set.");
        var source = Find(types, input, "fromTypeId", "fromTypeName") ?? types.FirstOrDefault();
        if (source == null) return NotFound(types);
        var created = (FilledRegionType)source.Duplicate(name);
        var error = Apply(doc, created, input);
        return error != null
            ? CortexResult<object>.Fail(CortexErrorCode.InvalidInput, error)
            : CortexResult<object>.Ok(Describe(doc, created, null));
    }

    private static CortexResult<object> Set(Document doc, List<FilledRegionType> types, JObject input)
    {
        var type = Find(types, input);
        if (type == null) return NotFound(types);
        var newName = input["name"]?.Value<string>();
        if (!string.IsNullOrWhiteSpace(newName)) type.Name = newName;
        var error = Apply(doc, type, input);
        return error != null
            ? CortexResult<object>.Fail(CortexErrorCode.InvalidInput, error)
            : CortexResult<object>.Ok(Describe(doc, type, null));
    }

    private static CortexResult<object> Assign(Document doc, List<FilledRegionType> types, JObject input)
    {
        var type = Find(types, input);
        if (type == null) return NotFound(types);
        var ids = GeometryTools.Ids(input["regionIds"]);
        if (ids.Count == 0)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "regionIds required");
        var failed = new List<object>();
        int changed = 0;
        foreach (var id in ids)
        {
            if (doc.GetElement(ToolHelpers.ToElementId(id)) is not FilledRegion region)
            {
                failed.Add(new { id, reason = "not a filled region" });
                continue;
            }
            if (region.GetTypeId() == type.Id) { changed++; continue; }
            region.ChangeTypeId(type.Id);
            changed++;
        }
        return CortexResult<object>.Ok(new
        {
            type = type.Name, assigned = changed, failed = failed.Count > 0 ? failed : null,
        });
    }

    private static string? Apply(Document doc, FilledRegionType type, JObject input)
    {
        try
        {
            if (input["foregroundPattern"] is JToken fg)
            {
                var id = GraphicsSpec.FillPattern(doc, fg);
#if REVIT2024_OR_GREATER
                if (id != ElementId.InvalidElementId && !type.IsValidForegroundPatternId(id))
                    return $"'{fg}' cannot be a foreground pattern";
#endif
                type.ForegroundPatternId = id;
            }
            if (input["backgroundPattern"] is JToken bg)
            {
                var id = GraphicsSpec.FillPattern(doc, bg);
#if REVIT2024_OR_GREATER
                if (id != ElementId.InvalidElementId && !type.IsValidBackgroundPatternId(id))
                    return $"'{bg}' cannot be a background pattern";
#endif
                type.BackgroundPatternId = id;
            }
            if (GraphicsSpec.Col(input["foregroundColor"]) is Color fc) type.ForegroundPatternColor = fc;
            if (GraphicsSpec.Col(input["backgroundColor"]) is Color bc) type.BackgroundPatternColor = bc;
            if (input["lineWeight"] != null)
            {
                var w = input["lineWeight"]!.Value<int>();
                if (!FilledRegionType.IsValidLineWeight(w)) return $"Line weight {w} is not valid (1-16)";
                type.LineWeight = w;
            }
            if (input["masking"] != null) type.IsMasking = input["masking"]!.Value<bool>();
            return null;
        }
        catch (ArgumentException ex)
        {
            return ex.Message;
        }
    }

    private static object List(Document doc, List<FilledRegionType> types)
    {
        var counts = new FilteredElementCollector(doc).OfClass(typeof(FilledRegion)).Cast<FilledRegion>()
            .GroupBy(r => r.GetTypeId()).ToDictionary(g => g.Key, g => g.Count());
        return new
        {
            count = types.Count,
            types = types.Select(t => Describe(doc, t, counts.TryGetValue(t.Id, out var n) ? n : 0)).ToList(),
        };
    }

    private static object Describe(Document doc, FilledRegionType t, int? used) => new
    {
        id = ToolHelpers.GetElementIdValue(t.Id),
        name = t.Name,
        foregroundPattern = doc.GetElement(t.ForegroundPatternId)?.Name,
        foregroundColor = GraphicsSpec.Hex(t.ForegroundPatternColor),
        backgroundPattern = doc.GetElement(t.BackgroundPatternId)?.Name,
        backgroundColor = t.BackgroundPatternId == ElementId.InvalidElementId ? null : GraphicsSpec.Hex(t.BackgroundPatternColor),
        lineWeight = t.LineWeight,
        masking = t.IsMasking,
        regions = used,
    };
}
