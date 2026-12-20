using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;

namespace RevitFlux.Tools.Elements;

/// <summary>
/// Returns elements visible in the current active view, with optional category
/// and field filtering. Mirrors the fork's GetCurrentViewElementsEventHandler logic.
/// </summary>
[ToolSafety(true, false)]
public class GetCurrentViewElementsTool : ICortexTool
{
    public string Name => "get_current_view_elements";
    public string Category => "Elements";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Elements visible in a view (viewId, default the active view), filtered by category.";
    private const double MmPerFoot = 304.8;

    // Default model categories when none specified
    private static readonly IReadOnlyList<string> DefaultModelCategories = new[]
    {
        "OST_Walls",
        "OST_Doors",
        "OST_Windows",
        "OST_Furniture",
        "OST_Columns",
        "OST_Floors",
        "OST_Roofs",
        "OST_Stairs",
        "OST_StructuralFraming",
        "OST_Ceilings",
        "OST_MEPSpaces",
        "OST_Rooms"
    };

    // Default annotation categories when none specified
    private static readonly IReadOnlyList<string> DefaultAnnotationCategories = new[]
    {
        "OST_Dimensions",
        "OST_TextNotes",
        "OST_GenericAnnotation",
        "OST_WallTags",
        "OST_DoorTags",
        "OST_WindowTags",
        "OST_RoomTags",
        "OST_AreaTags",
        "OST_SpaceTags",
        "OST_ViewportLabels",
        "OST_TitleBlocks"
    };

