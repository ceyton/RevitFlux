using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Core.Visibility;

/// <summary>Who holds the setting that hides an element: what a fix would have to change.</summary>
[JsonConverter(typeof(StringEnumConverter), true)]
public enum Holder
{
    /// <summary>The element itself (hidden in view, its own phase or option).</summary>
    Element,
    /// <summary>This view's own setting.</summary>
    View,
    /// <summary>A view template this view uses for that setting.</summary>
    Template,
    /// <summary>A worksharing setting (workset closed for this user).</summary>
    Workset,
    /// <summary>Another element (the door's host wall, a link instance).</summary>
    Other,
    /// <summary>Geometry: where the element is against crop, range or section box.</summary>
    Geometry
}

[JsonConverter(typeof(StringEnumConverter), true)]
public enum Certainty
{
    /// <summary>Revit says so (a stored setting).</summary>
    Known,
    /// <summary>Computed from bounding boxes: right in most cases, not always.</summary>
    Likely,
    /// <summary>Cannot be checked through the API (covered by other elements, too small).</summary>
    Uncertain
}

/// <summary>One check of the trace and what it found.</summary>
public sealed class VisibilityFact
{
    /// <summary>element | temporary | category | filter | workset | phase | option | host | link | crop | sectionBox | viewRange | discipline | detailLevel | other.</summary>
    public string Check { get; set; } = "";
    public bool Hides { get; set; }
    public string Detail { get; set; } = "";
    public Holder Holder { get; set; } = Holder.View;
    public Certainty Certainty { get; set; } = Certainty.Known;
    /// <summary>The template's name when <see cref="Holder"/> is Template.</summary>
    public string? Template { get; set; }
    /// <summary>How many views use that template (the reach of a template change).</summary>
    public int TemplateUsers { get; set; }
    /// <summary>The name of the thing to change (filter, category, workset, host id...).</summary>
    public string? Target { get; set; }
}

/// <summary>A correction and its reach.</summary>
public sealed class VisibilityFix
{
    /// <summary>unhide_element | reset_temporary | category_on | filter_off | workset_visible | crop_off | template_detach_setting | other.</summary>
    public string Action { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary>element | view | template | model.</summary>
    public string Reach { get; set; } = "";
    /// <summary>Views changed by it (1 for this view).</summary>
    public int Views { get; set; }
    /// <summary>The tool can make this change itself (after a preview).</summary>
    public bool Automatic { get; set; }
    public string? Target { get; set; }
    public string? Warning { get; set; }
}

/// <summary>
/// Turns the facts of one element in one view into what is known, what is uncertain and the
/// narrowest correction: change the element before the view, the view before a filter, and a
/// shared template only when nothing narrower can work, and then say how many views it reaches.
/// </summary>
public static class VisibilityTrace
{
    public static VisibilityFix? Narrowest(IReadOnlyList<VisibilityFact> facts, out List<VisibilityFix> alternatives)
    {
        alternatives = new List<VisibilityFix>();
        var hiding = facts.Where(f => f.Hides).ToList();
        if (hiding.Count == 0) return null;
        var fixes = hiding.Select(FixFor).ToList();
        // Every hiding cause needs its own fix; the first to show is the one with the smallest reach.
        var ordered = fixes.OrderBy(f => Rank(f.Reach)).ThenBy(f => f.Views).ThenBy(f => f.Action, StringComparer.Ordinal).ToList();
        alternatives = ordered.Skip(1).ToList();
        return ordered[0];
    }

    private static int Rank(string reach) => reach switch { "element" => 0, "view" => 1, "template" => 2, _ => 3 };

