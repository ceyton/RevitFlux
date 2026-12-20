using System;
using System.Collections.Concurrent;
using System.Linq;
using Autodesk.Revit.DB;
using RevitFlux.Core.Results;

namespace RevitFlux.Tools.Utilities;

/// <summary>Parameter values as a person reads them: numbers in the project's units with the unit.</summary>
internal static class ParameterText
{
    private static readonly ConcurrentDictionary<string, string> Symbols = new ConcurrentDictionary<string, string>();

    /// <summary>The value in project units ("297 mm"), or null when the number has no unit.</summary>
    public static string? WithUnit(Parameter parameter)
    {
        if (parameter.StorageType != StorageType.Double) return null;
        try
        {
            if (!UnitUtils.IsMeasurableSpec(parameter.Definition.GetDataType())) return null;
            var unit = parameter.GetUnitTypeId();
            var symbol = Symbol(unit);
            return symbol.Length == 0 ? null
                : UnitText.Format(UnitUtils.ConvertFromInternalUnits(parameter.AsDouble(), unit), symbol);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }
    }

    /// <summary>Text, a number with its unit, or the name of the element the parameter points at.</summary>
    public static string? Display(Parameter parameter)
    {
        if (!parameter.HasValue) return null;
        switch (parameter.StorageType)
        {
            case StorageType.String: return parameter.AsString();
            case StorageType.Double: return WithUnit(parameter) ?? UnitText.Number(parameter.AsDouble());
            case StorageType.Integer: return parameter.AsValueString() ?? parameter.AsInteger().ToString();
            case StorageType.ElementId:
                return parameter.AsValueString() ?? ToolHelpers.GetElementIdValue(parameter.AsElementId()).ToString();
            default: return parameter.AsValueString();
        }
    }

    private static string Symbol(ForgeTypeId unit) => Symbols.GetOrAdd(unit.TypeId, id =>
    {
        var special = UnitText.SpecialSymbol(id);
        if (special != null) return special;
        try
        {
            var symbol = FormatOptions.GetValidSymbols(unit).FirstOrDefault(s => !string.IsNullOrEmpty(s.TypeId));
            return symbol != null ? LabelUtils.GetLabelForSymbol(symbol) : LabelUtils.GetLabelForUnit(unit);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return id;
        }
    });
}
