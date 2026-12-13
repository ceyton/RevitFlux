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
/// Lists, duplicates, deletes, renames, creates and converts view templates.
/// </summary>
[ToolSafety(false, true)]
public class ManageViewTemplatesTool : ICortexTool
{
    public string Name => "manage_view_templates";
    public string Category => "Views";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "List, duplicate, delete, rename view templates; create one from a view; convert one to another view type.";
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
                "list" => ListTemplates(doc, input),
                "duplicate" => DuplicateTemplate(doc, input),
                "delete" => DeleteTemplate(doc, input, session),
                "rename" => RenameTemplate(doc, input),
                "create_from_view" => CreateFromView(doc, input),
                "convert_type" => ConvertType(doc, input),
                _ => CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                    $"Unknown action: {action}", suggestion: "Use: list, duplicate, delete, rename, create_from_view, convert_type")
            };
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"Failed: {ex.Message}");
        }
    }

    private static CortexResult<object> ListTemplates(Document doc, JObject input)
    {
        var filterViewType = input["filterViewType"]?.Value<string>();
        var templates = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
            .Where(v => v.IsTemplate);
        if (!string.IsNullOrEmpty(filterViewType))
            templates = templates.Where(v => v.ViewType.ToString().Equals(filterViewType, StringComparison.OrdinalIgnoreCase));

        var result = templates.Select(v => new
        {
            id = ToolHelpers.GetElementIdValue(v.Id), name = v.Name, viewType = v.ViewType.ToString()
        }).ToList();
        return CortexResult<object>.Ok(new { templateCount = result.Count, templates = result });
    }

    private static View? GetView(Document doc, long id) => id > 0 ? doc.GetElement(ToolHelpers.ToElementId(id)) as View : null;

    private static CortexResult<object> Commit(Transaction tx, TransactionFailureHandling.FailureCapture failures, object data)
    {
        if (tx.Commit() != TransactionStatus.Committed)
            return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                $"Revit rolled back the transaction: {TransactionFailureHandling.Describe(failures)}",
                suggestion: "Fix the reported model errors and retry.");
        return CortexResult<object>.Ok(data);
    }

    // View.Duplicate throws for templates; copying the element is what Revit's own Duplicate does.
    private static CortexResult<object> DuplicateTemplate(Document doc, JObject input)
    {
        var templateIds = input["templateIds"]?.ToObject<List<long>>() ?? new List<long>();
        var single = input["templateId"]?.Value<long>() ?? 0;
        if (single > 0 && !templateIds.Contains(single)) templateIds.Add(single);
        if (templateIds.Count == 0)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "templateIds required");
        var newName = input["newName"]?.Value<string>();

        var results = new List<object>();
        int done = 0;
        using var tx = new Transaction(doc, "RevitFlux: Duplicate View Templates");
        var txFailures = TransactionFailureHandling.SuppressWarnings(tx);
        tx.Start();
        foreach (var tid in templateIds)
        {
            var template = GetView(doc, tid);
            if (template == null || !template.IsTemplate)
            {
                results.Add(new { originalId = tid, success = false,
                    message = template == null ? "Element not found" : "Not a view template" });
                continue;
            }
            try
            {
                var copied = ElementTransformUtils.CopyElements(doc, new List<ElementId> { template.Id }, doc,
                    Transform.Identity, new CopyPasteOptions());
                var newView = copied.Select(doc.GetElement).OfType<View>().FirstOrDefault(v => v.IsTemplate);
                if (newView == null)
                {
                    results.Add(new { originalId = tid, success = false, message = "Revit made no copy" });
                    continue;
                }
                if (!string.IsNullOrEmpty(newName))
                    newView.Name = templateIds.Count == 1 ? newName : $"{newName} {results.Count + 1}";
                results.Add(new { originalId = tid, newId = ToolHelpers.GetElementIdValue(newView.Id), newName = newView.Name });
                done++;
            }
            catch (Exception ex)
            {
                results.Add(new { originalId = tid, success = false,
                    message = $"Cannot duplicate template '{template.Name}': {ex.Message}" });
            }
        }
        return Commit(tx, txFailures, new { duplicatedCount = done, templates = results });
    }

    private static CortexResult<object> CreateFromView(Document doc, JObject input)
    {
        var view = GetView(doc, input["viewId"]?.Value<long>() ?? 0);
        if (view == null || view.IsTemplate)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "viewId of a view (not a template) required");
        var newName = input["newName"]?.Value<string>();

        using var tx = new Transaction(doc, "RevitFlux: Create View Template");
        var txFailures = TransactionFailureHandling.SuppressWarnings(tx);
        tx.Start();
        var template = view.CreateViewTemplate();
        if (!string.IsNullOrEmpty(newName)) template.Name = newName;
        if (input["assign"]?.Value<bool>() == true) view.ViewTemplateId = template.Id;
        return Commit(tx, txFailures, new
        {
            templateId = ToolHelpers.GetElementIdValue(template.Id), name = template.Name,
            viewType = template.ViewType.ToString()
        });
    }

    // A template only applies to one view type. Builds a template for another type from a view of
    // that type, then copies what both types share: detail level, scale, category V/G and filters.
    private static CortexResult<object> ConvertType(Document doc, JObject input)
    {
        var source = GetView(doc, input["templateId"]?.Value<long>() ?? 0);
        if (source == null || !source.IsTemplate)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "templateId of a view template required");

        var host = GetView(doc, input["viewId"]?.Value<long>() ?? 0);
        var typeName = input["targetViewType"]?.Value<string>();
        if (host == null && !string.IsNullOrEmpty(typeName))
        {
            if (!Enum.TryParse<ViewType>(typeName, true, out var vt))
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown view type '{typeName}'",
                    suggestion: "Use FloorPlan, CeilingPlan, Section, Elevation, ThreeD, DraftingView, Detail, AreaPlan or EngineeringPlan.");
            host = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                .FirstOrDefault(v => !v.IsTemplate && v.ViewType == vt);
            if (host == null)
                return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, $"No {vt} view to build the template from",
                    suggestion: "Create a view of that type first, or pass viewId.");
        }
        if (host == null || host.IsTemplate)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "targetViewType or viewId (a view of the target type) required");

        using var tx = new Transaction(doc, "RevitFlux: Convert View Template");
        var txFailures = TransactionFailureHandling.SuppressWarnings(tx);
        tx.Start();
        var target = host.CreateViewTemplate();
        var newName = input["newName"]?.Value<string>();
        target.Name = !string.IsNullOrEmpty(newName) ? newName : Unique(doc, $"{source.Name} ({host.ViewType})");

        var skipped = new List<string>();
        void Try(string what, Action act) { try { act(); } catch { skipped.Add(what); } }
        Try("detailLevel", () => target.DetailLevel = source.DetailLevel);
        if (target.CanModifyViewDiscipline()) Try("discipline", () => target.Discipline = source.Discipline);
        if (source.ViewType != ViewType.ThreeD && target.ViewType != ViewType.ThreeD)
            Try("scale", () => target.Scale = source.Scale);
        Try("displayStyle", () => target.DisplayStyle = source.DisplayStyle);

        int categories = 0;
        foreach (Category cat in doc.Settings.Categories)
        {
            CopyCategory(source, target, cat, ref categories, skipped);
            foreach (Category sub in cat.SubCategories)
                CopyCategory(source, target, sub, ref categories, skipped);
        }

        int filters = 0;
        foreach (var fid in source.GetFilters())
        {
            try
            {
                if (!target.IsFilterApplied(fid)) target.AddFilter(fid);
                target.SetFilterVisibility(fid, source.GetFilterVisibility(fid));
                target.SetFilterOverrides(fid, source.GetFilterOverrides(fid));
                target.SetIsFilterEnabled(fid, source.GetIsFilterEnabled(fid));
                filters++;
            }
            catch { skipped.Add($"filter {doc.GetElement(fid)?.Name}"); }
        }

        return Commit(tx, txFailures, new
        {
            templateId = ToolHelpers.GetElementIdValue(target.Id), name = target.Name,
            viewType = target.ViewType.ToString(), categoriesCopied = categories, filtersCopied = filters,
            skipped = skipped.Count > 0 ? skipped.Take(20).ToList() : null,
            skippedCount = skipped.Count > 20 ? skipped.Count : (int?)null,
            note = "View range, crop, depth and type-specific settings are not copied."
        });
    }

    private static void CopyCategory(View source, View target, Category cat, ref int count, List<string> skipped)
    {
        var id = cat.Id;
        try
        {
            bool changed = false;
            if (source.CanCategoryBeHidden(id) && target.CanCategoryBeHidden(id))
            {
                var hidden = source.GetCategoryHidden(id);
                if (hidden != target.GetCategoryHidden(id)) { target.SetCategoryHidden(id, hidden); changed = true; }
            }
            if (source.IsCategoryOverridable(id) && target.IsCategoryOverridable(id))
            {
                var ogs = source.GetCategoryOverrides(id);
                var had = GraphicsSpec.Describe(source.Document, target.GetCategoryOverrides(id)).Count > 0;
                if (GraphicsSpec.Describe(source.Document, ogs).Count > 0 || had)
                {
                    target.SetCategoryOverrides(id, ogs);
                    changed = true;
                }
            }
            if (changed) count++;
        }
        catch { skipped.Add($"category {cat.Name}"); }
    }

    private static string Unique(Document doc, string name)
    {
        var names = new HashSet<string>(new FilteredElementCollector(doc).OfClass(typeof(View))
            .Cast<View>().Where(v => v.IsTemplate).Select(v => v.Name));
        var candidate = name;
        for (int i = 2; names.Contains(candidate); i++) candidate = $"{name} {i}";
        return candidate;
    }

    private static CortexResult<object> DeleteTemplate(Document doc, JObject input, CortexSession session)
    {
        var templateIds = input["templateIds"]?.ToObject<List<long>>() ?? new List<long>();
        if (!session.RequestConfirmation("delete view template(s)", templateIds.Count))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Operation cancelled by user");
        using var tx = new Transaction(doc, "RevitFlux: Delete View Templates");
        var txFailures = TransactionFailureHandling.SuppressWarnings(tx);
        tx.Start();
        int deleted = 0;
        foreach (var tid in templateIds)
        {
#if REVIT2024_OR_GREATER
            var template = doc.GetElement(new ElementId(tid)) as View;
#else
            var template = doc.GetElement(new ElementId((int)tid)) as View;
#endif
            if (template != null && template.IsTemplate) { doc.Delete(template.Id); deleted++; }
        }
        if (tx.Commit() != TransactionStatus.Committed)
            return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                $"Revit rolled back the transaction: {TransactionFailureHandling.Describe(txFailures)}",
                suggestion: "Fix the reported model errors and retry.");
        return CortexResult<object>.Ok(new { deletedCount = deleted });
    }

    private static CortexResult<object> RenameTemplate(Document doc, JObject input)
    {
        var templateId = input["templateId"]?.Value<long>() ?? 0;
        var newName = input["newName"]?.Value<string>();
        if (templateId <= 0 || string.IsNullOrEmpty(newName))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "templateId and newName required");

#if REVIT2024_OR_GREATER
        var template = doc.GetElement(new ElementId(templateId)) as View;
#else
        var template = doc.GetElement(new ElementId((int)templateId)) as View;
#endif
        if (template == null || !template.IsTemplate)
            return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, "View template not found");

        using var tx = new Transaction(doc, "RevitFlux: Rename View Template");
        var txFailures = TransactionFailureHandling.SuppressWarnings(tx);
        tx.Start();
        var oldName = template.Name;
        template.Name = newName;
        if (tx.Commit() != TransactionStatus.Committed)
            return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                $"Revit rolled back the transaction: {TransactionFailureHandling.Describe(txFailures)}",
                suggestion: "Fix the reported model errors and retry.");
        return CortexResult<object>.Ok(new { oldName, newName, templateId });
    }
}
