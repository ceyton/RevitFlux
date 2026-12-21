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

[ToolSafety(true, false)]
public class GetElementParametersTool : ICortexTool
{
    public string Name => "get_element_parameters";
    public string Category => "Elements";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Parameters of elements: all, or the ones in parameterNames. Numbers come in project units with the unit.";
    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var elementIds = input["elementIds"]?.ToObject<long[]>();
        if (elementIds == null || elementIds.Length == 0)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                "elementIds is required and cannot be empty",
                suggestion: "Provide an array of Revit element IDs, e.g. {\"elementIds\": [606873]}");

        var includeTypeParams = input["includeTypeParameters"]?.Value<bool>() ?? true;
        var names = (input["parameterNames"]?.ToObject<string[]>() ?? Array.Empty<string>())
            .Select(n => (n ?? "").Trim()).Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                "No active document in session");

        var results = new List<object>();
        // Cache type elements to avoid repeated lookups when many elements share the same type
        var typeCache = new Dictionary<ElementId, Element?>();

        foreach (var id in elementIds)
        {
#if REVIT2024_OR_GREATER
            var elementId = new ElementId(id);
#else
            var elementId = new ElementId((int)id);
#endif
            var element = doc.GetElement(elementId);
            if (element == null)
            {
                results.Add(new { elementId = id, error = $"Element {id} not found" });
                continue;
            }

            var found = new List<(Parameter Parameter, bool IsType)>();

            // Instance parameters
            foreach (Parameter param in element.Parameters)
            {
                found.Add((param, false));
            }

            // Type parameters (with cache)
            if (includeTypeParams)
            {
                var typeId = element.GetTypeId();
                if (typeId != ElementId.InvalidElementId)
                {
                    if (!typeCache.TryGetValue(typeId, out var typeElement))
                    {
                        typeElement = doc.GetElement(typeId);
                        typeCache[typeId] = typeElement;
                    }

                    if (typeElement != null)
                    {
                        foreach (Parameter param in typeElement.Parameters)
                        {
                            found.Add((param, true));
                        }
                    }
                }
            }

            List<string>? notFound = null;
            if (names.Count > 0)
            {
                var missing = names.Where(n => !found.Any(f => Matches(f.Parameter, f.IsType, n))).ToList();
                if (missing.Count > 0) notFound = missing;
                found = found.Where(f => names.Any(n => Matches(f.Parameter, f.IsType, n))).ToList();
            }

            results.Add(new
            {
#if REVIT2024_OR_GREATER
                elementId = element.Id.Value,
#else
                elementId = element.Id.IntegerValue,
#endif
                elementName = element.Name,
                category = element.Category?.Name,
                notFound,
                parameters = Rows(found)
            });
        }

        return CortexResult<object>.Ok(new
        {
            message = $"Retrieved parameters for {results.Count} elements",
            filtered = names.Count > 0,
            elements = results
        });
    }

    /// <summary>A display name (with or without the [Type] prefix) or a built-in parameter name.</summary>
    private static bool Matches(Parameter param, bool isType, string name)
    {
        var display = param.Definition?.Name ?? "";
        if (string.Equals(display, name, StringComparison.OrdinalIgnoreCase)) return true;
        if (isType && string.Equals(TypePrefix + display, name, StringComparison.OrdinalIgnoreCase)) return true;
        return ParameterLookup.TryParseBuiltInParameter(name, out var builtIn)
            && param.Id.Equals(new ElementId(builtIn));
    }

    private const string TypePrefix = "[Type] ";

    private static List<object> Rows(List<(Parameter Parameter, bool IsType)> found)
    {
        var values = found.Select(f => Value(f.Parameter)).ToList();
        var labels = ParameterLabels.For(found.Select((f, i) => new ParameterLabel
        {
            Name = (f.IsType ? TypePrefix : "") + (f.Parameter.Definition?.Name ?? "Unknown"),
            BuiltIn = ParameterLookup.GetBuiltInParameterName(f.Parameter),
            IsShared = f.Parameter.IsShared,
            Id = ToolHelpers.GetElementIdValue(f.Parameter.Id),
            Value = values[i]?.ToString()
        }).ToList());

        return found.Select((f, i) => (object)new
        {
            name = labels[i],
            builtInParameter = ParameterLookup.GetBuiltInParameterName(f.Parameter),
            value = values[i],
            // Revit's own number (feet, radians), for exact arithmetic.
            internalValue = f.Parameter.HasValue && f.Parameter.StorageType == StorageType.Double
                ? f.Parameter.AsDouble() : (double?)null,
            hasValue = f.Parameter.HasValue,
            isReadOnly = f.Parameter.IsReadOnly,
            isShared = f.Parameter.IsShared,
            storageType = f.Parameter.StorageType.ToString(),
            groupName = f.Parameter.Definition?.GetGroupTypeId()?.TypeId ?? string.Empty
        }).ToList();
    }

    private static object? Value(Parameter param)
    {
        if (!param.HasValue) return null;
        return param.StorageType switch
        {
            StorageType.String => param.AsString(),
            StorageType.Integer => (object)param.AsInteger(),
            StorageType.Double => (object?)ParameterText.WithUnit(param) ?? param.AsDouble(),
            StorageType.ElementId => ToolHelpers.GetElementIdValue(param.AsElementId()),
            _ => param.AsValueString()
        };
    }
}
