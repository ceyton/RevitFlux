using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Core.Visibility;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Views;

/// <summary>
/// Applies the narrowest visibility fix explain_visibility found, in this view only: unhide the
/// element, reset temporary hide, or turn a category, filter or workset on in the view. Never
/// changes a view template (explain_visibility says how far a template change would reach).
/// </summary>
[ToolSafety(false, false)]
public class FixVisibilityTool : ICortexTool
{
    public string Name => "fix_visibility";
    public string Category => "Views";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Makes an element visible in one view with the narrowest fix explain_visibility proposed (never edits a view template).";

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var (doc, error) = ToolHelpers.RequireDocument(session);
        if (doc == null) return error!;
        var elementId = input["elementId"]?.Value<long?>() ?? 0;
        var e = doc.GetElement(ToolHelpers.ToElementId(elementId));
        if (e == null) return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, "elementId is required: an element of this model.");
        var viewId = input["viewId"]?.Value<long?>();
        var view = viewId == null ? doc.ActiveView : doc.GetElement(ToolHelpers.ToElementId(viewId.Value)) as View;
        if (view == null || view.IsTemplate || !view.AreGraphicsOverridesAllowed())
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "viewId must be a graphical view");

        var template = new ExplainVisibilityTool.TemplateControl(doc, view);
        var facts = ExplainVisibilityTool.Facts(doc, view, e, template);
        var fixes = facts.Where(f => f.Hides).Select(f => (fact: f, fix: VisibilityTrace.FixFor(f))).Where(x => x.fix.Automatic).ToList();
        var wanted = input["action"]?.ToString();
        if (wanted != null) fixes = fixes.Where(x => x.fix.Action == wanted).ToList();
        if (fixes.Count == 0)
        {
            var hides = facts.Where(f => f.Hides).ToList();
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                hides.Count == 0 ? "Nothing in this view's settings hides it: see explain_visibility (it may be covered)."
                : $"No fix this tool can make{(wanted != null ? $" with action '{wanted}'" : "")}: {string.Join("; ", hides.Select(f => VisibilityTrace.FixFor(f).Text))}");
        }
        var plan = new JObject
        {
            ["view"] = view.Name,
            ["changes"] = new JArray(fixes.Select(x => x.fix.Text)),
            ["reach"] = "this view only"
        };
        var other = facts.Where(f => f.Hides && !VisibilityTrace.FixFor(f).Automatic).Select(f => VisibilityTrace.FixFor(f).Text).ToList();
        if (other.Count > 0) plan["stillHiddenBy"] = new JArray(other);
        if (input["dryRun"]?.Value<bool?>() ?? true)
        {
            plan["dryRun"] = true;
            return CortexResult<object>.Ok(plan);
        }
        if (!session.RequestConfirmation("change visibility in this view", fixes.Count, $"'{view.Name}': {string.Join("; ", fixes.Select(x => x.fix.Text))}."))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Cancelled: nothing changed.");

        using (var tx = new Transaction(doc, "RevitFlux: Show element in view"))
        {
            var failures = TransactionFailureHandling.SuppressWarnings(tx);
            tx.Start();
            foreach (var (fact, fix) in fixes)
            {
                switch (fix.Action)
                {
                    case "unhide_element":
                        view.UnhideElements(new List<ElementId> { e.Id });
                        break;
                    case "reset_temporary":
                        view.DisableTemporaryViewMode(TemporaryViewMode.TemporaryHideIsolate);
                        break;
                    case "category_on":
                        if (fact.Target == "all model categories") view.AreModelCategoriesHidden = false;
                        else if (fact.Target == "all annotation categories") view.AreAnnotationCategoriesHidden = false;
                        else
                        {
                            var cat = e.Category?.Name == fact.Target ? e.Category : e.Category?.Parent?.Name == fact.Target ? e.Category.Parent : null;
                            if (cat != null) view.SetCategoryHidden(cat.Id, false);
                        }
                        break;
                    case "filter_off":
                        var filter = view.GetFilters().Select(id => doc.GetElement(id)).FirstOrDefault(f => f?.Name == fact.Target);
                        if (filter != null) view.SetFilterVisibility(filter.Id, true);
                        break;
                    case "workset_visible":
                        var ws = new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset).FirstOrDefault(w => w.Name == fact.Target);
                        if (ws != null) view.SetWorksetVisibility(ws.Id, WorksetVisibility.Visible);
                        break;
                }
            }
            if (tx.Commit() != TransactionStatus.Committed)
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, "Revit rolled the change back: " + TransactionFailureHandling.Describe(failures));
        }
        var shown = new FilteredElementCollector(doc, view.Id).ToElementIds().Contains(e.Id);
        plan["applied"] = true;
        plan["inView"] = shown;
        if (!shown) plan["note"] = other.Count > 0 ? "still hidden by the causes listed" : "Revit still does not collect it in this view: run explain_visibility again";
        return CortexResult<object>.Ok(plan);
    }
}