    // A6: never materialize more than the requested rows, and stop building rows after this.
    private const int TimeBudgetMs = 20000;

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                "No active document in session");

        // ── Resolve the view: viewId, else the active view ─────────────────
        View? view;
        var viewIdValue = input["viewId"]?.Value<long>() ?? 0;
        if (viewIdValue > 0)
        {
            view = doc.GetElement(Utilities.ToolHelpers.ToElementId(viewIdValue)) as View;
            if (view == null)
                return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, $"No view with id {viewIdValue}");
        }
        else view = doc.ActiveView;

        if (view == null || view.ViewType == ViewType.ProjectBrowser || view.ViewType == ViewType.SystemBrowser
            || view.ViewType == ViewType.Internal || view.ViewType == ViewType.Undefined)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                $"The active view{(view != null ? $" ({view.ViewType})" : "")} has no elements to list.",
                suggestion: "Pass viewId (find view ids with find_tools 'view').");
        if (view.IsTemplate)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                $"View {viewIdValue} is a view template; templates contain no elements.");

        // ── Parse inputs ───────────────────────────────────────────────────
        var modelCategoryTokens      = input["modelCategoryList"]?.ToObject<string[]>();
        var annotationCategoryTokens = input["annotationCategoryList"]?.ToObject<string[]>();
        var limit                    = input["limit"]?.Value<int>() ?? 200;
        var fields                   = input["fields"]?.ToObject<string[]>();
        if (limit <= 0) limit = 200;
        var wanted = FieldList.Normalize(fields);
        var onlyFields = fields != null && fields.Any(f => !string.IsNullOrWhiteSpace(f));

        IEnumerable<string> allCategories;
        var defaults = modelCategoryTokens == null && annotationCategoryTokens == null;
        if (defaults)
            allCategories = DefaultModelCategories.Concat(DefaultAnnotationCategories);
        else
            allCategories = (modelCategoryTokens ?? Array.Empty<string>())
                .Concat(annotationCategoryTokens ?? Array.Empty<string>());

        try
        {
            var categoryIds = Utilities.CategoryResolver.ResolveMany(doc, allCategories, out var unknown, anyBuiltIn: true);
            if (!defaults && unknown.Count > 0)
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                    Utilities.CategoryResolver.Unknown(doc, unknown));

            var totalElementsInView = new FilteredElementCollector(doc, view.Id).GetElementCount();
            FilteredElementCollector Make()
            {
                var c = new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType();
                return categoryIds.Count > 0 ? c.WherePasses(new ElementMulticategoryFilter(categoryIds)) : c;
            }

            // GetElementCount does not build Element objects and the loop below stops at the
            // limit, so a view with hundreds of thousands of dimensions stays fast.
            var filteredCount = Make().GetElementCount();
            var collector = Make();
            var foundFields = new HashSet<string>();

            var clock = System.Diagnostics.Stopwatch.StartNew();
            var elementInfos = new List<object>();
            string? stopped = null;
            foreach (var e in collector)
            {
                if (elementInfos.Count >= limit) break;
                if (clock.ElapsedMilliseconds > TimeBudgetMs)
                {
                    stopped = $"time budget of {TimeBudgetMs / 1000}s reached; narrow by category or lower limit";
                    break;
                }
                elementInfos.Add(onlyFields ? BuildRow(doc, e, wanted, foundFields) : BuildElementInfo(doc, e));
            }

            return CortexResult<object>.Ok(new
            {
                viewId               = Utilities.ToolHelpers.GetElementIdValue(view.Id),
                viewName             = view.Name,
                totalElementsInView,
                filteredElementCount = filteredCount,
                returned             = elementInfos.Count,
                truncated            = elementInfos.Count < filteredCount,
                stopped,
                unknownFields        = UnknownFields(wanted, foundFields, elementInfos.Count),
                elements             = elementInfos
            });
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown,
                $"Failed to get view elements: {ex.Message}");
        }
    }

    // ── Element info builder ───────────────────────────────────────────────

    /// <summary>The id and only the asked-for fields, with the same keys in every row.</summary>
    private static Dictionary<string, object?> BuildRow(
        Document doc, Element element, List<string> fields, HashSet<string> found)
    {
        var typeElem = new Lazy<Element?>(() => doc.GetElement(element.GetTypeId()));
        var place = new Lazy<Dictionary<string, object?>?>(() => GetLocation(element));
        var row = new Dictionary<string, object?> { ["id"] = Utilities.ToolHelpers.GetElementIdValue(element.Id) };
        foreach (var field in fields)
        {
            switch (field)
            {
                case "uniqueId": row[field] = element.UniqueId; break;
                case "name": row[field] = element.Name; break;
                case "category": row[field] = element.Category?.Name; break;
                case "typeName": row[field] = typeElem.Value?.Name; break;
                case "familyName": row[field] = GetFamilyName(element, typeElem.Value); break;
                case "location": row[field] = place.Value; break;
                case "LocationX": row[field] = Coordinate(place.Value, "x"); break;
                case "LocationY": row[field] = Coordinate(place.Value, "y"); break;
                case "LocationZ": row[field] = Coordinate(place.Value, "z"); break;
                case "Length": row[field] = Coordinate(place.Value, "lengthMm") ?? Parameter(element, field); break;
                case "StartX": case "StartY": case "StartZ":
                case "EndX": case "EndY": case "EndZ":
                    row[field] = Coordinate(place.Value, char.ToLowerInvariant(field[0]) + field.Substring(1));
                    break;
                default:
                    var parameter = ParameterLookup.FindParameter(element, field, null, out _, out _);
                    if (parameter != null) found.Add(field);
                    row[field] = parameter == null ? null : Utilities.ParameterText.Display(parameter);
                    break;
            }
        }
        return row;
    }

    private static string? Parameter(Element element, string name)
    {
        var parameter = element.LookupParameter(name);
        return parameter == null ? null : Utilities.ParameterText.Display(parameter);
    }

    private static object? Coordinate(Dictionary<string, object?>? place, string key) =>
        place != null && place.TryGetValue(key, out var value) ? value : null;

    /// <summary>Null when every asked-for name was found, so the normal reply stays short.</summary>
    private static List<string>? UnknownFields(List<string> wanted, HashSet<string> found, int rows)
    {
        var unknown = rows == 0 ? new List<string>() : FieldList.Unknown(wanted, found);
        return unknown.Count == 0 ? null : unknown;
    }

    private static object BuildElementInfo(Document doc, Element element)
    {
        var typeElem = doc.GetElement(element.GetTypeId());

        return new
        {
            id           = Utilities.ToolHelpers.GetElementIdValue(element.Id),
            uniqueId     = element.UniqueId,
            name         = element.Name,
            category     = element.Category?.Name ?? "unknown",
            typeName     = typeElem?.Name,
            familyName   = GetFamilyName(element, typeElem),
            location     = GetLocation(element),
            properties   = GetProperties(element)
        };
    }

    private static string? GetFamilyName(Element element, Element? typeElem)
    {
        // Try built-in family param first, fall back to FamilySymbol.FamilyName
        var param = element.get_Parameter(BuiltInParameter.ELEM_FAMILY_PARAM);
        if (param?.HasValue == true)
            return param.AsValueString();

        if (typeElem is FamilySymbol fs)
            return fs.FamilyName;

        return null;
    }

    /// <summary>In mm. An element whose place cannot be read gives null, never an error for the whole list.</summary>
    private static Dictionary<string, object?>? GetLocation(Element element)
    {
        try
        {
            if (element.Location is LocationPoint lp)
                return At("point", lp.Point);
            return element.Location is LocationCurve lc && lc.Curve != null ? GetCurve(lc.Curve) : null;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }
    }

    private static Dictionary<string, object?> GetCurve(Curve curve)
    {
        if (curve.IsBound)
        {
            var start = curve.GetEndPoint(0);
            var end   = curve.GetEndPoint(1);
            return new Dictionary<string, object?>
            {
                ["type"]   = "curve",
                ["startX"] = Mm(start.X),
                ["startY"] = Mm(start.Y),
                ["startZ"] = Mm(start.Z),
                ["endX"]   = Mm(end.X),
                ["endY"]   = Mm(end.Y),
                ["endZ"]   = Mm(end.Z),
                ["lengthMm"] = Mm(curve.Length)
            };
        }

        // A full circle or ellipse has no ends; asking for them throws.
        if (curve is Arc arc)
        {
            var circle = At("circle", arc.Center);
            circle["radiusMm"] = Mm(arc.Radius);
            circle["lengthMm"] = Mm(2 * Math.PI * arc.Radius);
            return circle;
        }
        if (curve is Ellipse ellipse)
        {
            var full = At("ellipse", ellipse.Center);
            full["radiusXMm"] = Mm(ellipse.RadiusX);
            full["radiusYMm"] = Mm(ellipse.RadiusY);
            return full;
        }
        return new Dictionary<string, object?> { ["type"] = "unbound" };
    }

    private static Dictionary<string, object?> At(string type, XYZ point) => new Dictionary<string, object?>
    {
        ["type"] = type, ["x"] = Mm(point.X), ["y"] = Mm(point.Y), ["z"] = Mm(point.Z)
    };

    private static double Mm(double feet) => feet * MmPerFoot;

    private static Dictionary<string, string> GetProperties(Element element)
    {
        var props = new Dictionary<string, string>
        {
            ["ElementId"] = Utilities.ToolHelpers.GetElementIdValue(element.Id).ToString()
        };

        // Common named parameters
        foreach (var paramName in new[] { "Comments", "Mark", "Level", "Family", "Type" })
        {
            var param = element.LookupParameter(paramName);
            if (param == null || param.IsReadOnly) continue;

            string? val = param.StorageType switch
            {
                StorageType.String    => param.AsString() ?? string.Empty,
                StorageType.Double    => param.AsDouble().ToString("F2"),
                StorageType.Integer   => param.AsInteger().ToString(),
                StorageType.ElementId => Utilities.ToolHelpers.GetElementIdValue(param.AsElementId()).ToString(),
                _                     => null
            };

            if (val != null)
                props[paramName] = val;
        }

        return props;
    }
}