    public static VisibilityFix FixFor(VisibilityFact f)
    {
        var viaTemplate = f.Holder == Holder.Template;
        VisibilityFix Template(string action, string what) => new()
        {
            Action = action, Reach = "template", Views = Math.Max(1, f.TemplateUsers), Target = f.Target,
            Text = f.TemplateUsers > 1
                ? $"{what} is set by template '{f.Template}', used by {f.TemplateUsers} views: change it there only if every one of them should change; otherwise stop this view's template from controlling it (View Template > uncheck that setting) and change it in this view"
                : $"{what} is set by template '{f.Template}' (used by this view only): change it in the template",
            Warning = f.TemplateUsers > 1 ? $"changes {f.TemplateUsers} views" : null
        };
        switch (f.Check)
        {
            case "element":
                return new VisibilityFix { Action = "unhide_element", Reach = "element", Views = 1, Automatic = true, Text = "unhide the element in this view" };
            case "temporary":
                return new VisibilityFix { Action = "reset_temporary", Reach = "view", Views = 1, Automatic = true, Text = "reset temporary hide/isolate in this view" };
            case "category":
                return viaTemplate ? Template("template_detach_setting", $"category '{f.Target}'")
                    : new VisibilityFix { Action = "category_on", Reach = "view", Views = 1, Automatic = true, Target = f.Target, Text = $"turn category '{f.Target}' on in this view" };
            case "filter":
                return viaTemplate ? Template("template_detach_setting", $"filter '{f.Target}'")
                    : new VisibilityFix { Action = "filter_off", Reach = "view", Views = 1, Automatic = true, Target = f.Target, Text = $"make filter '{f.Target}' visible in this view (its other overrides stay)" };
            case "workset":
                return f.Holder == Holder.Workset
                    ? new VisibilityFix { Action = "other", Reach = "model", Views = 0, Target = f.Target, Text = $"open workset '{f.Target}' (Manage Worksets): a worksharing choice, made by hand" }
                    : viaTemplate ? Template("template_detach_setting", $"workset '{f.Target}' visibility")
                    : new VisibilityFix { Action = "workset_visible", Reach = "view", Views = 1, Automatic = true, Target = f.Target, Text = $"show workset '{f.Target}' in this view" };
            case "crop":
                return new VisibilityFix { Action = "other", Reach = "view", Views = 1, Text = "widen the crop region (view_crop) or turn cropping off in this view" };
            case "sectionBox":
                return new VisibilityFix { Action = "other", Reach = "view", Views = 1, Text = "extend the section box" };
            case "viewRange":
                return viaTemplate ? Template("template_detach_setting", "the view range")
                    : new VisibilityFix { Action = "other", Reach = "view", Views = 1, Text = "adjust this view's view range (" + f.Detail + ")" };
            case "phase":
                return viaTemplate ? Template("template_detach_setting", "the phase filter")
                    : new VisibilityFix { Action = "other", Reach = f.Holder == Holder.Element ? "element" : "view", Views = 1, Text = f.Holder == Holder.Element ? "check the element's phase created/demolished" : "change this view's phase or phase filter" };
            case "option":
                return new VisibilityFix { Action = "other", Reach = "view", Views = 1, Text = "show that design option in this view (Visibility/Graphics > Design Options)" };
            case "host":
                return new VisibilityFix { Action = "other", Reach = "element", Views = 1, Target = f.Target, Text = $"the host is hidden ({f.Detail}): fix the host first, the door follows it" };
            case "link":
                return new VisibilityFix { Action = "other", Reach = "view", Views = 1, Target = f.Target, Text = $"the link {f.Detail}: reload it or show it in this view" };
            default:
                return new VisibilityFix { Action = "other", Reach = viaTemplate ? "template" : "view", Views = viaTemplate ? Math.Max(1, f.TemplateUsers) : 1, Text = f.Detail };
        }
    }

    /// <summary>The reply for one element: what hides it, what was checked, what cannot be known, and the fix.</summary>
    public static JObject Describe(IReadOnlyList<VisibilityFact> facts, bool inView)
    {
        var o = new JObject { ["inView"] = inView };
        var hides = facts.Where(f => f.Hides).ToList();
        if (hides.Count > 0)
            o["causes"] = new JArray(hides.Select(f =>
            {
                var c = new JObject { ["check"] = f.Check, ["finding"] = f.Detail, ["certainty"] = f.Certainty.ToString().ToLowerInvariant(), ["heldBy"] = f.Holder.ToString().ToLowerInvariant() };
                if (f.Template != null) c["template"] = f.Template + (f.TemplateUsers > 0 ? $" ({f.TemplateUsers} views)" : "");
                return c;
            }));
        o["checked"] = string.Join(", ", facts.Where(f => !f.Hides && f.Certainty != Certainty.Uncertain).Select(f => f.Check).Distinct());
        var uncertain = facts.Where(f => f.Certainty == Certainty.Uncertain).Select(f => f.Detail).ToList();
        if (!inView && hides.Count == 0) uncertain.Add("no setting hides it: it may be covered by other elements, beyond the far clip, or too small at this scale");
        if (uncertain.Count > 0) o["uncertain"] = new JArray(uncertain.Distinct());
        var fix = Narrowest(facts, out var alternatives);
        if (fix != null)
        {
            o["fix"] = Fix(fix);
            if (alternatives.Count > 0) o["otherCauses"] = new JArray(alternatives.Select(Fix));
        }
        return o;
    }

    private static JObject Fix(VisibilityFix f)
    {
        var o = new JObject { ["do"] = f.Text, ["reach"] = f.Reach };
        if (f.Automatic) o["action"] = f.Action;
        if (f.Warning != null) o["warning"] = f.Warning;
        return o;
    }
}
