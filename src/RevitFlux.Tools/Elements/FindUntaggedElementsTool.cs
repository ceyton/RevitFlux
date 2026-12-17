using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;

namespace RevitFlux.Tools.Elements;

/// <summary>
/// QA/audit tool — finds elements in specified categories that have no tag in the target view.
/// Mirrors the fork's FindUntaggedElementsEventHandler logic.
/// </summary>
[ToolSafety(true, false)]
public class FindUntaggedElementsTool : ICortexTool
{
    public string Name => "find_untagged_elements";
    public string Category => "Elements";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Finds elements of the given categories that have no tag in a view.";
    private static readonly List<BuiltInCategory> DefaultCategories = new List<BuiltInCategory>
    {
        BuiltInCategory.OST_Walls,
        BuiltInCategory.OST_Doors,
        BuiltInCategory.OST_Windows,
        BuiltInCategory.OST_Rooms,
        BuiltInCategory.OST_Floors,
        BuiltInCategory.OST_Columns,
        BuiltInCategory.OST_StructuralFraming
    };

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                "No active document in session");

        // ── Parse inputs ───────────────────────────────────────────────────
        var categoriesToken = input["categories"] as JArray;
        // Singular "category" alias: the server wrapper exposed it long before the
        // plural form, and direct-bridge callers still use it.
        if (categoriesToken == null && input["category"]?.Type == JTokenType.String)
            categoriesToken = new JArray(input["category"]!.ToString());
        var viewIdToken = input["viewId"]?.Value<long?>();
        var limit = input["limit"]?.Value<int>() ?? Paging.DefaultLimit;
        var offset = input["offset"]?.Value<int>() ?? 0;

        try
        {
            // ── Determine target view ──────────────────────────────────────
            View targetView;
            if (viewIdToken.HasValue)
            {
#if REVIT2024_OR_GREATER
                var viewElement = doc.GetElement(new ElementId(viewIdToken.Value));
#else
                var viewElement = doc.GetElement(new ElementId((int)viewIdToken.Value));
#endif
                targetView = viewElement as View
                    ?? throw new ArgumentException($"Element {viewIdToken.Value} is not a view");
            }
            else
            {
                targetView = doc.ActiveView;
            }

            if (targetView == null)
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                    "No active view available and no viewId was provided");

            // ── Parse categories ───────────────────────────────────────────
            List<BuiltInCategory> builtInCategories;
            if (categoriesToken != null && categoriesToken.Count > 0)
            {
                // Same names as the other tools: OST_ names, English names or display names.
                var ids = Utilities.CategoryResolver.ResolveMany(doc, categoriesToken.Select(t => t.ToString()), out var unknown);
                if (unknown.Count > 0)
                    return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                        Utilities.CategoryResolver.Unknown(doc, unknown));
                builtInCategories = ids.Select(id => (BuiltInCategory)(int)Utilities.ToolHelpers.GetElementIdValue(id)).ToList();
            }
            else
            {
                builtInCategories = DefaultCategories;
            }

            // ── Collect all IndependentTags in the view ────────────────────
            var taggedElementIds = new HashSet<long>();

            var tagCollector = new FilteredElementCollector(doc, targetView.Id)
                .OfClass(typeof(IndependentTag))
                .WhereElementIsNotElementType();

            foreach (IndependentTag tag in tagCollector)
            {
                foreach (var id in tag.GetTaggedLocalElementIds())
                {
                    if (id != ElementId.InvalidElementId)
                    {
#if REVIT2024_OR_GREATER
                        taggedElementIds.Add(id.Value);
#else
                        taggedElementIds.Add(id.IntegerValue);
#endif
                    }
                }
            }

            // ── Collect SpatialElementTags (room, space, area tags) ────────
            var spatialTagCollector = new FilteredElementCollector(doc, targetView.Id)
                .OfClass(typeof(SpatialElementTag))
                .WhereElementIsNotElementType();

            foreach (SpatialElementTag spatialTag in spatialTagCollector)
            {
                Element? taggedElement = null;
                if (spatialTag is RoomTag roomTag)
                    taggedElement = roomTag.Room;
                else if (spatialTag is Autodesk.Revit.DB.Mechanical.SpaceTag spaceTag)
                    taggedElement = spaceTag.Space;
                else if (spatialTag is AreaTag areaTag)
                    taggedElement = areaTag.Area;

                if (taggedElement != null)
                {
#if REVIT2024_OR_GREATER
                    taggedElementIds.Add(taggedElement.Id.Value);
#else
                    taggedElementIds.Add(taggedElement.Id.IntegerValue);
#endif
                }
            }

            // ── Find untagged elements in target categories ────────────────
            // Every match is counted; only the requested page is returned. Sorted by id, so
            // the pages of an unchanged model are the same on every call.
            var matches = new List<(long id, string name, string category)>();
            int totalChecked = 0;
            var seen = new HashSet<long>();

            foreach (var category in builtInCategories)
            {
                var elementCollector = new FilteredElementCollector(doc, targetView.Id)
                    .OfCategory(category)
                    .WhereElementIsNotElementType();

                foreach (var element in elementCollector)
                {
                    totalChecked++;
#if REVIT2024_OR_GREATER
                    long elementIdValue = element.Id.Value;
#else
                    long elementIdValue = element.Id.IntegerValue;
#endif
                    if (!taggedElementIds.Contains(elementIdValue) && seen.Add(elementIdValue))
                        matches.Add((elementIdValue, element.Name, element.Category?.Name ?? "Unknown"));
                }
            }

            var page = Paging.Cut(matches, m => m.id, offset, limit);
            return CortexResult<object>.Ok(new
            {
#if REVIT2024_OR_GREATER
                viewId = targetView.Id.Value,
#else
                viewId = (long)targetView.Id.IntegerValue,
#endif
                viewName = targetView.Name,
                totalElementsChecked = totalChecked,
                taggedCount = taggedElementIds.Count,
                matched = page.Matched,
                returned = page.Returned,
                remaining = page.Remaining,
                offset = page.Offset,
                nextOffset = page.NextOffset,
                truncated = page.Truncated,
                matchDigest = page.Digest,
                untaggedElements = page.Items.Select(m => new { elementId = m.id, name = m.name, category = m.category }).ToList()
            });
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown,
                $"Failed to find untagged elements: {ex.Message}");
        }
    }
}
