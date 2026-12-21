using System;
using System.Globalization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace RevitFlux.Tools.Elements;

internal static class ParameterLookup
{
    public static Parameter? FindParameter(
        Element element,
        string? parameterName,
        string? builtInParameterName,
        out string requestedParameter,
        out string? matchedBuiltInParameter)
    {
        requestedParameter = FirstNonEmpty(builtInParameterName, parameterName);
        matchedBuiltInParameter = null;

        if (TryParseBuiltInParameter(builtInParameterName, out var explicitBuiltInParameter))
            return FindBuiltInParameter(element, explicitBuiltInParameter, out matchedBuiltInParameter);

        var namedParameter = FindNamedParameter(element, parameterName);
        if (namedParameter != null)
        {
            matchedBuiltInParameter = GetBuiltInParameterName(namedParameter);
            return namedParameter;
        }

        if (TryParseBuiltInParameter(parameterName, out var implicitBuiltInParameter))
            return FindBuiltInParameter(element, implicitBuiltInParameter, out matchedBuiltInParameter);

        return null;
    }

    public static string? GetBuiltInParameterName(Parameter param)
    {
        var idValue = GetElementIdValue(param.Id);
        if (idValue >= 0 || idValue < int.MinValue || idValue > int.MaxValue)
            return null;

        return BestName((int)idValue, param.Definition?.Name);
    }

    private static System.Collections.Generic.Dictionary<int, string[]>? _aliases;

    /// <summary>
    /// Several BuiltInParameter names share one value (Type Mark is both ALL_MODEL_TYPE_MARK and
    /// WINDOW_TYPE_ID), and Enum.ToString picks any of them. Prefer the ALL_MODEL_ name, else the
    /// one that shares most words with the parameter's display name.
    /// </summary>
    internal static string? BestName(int value, string? displayName)
    {
        if (_aliases == null)
        {
            var map = new System.Collections.Generic.Dictionary<int, System.Collections.Generic.List<string>>();
            foreach (var name in Enum.GetNames(typeof(BuiltInParameter)))
            {
                var v = (int)(BuiltInParameter)Enum.Parse(typeof(BuiltInParameter), name);
                if (!map.TryGetValue(v, out var list)) map[v] = list = new System.Collections.Generic.List<string>();
                list.Add(name);
            }
            var built = new System.Collections.Generic.Dictionary<int, string[]>();
            foreach (var kv in map) built[kv.Key] = kv.Value.ToArray();
            _aliases = built;
        }
        if (!_aliases.TryGetValue(value, out var names) || names.Length == 0) return null;
        if (names.Length == 1) return names[0];

        var words = (displayName ?? "").ToUpperInvariant()
            .Split(new[] { ' ', '_', '-', '/' }, StringSplitOptions.RemoveEmptyEntries);
        string? best = null;
        var bestScore = -1;
        foreach (var name in names)
        {
            var score = name.StartsWith("ALL_MODEL_", StringComparison.Ordinal) ? 100 : 0;
            foreach (var w in words)
                if (name.Contains(w)) score += 10;
            if (score > bestScore) { best = name; bestScore = score; }
        }
        return best;
    }

    private static Parameter? FindNamedParameter(Element element, string? parameterName)
    {
        if (string.IsNullOrWhiteSpace(parameterName))
            return null;

        var trimmedName = parameterName.Trim();
        var param = element.LookupParameter(trimmedName);
        if (param != null)
            return param;

        var typeElement = GetTypeElement(element);
        return typeElement?.LookupParameter(trimmedName);
    }

    private static Parameter? FindBuiltInParameter(
        Element element,
        BuiltInParameter builtInParameter,
        out string matchedBuiltInParameter)
    {
        matchedBuiltInParameter = BestName((int)builtInParameter, null) ?? builtInParameter.ToString();

        var param = element.get_Parameter(builtInParameter);
        if (param != null)
            return param;

        var typeElement = GetTypeElement(element);
        return typeElement?.get_Parameter(builtInParameter);
    }

    private static Element? GetTypeElement(Element element)
    {
        var typeId = element.GetTypeId();
        if (typeId != ElementId.InvalidElementId)
        {
            var typeElement = element.Document.GetElement(typeId);
            if (typeElement != null)
                return typeElement;
        }

        var areaReinforcement = element as AreaReinforcement;
        return areaReinforcement?.AreaReinforcementType;
    }

    internal static bool TryParseBuiltInParameter(string? value, out BuiltInParameter builtInParameter)
    {
        builtInParameter = default(BuiltInParameter);

        if (string.IsNullOrWhiteSpace(value))
            return false;

        var candidate = value.Trim();
        candidate = RemovePrefix(candidate, "Autodesk.Revit.DB.BuiltInParameter.");
        candidate = RemovePrefix(candidate, "BuiltInParameter.");

        int numericValue;
        if (int.TryParse(candidate, NumberStyles.Integer, CultureInfo.InvariantCulture, out numericValue))
        {
            builtInParameter = (BuiltInParameter)numericValue;
            return Enum.IsDefined(typeof(BuiltInParameter), builtInParameter);
        }

        return Enum.TryParse(candidate, true, out builtInParameter)
            && Enum.IsDefined(typeof(BuiltInParameter), builtInParameter);
    }

    private static string RemovePrefix(string value, string prefix)
    {
        return value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? value.Substring(prefix.Length)
            : value;
    }

    private static string FirstNonEmpty(string? first, string? second)
    {
        if (!string.IsNullOrWhiteSpace(first))
            return first.Trim();

        return string.IsNullOrWhiteSpace(second) ? "" : second.Trim();
    }

    private static long GetElementIdValue(ElementId id)
    {
#if REVIT2024_OR_GREATER
        return id.Value;
#else
        return id.IntegerValue;
#endif
    }
}
