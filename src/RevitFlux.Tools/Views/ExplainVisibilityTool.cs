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
/// Says whether elements show in a view; when not, what hides each (with who holds that setting:
/// the element, the view, or a template shared by other views), what was checked, what cannot be
/// known, and the narrowest correction.
/// </summary>
[ToolSafety(true, false)]
public class ExplainVisibilityTool : ICortexTool
{
    public string Name => "explain_visibility";
    public string Category => "Views";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Explains why elements are or are not visible in a view.";

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var (doc, error) = ToolHelpers.RequireDocument(session);
        if (error != null) return error;
        var ids = GeometryTools.Ids(input["elementIds"]);
        if (ids.Count == 0) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "elementIds is required");
        if (ids.Count > 200) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "at most 200 elementIds");

        try
        {
            var viewId = input["viewId"]?.Value<long?>();
            var view = viewId == null ? doc!.ActiveView : doc!.GetElement(ToolHelpers.ToElementId(viewId.Value)) as View;
            if (view == null || view.IsTemplate || !view.AreGraphicsOverridesAllowed())
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "viewId must be a graphical view");

            var visible = new HashSet<ElementId>(new FilteredElementCollector(doc, view.Id).ToElementIds());
            var template = new TemplateControl(doc, view);
            var results = new JArray();
            foreach (var id in ids)
            {
                var e = doc!.GetElement(ToolHelpers.ToElementId(id));
                if (e == null) { results.Add(new JObject { ["id"] = id, ["inView"] = false, ["causes"] = new JArray(new JObject { ["check"] = "element", ["finding"] = "element not found" }) }); continue; }
                // A section, elevation or callout view is shown here by its marker (a viewer).
                if (e is View target && !(e is ViewSheet))
                {
                    var marker = Marker(doc, view, target);
                    if (marker == null)
                    {
                        var why = Safe(() => MarkerFacts(doc, view, target, template));
                        if (!why.Any(f => f.Hides))
                            why.Add(new VisibilityFact { Check = "other", Hides = true, Certainty = Certainty.Likely, Detail = $"view '{target.Name}' has no marker in this view (it does not intersect it, or it is not a section, elevation or callout)" });
                        results.Add(VisibilityTrace.Describe(why, false).Also(o => o.AddFirst(new JProperty("id", id))));
                        continue;
                    }
                    e = marker;
                }
                var facts = Safe(() => Facts(doc, view, e, template));
                var inView = visible.Contains(e.Id);
                if (inView) facts.RemoveAll(f => f.Check == "viewRange" && f.Certainty == Certainty.Likely && f.Detail.StartsWith("starts above", StringComparison.Ordinal));
                results.Add(VisibilityTrace.Describe(facts, inView).Also(o => o.AddFirst(new JProperty("id", id))));
            }
            var body = new JObject { ["viewName"] = view.Name, ["results"] = results };
            if (template.Template != null) body["template"] = $"{template.Template.Name} ({template.Users} views)";
            body["note"] = "inView means Revit collects it for the view; it can still be covered by other elements. fix_visibility applies a fix whose action is given.";
            return CortexResult<object>.Ok(body);
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"explain_visibility failed: {ex.Message}");
        }
    }

    /// <summary>Which settings of the view its template holds, and how many views share that template.</summary>
    internal sealed class TemplateControl
    {
        private readonly HashSet<long> _controlled = new HashSet<long>();
        public TemplateControl(Document doc, View view)
        {
            if (view.ViewTemplateId == ElementId.InvalidElementId || doc.GetElement(view.ViewTemplateId) is not View t) return;
            Template = t;
            var free = new HashSet<long>(t.GetNonControlledTemplateParameterIds().Select(ToolHelpers.GetElementIdValue));
            foreach (var id in t.GetTemplateParameterIds())
                if (!free.Contains(ToolHelpers.GetElementIdValue(id))) _controlled.Add(ToolHelpers.GetElementIdValue(id));
            Users = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Count(v => !v.IsTemplate && v.ViewTemplateId == t.Id);
        }
        public View? Template { get; }
        public int Users { get; }
        public bool Holds(BuiltInParameter p) => Template != null && _controlled.Contains((long)p);

        public VisibilityFact Fact(string check, BuiltInParameter setting, string detail, string? target, Certainty certainty = Certainty.Known)
        {
            var held = Holds(setting);
            return new VisibilityFact
            {
                Check = check, Hides = true, Detail = detail, Target = target, Certainty = certainty,
                Holder = held ? Holder.Template : Holder.View, Template = held ? Template!.Name : null, TemplateUsers = held ? Users : 0
            };
        }
    }

    private static List<VisibilityFact> Safe(Func<List<VisibilityFact>> f)
    {
        try { return f(); }
        catch (Exception ex) { return new List<VisibilityFact> { new VisibilityFact { Check = "other", Certainty = Certainty.Uncertain, Detail = $"check failed: {ex.Message}" } }; }
    }

    private static VisibilityFact Pass(string check, Certainty c = Certainty.Known) => new VisibilityFact { Check = check, Certainty = c };

    internal static List<VisibilityFact> Facts(Document doc, View view, Element e, TemplateControl template)
    {
        var r = new List<VisibilityFact>();
        if (e.ViewSpecific && e.OwnerViewId != view.Id)
            r.Add(new VisibilityFact { Check = "other", Hides = true, Holder = Holder.Element, Detail = $"belongs to view '{doc.GetElement(e.OwnerViewId)?.Name}'" });
        r.Add(e.IsHidden(view) ? new VisibilityFact { Check = "element", Hides = true, Holder = Holder.Element, Detail = "hidden in this view (element)" } : Pass("element"));
        r.Add(view.IsTemporaryHideIsolateActive() ? new VisibilityFact { Check = "temporary", Hides = true, Detail = "temporary hide/isolate is active in this view" } : Pass("temporary"));

        var category = e.Category;
        if (category != null)
        {
            var annotation = category.CategoryType == CategoryType.Annotation;
            var setting = annotation ? BuiltInParameter.VIS_GRAPHICS_ANNOTATION : BuiltInParameter.VIS_GRAPHICS_MODEL;
            var off = view.CanCategoryBeHidden(category.Id) && view.GetCategoryHidden(category.Id);
            var parent = category.Parent;
            if (!off && parent != null && view.CanCategoryBeHidden(parent.Id) && view.GetCategoryHidden(parent.Id)) { off = true; category = parent; }
            r.Add(off ? template.Fact("category", setting, $"category '{category.Name}' is off", category.Name) : Pass("category"));
            if (!annotation && view.AreModelCategoriesHidden) r.Add(template.Fact("category", setting, "all model categories are off", "all model categories"));
            if (annotation && view.AreAnnotationCategoriesHidden) r.Add(template.Fact("category", setting, "all annotation categories are off", "all annotation categories"));
        }

        var filterHit = false;
        foreach (var filterId in view.GetFilters())
        {
            if (view.GetFilterVisibility(filterId)) continue;
            if (doc.GetElement(filterId) is not ParameterFilterElement f) continue;
            if (e.Category == null || !f.GetCategories().Contains(e.Category.Id)) continue;
            var rule = f.GetElementFilter();
            if (rule == null || rule.PassesFilter(e))
            {
                r.Add(template.Fact("filter", BuiltInParameter.VIS_GRAPHICS_FILTERS, $"view filter '{f.Name}' hides it", f.Name));
                filterHit = true;
            }
        }
        if (!filterHit) r.Add(Pass("filter"));

        if (doc.IsWorkshared && e.WorksetId != WorksetId.InvalidWorksetId)
        {
            var workset = doc.GetWorksetTable().GetWorkset(e.WorksetId);
            if (workset != null && workset.Kind == WorksetKind.UserWorkset)
            {
                if (!workset.IsOpen) r.Add(new VisibilityFact { Check = "workset", Hides = true, Holder = Holder.Workset, Target = workset.Name, Detail = $"workset '{workset.Name}' is closed" });
                else if (!view.IsWorksetVisible(workset.Id)) r.Add(template.Fact("workset", BuiltInParameter.VIS_GRAPHICS_WORKSETS, $"workset '{workset.Name}' is not visible in this view", workset.Name));
                else r.Add(Pass("workset"));
            }
        }

        var phase = view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId();
        if (phase != null && phase != ElementId.InvalidElementId && e.HasPhases())
        {
            var status = e.GetPhaseStatus(phase);
            var filterId = view.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER)?.AsElementId();
            var filter = filterId == null ? null : doc.GetElement(filterId) as PhaseFilter;
            if (status == ElementOnPhaseStatus.Past || status == ElementOnPhaseStatus.Future)
                r.Add(new VisibilityFact { Check = "phase", Hides = true, Holder = template.Holds(BuiltInParameter.VIEW_PHASE) ? Holder.Template : Holder.Element,
                    Template = template.Holds(BuiltInParameter.VIEW_PHASE) ? template.Template!.Name : null, TemplateUsers = template.Holds(BuiltInParameter.VIEW_PHASE) ? template.Users : 0,
                    Detail = $"phase: {status.ToString().ToLowerInvariant()} in view phase '{doc.GetElement(phase)?.Name}'" });
            else if (filter != null && status != ElementOnPhaseStatus.None && filter.GetPhaseStatusPresentation(status) == PhaseStatusPresentation.DontShow)
                r.Add(template.Fact("phase", BuiltInParameter.VIEW_PHASE_FILTER, $"phase filter '{filter.Name}' hides {status.ToString().ToLowerInvariant()} elements", filter.Name));
            else r.Add(Pass("phase"));
        }

        if (e.DesignOption != null && !e.DesignOption.IsPrimary)
            r.Add(new VisibilityFact { Check = "option", Hides = true, Certainty = Certainty.Likely, Detail = $"in secondary design option '{e.DesignOption.Name}' (shown only where the view picks that option)" });

        // Revit draws a door whose wall is hidden (seen in a Revit 2026 plan): worth a mention, not a cause.
        if (e is FamilyInstance fi && fi.Host is Element host && !(host is RevitLinkInstance))
        {
            var hostHidden = host.IsHidden(view) || (host.Category != null && view.CanCategoryBeHidden(host.Category.Id) && view.GetCategoryHidden(host.Category.Id));
            r.Add(hostHidden
                ? new VisibilityFact { Check = "host", Certainty = Certainty.Uncertain, Detail = $"its host {host.Category?.Name} {ToolHelpers.GetElementIdValue(host.Id)} is hidden in this view; that alone does not hide this element" }
                : Pass("host"));
        }
        if (e is RevitLinkInstance link)
        {
            if (link.GetLinkDocument() == null)
                r.Add(new VisibilityFact { Check = "link", Hides = true, Holder = Holder.Other, Target = link.Name, Detail = "is not loaded" });
            else r.Add(Pass("link"));
        }

        if (IsViewer(e))
        {
            var target = ViewOfMarker(doc, e);
            if (target != null) r.AddRange(MarkerFacts(doc, view, target, template));
            return r;
        }

        var box = e.get_BoundingBox(null);
        if (box == null)
        {
            // Links, grids and levels have no box of their own and are drawn all the same.
            if (e is DatumPlane datum && !datum.CanBeVisibleInView(view))
                r.Add(new VisibilityFact { Check = "other", Hides = true, Holder = Holder.Geometry, Detail = "does not stand upright on this view" });
            else if (!e.ViewSpecific && e is not (DatumPlane or RevitLinkInstance))
                r.Add(new VisibilityFact { Check = "other", Hides = true, Holder = Holder.Element, Certainty = Certainty.Likely, Detail = "has no model geometry" });
            return r;
        }

        if (view is View3D v3 && v3.IsSectionBoxActive)
        {
            var sb = v3.GetSectionBox();
            r.Add(Outside(box, sb.Transform.Inverse, sb.Min, sb.Max, true)
                ? new VisibilityFact { Check = "sectionBox", Hides = true, Holder = Holder.Geometry, Certainty = Certainty.Likely, Detail = "outside the section box" }
                : Pass("sectionBox", Certainty.Likely));
        }
        else if (view.CropBoxActive && view is not View3D)
        {
            var crop = view.CropBox;
            r.Add(Outside(box, crop.Transform.Inverse, crop.Min, crop.Max, view is ViewSection)
                ? new VisibilityFact { Check = "crop", Hides = true, Holder = Holder.Geometry, Certainty = Certainty.Likely, Detail = "outside the crop region (or the far clip)" }
                : Pass("crop", Certainty.Likely));
        }

        if (view is ViewPlan plan && plan.GenLevel != null)
        {
            var range = plan.GetViewRange();
            var top = Elevation(doc, range, PlanViewPlane.TopClipPlane);
            var cut = Elevation(doc, range, PlanViewPlane.CutPlane);
            var depth = Elevation(doc, range, PlanViewPlane.ViewDepthPlane);
            var ceiling = plan.ViewType == ViewType.CeilingPlan;
            var hi = ceiling ? Max(top, depth) : top;
            var lo = ceiling ? cut : depth;
            var before = r.Count;
            if (hi != null && box.Min.Z > hi.Value)
                r.Add(template.Fact("viewRange", BuiltInParameter.PLAN_VIEW_RANGE, $"above the view range (bottom {GeometryTools.Round(box.Min.Z)}, limit {GeometryTools.Round(hi.Value)} mm)", null, Certainty.Likely));
            if (!ceiling && cut != null && box.Min.Z > cut.Value && (hi == null || box.Min.Z <= hi.Value))
                r.Add(template.Fact("viewRange", BuiltInParameter.PLAN_VIEW_RANGE, $"starts above the cut plane ({GeometryTools.Round(cut.Value)} mm), so most categories do not show in plan", null, Certainty.Likely));
            if (lo != null && box.Max.Z < lo.Value)
                r.Add(template.Fact("viewRange", BuiltInParameter.PLAN_VIEW_RANGE, $"below the view range (top {GeometryTools.Round(box.Max.Z)}, limit {GeometryTools.Round(lo.Value)} mm)", null, Certainty.Likely));
            if (r.Count == before) r.Add(Pass("viewRange", Certainty.Likely));
        }
        r.Add(new VisibilityFact { Check = "covered", Certainty = Certainty.Uncertain, Detail = "whether other elements cover it is not checked" });
        return r;
    }

    private static bool IsViewer(Element e) =>
        e.Category != null && ToolHelpers.GetElementIdValue(e.Category.Id) == (long)BuiltInCategory.OST_Viewers;

    /// <summary>The marker element of <paramref name="target"/> collected in <paramref name="view"/>.</summary>
    private static Element? Marker(Document doc, View view, View target) =>
        new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_Viewers)
            .FirstOrDefault(m => m.Name == target.Name);

    private static View? ViewOfMarker(Document doc, Element marker) =>
        new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
            .FirstOrDefault(v => !v.IsTemplate && v.Name == marker.Name && v.ViewType != ViewType.DrawingSheet);

    /// <summary>Why a section, elevation or callout marker may not show in a view.</summary>
    private static List<VisibilityFact> MarkerFacts(Document doc, View view, View target, TemplateControl template)
    {
        var r = new List<VisibilityFact>();
        var viewers = Autodesk.Revit.DB.Category.GetCategory(doc, BuiltInCategory.OST_Viewers);
        if (viewers != null && view.CanCategoryBeHidden(viewers.Id) && view.GetCategoryHidden(viewers.Id))
            r.Add(template.Fact("category", BuiltInParameter.VIS_GRAPHICS_ANNOTATION, "the Views (viewers) category is off in this view", viewers.Name));
        if (view.AreAnnotationCategoriesHidden)
            r.Add(template.Fact("category", BuiltInParameter.VIS_GRAPHICS_ANNOTATION, "all annotation categories are off", "all annotation categories"));

        // "Hide at scales coarser than" on the target view.
        var coarser = target.get_Parameter(BuiltInParameter.SECTION_COARSER_SCALE_PULLDOWN_METRIC)
                      ?? target.get_Parameter(BuiltInParameter.SECTION_COARSER_SCALE_PULLDOWN_IMPERIAL);
        if (coarser != null && coarser.StorageType == StorageType.Integer)
        {
            var limit = coarser.AsInteger();
            if (limit > 0 && view.Scale > limit)
                r.Add(new VisibilityFact { Check = "other", Hides = true, Holder = Holder.Other, Target = target.Name,
                    Detail = $"hidden at this scale: the view is 1:{view.Scale}, the marker of '{target.Name}' hides at scales coarser than 1:{limit} (set on that view)" });
        }

        if (target.ViewType == ViewType.Section || target.ViewType == ViewType.Elevation || target.ViewType == ViewType.Detail)
        {
            // A section shows only where its plane crosses the view; parallel views never show it.
            if (Math.Abs(target.ViewDirection.DotProduct(view.ViewDirection)) > 0.999)
                r.Add(new VisibilityFact { Check = "other", Hides = true, Holder = Holder.Geometry, Detail = "the view is parallel to this view, so no marker can show" });
        }
        return r;
    }

    private static double? Max(double? a, double? b) => a == null || b == null ? null : Math.Max(a.Value, b.Value);

    private static double? Elevation(Document doc, PlanViewRange range, PlanViewPlane plane)
    {
        // Unlimited and level-above/below references are not levels; skip the check then.
        return doc.GetElement(range.GetLevelId(plane)) is Level level
            ? level.ProjectElevation + range.GetOffset(plane)
            : (double?)null;
    }

    private static bool Outside(BoundingBoxXYZ box, Transform toLocal, XYZ min, XYZ max, bool checkDepth)
    {
        var pts = new List<XYZ>();
        foreach (var x in new[] { box.Min.X, box.Max.X })
            foreach (var y in new[] { box.Min.Y, box.Max.Y })
                foreach (var z in new[] { box.Min.Z, box.Max.Z })
                    pts.Add(toLocal.OfPoint(box.Transform.OfPoint(new XYZ(x, y, z))));
        return pts.Max(p => p.X) < min.X || pts.Min(p => p.X) > max.X
            || pts.Max(p => p.Y) < min.Y || pts.Min(p => p.Y) > max.Y
            || (checkDepth && (pts.Max(p => p.Z) < min.Z || pts.Min(p => p.Z) > max.Z));
    }
}
