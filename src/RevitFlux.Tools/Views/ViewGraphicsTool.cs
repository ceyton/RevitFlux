using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Views;

/// <summary>
/// Visibility/Graphics of a view or a view template: category visibility and overrides, and
/// the filters applied to it with their visibility and overrides.
/// </summary>
[ToolSafety(false, false)]
public class ViewGraphicsTool : ICortexTool
{
    public string Name => "view_graphics";
    public string Category => "Views";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Get or set V/G of a view or template: category visibility and overrides, filter visibility and overrides.";

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No active document in session");

        var viewIdValue = input["viewId"]?.Value<long>() ?? 0;
        var view = viewIdValue > 0 ? doc.GetElement(ToolHelpers.ToElementId(viewIdValue)) as View : doc.ActiveView;
        if (view == null)
            return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, $"No view with id {viewIdValue}");

        var action = (input["action"]?.Value<string>() ?? "get").ToLowerInvariant();
        try
        {
            if (action == "get") return Get(doc, view, input);
            if (action is not ("set_category" or "set_filter" or "remove_filter" or "reset_category"))
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'",
                    suggestion: "Use get, set_category, reset_category, set_filter or remove_filter.");

            // A view whose V/G is controlled by its template ignores the change silently.
            var templateNote = TemplateNote(doc, view);

            using var tx = new Transaction(doc, "RevitFlux: View Graphics");
            var failures = TransactionFailureHandling.SuppressWarnings(tx);
            tx.Start();
            var result = action switch
            {
                "set_category" => SetCategories(doc, view, input, reset: false),
                "reset_category" => SetCategories(doc, view, input, reset: true),
                "set_filter" => SetFilter(doc, view, input),
                _ => RemoveFilter(doc, view, input),
            };
            if (!result.Success)
            {
                tx.RollBack();
                return result;
            }
            if (tx.Commit() != TransactionStatus.Committed)
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                    $"Revit rolled back the change: {TransactionFailureHandling.Describe(failures)}");
            if (templateNote != null && result.Data is JObject data) data["warning"] = templateNote;
            return result;
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"view_graphics failed: {ex.Message}");
        }
    }

    private static string? TemplateNote(Document doc, View view)
    {
        if (view.IsTemplate || view.ViewTemplateId == ElementId.InvalidElementId) return null;
        var template = doc.GetElement(view.ViewTemplateId) as View;
        if (template == null) return null;
        var controlsVg = template.GetTemplateParameterIds().Any(id =>
            ToolHelpers.GetElementIdValue(id) == (long)BuiltInParameter.VIS_GRAPHICS_MODEL
            || ToolHelpers.GetElementIdValue(id) == (long)BuiltInParameter.VIS_GRAPHICS_FILTERS
            || ToolHelpers.GetElementIdValue(id) == (long)BuiltInParameter.VIS_GRAPHICS_ANNOTATION);
        var nonControlled = template.GetNonControlledTemplateParameterIds();
        var vgFree = nonControlled.Any(id => ToolHelpers.GetElementIdValue(id) == (long)BuiltInParameter.VIS_GRAPHICS_MODEL);
        return controlsVg && !vgFree
            ? $"Template '{template.Name}' (id {ToolHelpers.GetElementIdValue(template.Id)}) controls V/G of this view; change the template instead."
            : null;
    }

    private static CortexResult<object> Get(Document doc, View view, JObject input)
    {
        var names = input["categories"]?.ToObject<string[]>();
        IEnumerable<Autodesk.Revit.DB.Category> cats;
        if (names != null && names.Length > 0)
        {
            var ids = CategoryResolver.ResolveMany(doc, names, out var unknown);
            if (unknown.Count > 0)
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, CategoryResolver.Unknown(doc, unknown));
            cats = ids.Select(id => Autodesk.Revit.DB.Category.GetCategory(doc, id)).Where(c => c != null);
        }
        else cats = doc.Settings.Categories.Cast<Autodesk.Revit.DB.Category>();

        // Without a category list only the non-default ones are listed, to keep the reply small.
        var explicitList = names != null && names.Length > 0;
        var rows = new List<object>();
        foreach (var cat in cats)
        {
            if (!view.CanCategoryBeHidden(cat.Id) && !explicitList) continue;
            bool hidden;
            try { hidden = view.GetCategoryHidden(cat.Id); } catch { continue; }
            var ov = GraphicsSpec.Describe(doc, view.GetCategoryOverrides(cat.Id));
            if (!explicitList && !hidden && !ov.HasValues) continue;
            rows.Add(new { category = cat.Name, hidden, overrides = ov.HasValues ? ov : null });
        }

        var filters = view.GetFilters().Select(id => new
        {
            id = ToolHelpers.GetElementIdValue(id),
            name = doc.GetElement(id)?.Name,
            visible = view.GetFilterVisibility(id),
            enabled = FilterEnabled(view, id),
            overrides = GraphicsSpec.Describe(doc, view.GetFilterOverrides(id))
        }).ToList();

        return CortexResult<object>.Ok(new
        {
            viewId = ToolHelpers.GetElementIdValue(view.Id),
            viewName = view.Name,
            isTemplate = view.IsTemplate,
            template = view.ViewTemplateId != ElementId.InvalidElementId ? doc.GetElement(view.ViewTemplateId)?.Name : null,
            categories = rows,
            categoriesNote = explicitList ? null : "only hidden or overridden categories are listed",
            filters
        });
    }

    private static bool? FilterEnabled(View view, ElementId id)
    {
        try { return view.GetIsFilterEnabled(id); } catch { return null; }
    }

    private static CortexResult<object> SetCategories(Document doc, View view, JObject input, bool reset)
    {
        var names = input["categories"]?.ToObject<string[]>();
        if (names == null || names.Length == 0)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "categories is required");
        var ids = CategoryResolver.ResolveMany(doc, names, out var unknown);
        if (unknown.Count > 0)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, CategoryResolver.Unknown(doc, unknown));

        var visible = input["visible"]?.Value<bool?>();
        var spec = input["overrides"] as JObject;
        var replace = input["replace"]?.Value<bool>() ?? false;
        var done = new List<object>();
        foreach (var id in ids)
        {
            var cat = Autodesk.Revit.DB.Category.GetCategory(doc, id);
            if (visible.HasValue)
            {
                if (!view.CanCategoryBeHidden(id))
                    return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Category '{cat?.Name}' cannot be hidden in this view.");
                view.SetCategoryHidden(id, !visible.Value);
            }
            if (reset) view.SetCategoryOverrides(id, new OverrideGraphicSettings());
            else if (spec != null)
            {
                var ov = replace ? new OverrideGraphicSettings() : view.GetCategoryOverrides(id);
                var error = GraphicsSpec.Apply(doc, spec, ov);
                if (error != null)
                    return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, error, suggestion: "Override keys: " + GraphicsSpec.Keys);
                view.SetCategoryOverrides(id, ov);
            }
            done.Add(new
            {
                category = cat?.Name,
                hidden = view.GetCategoryHidden(id),
                overrides = GraphicsSpec.Describe(doc, view.GetCategoryOverrides(id))
            });
        }
        return CortexResult<object>.Ok(JObject.FromObject(new { viewName = view.Name, categories = done }));
    }

    private static ParameterFilterElement? FindFilter(Document doc, JObject input, out string? error)
    {
        error = null;
        var idValue = input["filterId"]?.Value<long>() ?? 0;
        var name = input["filterName"]?.Value<string>();
        Element? e = idValue > 0
            ? doc.GetElement(ToolHelpers.ToElementId(idValue))
            : new FilteredElementCollector(doc).OfClass(typeof(FilterElement))
                .FirstOrDefault(f => f.Name.Equals(name ?? "", StringComparison.OrdinalIgnoreCase));
        if (e is ParameterFilterElement pf) return pf;
        error = idValue > 0 || !string.IsNullOrEmpty(name)
            ? $"No parameter filter {(idValue > 0 ? "id " + idValue : "'" + name + "'")}. Create it with create_view_filter."
            : "filterId or filterName is required";
        return null;
    }

    private static CortexResult<object> SetFilter(Document doc, View view, JObject input)
    {
        var filter = FindFilter(doc, input, out var error);
        if (filter == null) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, error!);
        if (!view.IsFilterApplied(filter.Id)) view.AddFilter(filter.Id);
        var visible = input["visible"]?.Value<bool?>();
        if (visible.HasValue) view.SetFilterVisibility(filter.Id, visible.Value);
        var enabled = input["enabled"]?.Value<bool?>();
        if (enabled.HasValue) view.SetIsFilterEnabled(filter.Id, enabled.Value);
        if (input["overrides"] is JObject spec)
        {
            var replace = input["replace"]?.Value<bool>() ?? false;
            var ov = replace ? new OverrideGraphicSettings() : view.GetFilterOverrides(filter.Id);
            var specError = GraphicsSpec.Apply(doc, spec, ov);
            if (specError != null)
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, specError, suggestion: "Override keys: " + GraphicsSpec.Keys);
            view.SetFilterOverrides(filter.Id, ov);
        }
        return CortexResult<object>.Ok(JObject.FromObject(new
        {
            viewName = view.Name,
            filter = filter.Name,
            visible = view.GetFilterVisibility(filter.Id),
            overrides = GraphicsSpec.Describe(doc, view.GetFilterOverrides(filter.Id))
        }));
    }

    private static CortexResult<object> RemoveFilter(Document doc, View view, JObject input)
    {
        var filter = FindFilter(doc, input, out var error);
        if (filter == null) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, error!);
        if (!view.IsFilterApplied(filter.Id))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Filter '{filter.Name}' is not applied to '{view.Name}'.");
        view.RemoveFilter(filter.Id);
        return CortexResult<object>.Ok(JObject.FromObject(new { viewName = view.Name, removed = filter.Name }));
    }
}
