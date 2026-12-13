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

        IEnumerable<string> allCategories;
        var defaults = modelCategoryTokens == null && annotationCategoryTokens == null;
        if (defaults)
            allCategories = DefaultModelCategories.Concat(DefaultAnnotationCategories);
        else
            allCategories = (modelCategoryTokens ?? Array.Empty<string>())
                .Concat(annotationCategoryTokens ?? Array.Empty<string>());

        try
        {
            var categoryIds = Utilities.CategoryResolver.ResolveMany(doc, allCategories, out var unknown);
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
            var fieldSet = (fields != null && fields.Length > 0)
                ? new HashSet<string>(fields, StringComparer.OrdinalIgnoreCase)
                : null;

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
                elementInfos.Add(BuildElementInfo(doc, e, view, fieldSet));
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

    private static object BuildElementInfo(
        Document doc,
        Element element,
        View activeView,
        HashSet<string>? fieldSet)
    {
        var typeElem = doc.GetElement(element.GetTypeId());

        return new
        {
#if REVIT2024_OR_GREATER
            id           = element.Id.Value,
#else
            id           = (long)element.Id.IntegerValue,
#endif
            uniqueId     = element.UniqueId,
            name         = element.Name,
            category     = element.Category?.Name ?? "unknown",
            typeName     = typeElem?.Name,
            familyName   = GetFamilyName(element, typeElem),
            location     = GetLocation(element),
            properties   = GetProperties(element, fieldSet)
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

    private static object? GetLocation(Element element)
    {
        if (element.Location is LocationPoint lp)
        {
            var pt = lp.Point;
            return new
            {
                type = "point",
                x    = pt.X * MmPerFoot,
                y    = pt.Y * MmPerFoot,
                z    = pt.Z * MmPerFoot
            };
        }

        if (element.Location is LocationCurve lc)
        {
            var curve = lc.Curve;
            var start = curve.GetEndPoint(0);
            var end   = curve.GetEndPoint(1);
            return new
            {
                type   = "curve",
                startX = start.X * MmPerFoot,
                startY = start.Y * MmPerFoot,
                startZ = start.Z * MmPerFoot,
                endX   = end.X * MmPerFoot,
                endY   = end.Y * MmPerFoot,
                endZ   = end.Z * MmPerFoot,
                lengthMm = curve.Length * MmPerFoot
            };
        }

        return null;
    }

    private static Dictionary<string, string> GetProperties(Element element, HashSet<string>? fieldSet)
    {
        var props    = new Dictionary<string, string>();
        bool filtered = fieldSet != null;

        // ElementId
        if (!filtered || fieldSet!.Contains("ElementId"))
        {
#if REVIT2024_OR_GREATER
            props["ElementId"] = element.Id.Value.ToString();
#else
            props["ElementId"] = element.Id.IntegerValue.ToString();
#endif
        }

        // Location coordinates are already in "location"; repeat them only when asked for.
        if (!filtered) { }
        else if (element.Location is LocationPoint lp2)
        {
            var pt = lp2.Point;
            if (!filtered || fieldSet!.Contains("LocationX")) props["LocationX"] = (pt.X * MmPerFoot).ToString("F2");
            if (!filtered || fieldSet!.Contains("LocationY")) props["LocationY"] = (pt.Y * MmPerFoot).ToString("F2");
            if (!filtered || fieldSet!.Contains("LocationZ")) props["LocationZ"] = (pt.Z * MmPerFoot).ToString("F2");
        }
        else if (element.Location is LocationCurve lc2)
        {
            var curve  = lc2.Curve;
            var start2 = curve.GetEndPoint(0);
            var end2   = curve.GetEndPoint(1);
            if (!filtered || fieldSet!.Contains("StartX")) props["StartX"] = (start2.X * MmPerFoot).ToString("F2");
            if (!filtered || fieldSet!.Contains("StartY")) props["StartY"] = (start2.Y * MmPerFoot).ToString("F2");
            if (!filtered || fieldSet!.Contains("StartZ")) props["StartZ"] = (start2.Z * MmPerFoot).ToString("F2");
            if (!filtered || fieldSet!.Contains("EndX"))   props["EndX"]   = (end2.X * MmPerFoot).ToString("F2");
            if (!filtered || fieldSet!.Contains("EndY"))   props["EndY"]   = (end2.Y * MmPerFoot).ToString("F2");
            if (!filtered || fieldSet!.Contains("EndZ"))   props["EndZ"]   = (end2.Z * MmPerFoot).ToString("F2");
            if (!filtered || fieldSet!.Contains("Length")) props["Length"]  = (curve.Length * MmPerFoot).ToString("F2");
        }

        // Common named parameters
        var commonParams = new[] { "Comments", "Mark", "Level", "Family", "Type" };
        foreach (var paramName in commonParams)
        {
            if (filtered && !fieldSet!.Contains(paramName))
                continue;

            var param = element.LookupParameter(paramName);
            if (param == null || param.IsReadOnly) continue;

            string? val = param.StorageType switch
            {
                StorageType.String    => param.AsString() ?? string.Empty,
                StorageType.Double    => param.AsDouble().ToString("F2"),
                StorageType.Integer   => param.AsInteger().ToString(),
#if REVIT2024_OR_GREATER
                StorageType.ElementId => param.AsElementId().Value.ToString(),
#else
                StorageType.ElementId => param.AsElementId().IntegerValue.ToString(),
#endif
                _                     => null
            };

            if (val != null)
                props[paramName] = val;
        }

        return props;
    }
}
