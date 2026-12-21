using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Core.Workflows;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Annotations;

/// <summary>
/// Positions of the tags in a view (get) and moving them (set): head, leader end, elbow, straight
/// leaders, with a report of the tags that cover each other or a door.
/// </summary>
[ToolSafety(false, false)]
public class EditTagsTool : ICortexTool
{
    public string Name => "edit_tags";
    public string Category => "Annotations";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Read or move existing tags: head, leader end, elbow, straighten; reports overlaps.";

    private const int MaxRows = 200;
    private const int MaxOverlaps = 60;

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No active document in session");

        var viewIdValue = input["viewId"]?.Value<long>() ?? 0;
        var view = viewIdValue > 0 ? doc.GetElement(ToolHelpers.ToElementId(viewIdValue)) as View : doc.ActiveView;
        if (view == null || view.IsTemplate || view is ViewSheet || view.ViewType == ViewType.Schedule)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "viewId must be a model view (plan, section, elevation)");

        var action = (input["action"]?.Value<string>() ?? "get").ToLowerInvariant();
        if (action != "get" && action != "set")
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'", suggestion: "Use get or set.");
        try
        {
            var editor = new TagEditor(doc, view);
            return action == "get" ? Get(editor, view, Spec.Ids(input["tagIds"])) : Set(doc, view, editor, input["edits"] as JArray);
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"edit_tags failed: {ex.Message}");
        }
    }

    private static CortexResult<object> Get(TagEditor editor, View view, List<long> ids)
    {
        var all = editor.All();
        var asked = ids.Count == 0 ? all : all.Where(t => ids.Contains(Spec.Id(t.Id))).ToList();
        var shapes = editor.Measure(all);
        var reply = new JObject { ["viewId"] = Spec.Id(view.Id) };
        reply.Merge(Spec.Capped("tags", asked.Select(t => editor.Describe(t, Box(shapes, t))).ToList(), MaxRows));
        var missing = ids.Where(id => asked.All(t => Spec.Id(t.Id) != id)).ToList();
        if (missing.Count > 0) reply["notInView"] = new JArray(missing);
        AddOverlaps(reply, editor, shapes, ids.Count == 0 ? null : ids);
        return CortexResult<object>.Ok(reply);
    }

    private static CortexResult<object> Set(Document doc, View view, TagEditor editor, JArray? edits)
    {
        if (edits == null || edits.Count == 0 || edits.Any(e => e is not JObject || e["id"] == null))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "set needs edits",
                suggestion: "edits:[{id, head:[right,up], end:[right,up], straighten:\"horizontal\"}]");

        var failed = new List<object>();
        var notKept = new Dictionary<long, List<string>>();
        var changed = new List<Element>();
        using (var tx = new Transaction(doc, "RevitFlux: Edit tags"))
        {
            var failures = TransactionFailureHandling.SuppressWarnings(tx);
            tx.Start();
            foreach (var edit in edits.Cast<JObject>())
            {
                var id = edit["id"]!.Value<long>();
                var tag = doc.GetElement(ToolHelpers.ToElementId(id));
                if (tag is not (IndependentTag or SpatialElementTag)) { failed.Add(new { id, reason = "not a tag" }); continue; }
                if (tag.OwnerViewId != view.Id)
                {
                    failed.Add(new { id, reason = $"is in view {Spec.Id(tag.OwnerViewId)}: pass that viewId" });
                    continue;
                }
                // One tag, one step: a refused edit leaves that tag as it was.
                using var one = new SubTransaction(doc);
                one.Start();
                try
                {
                    var off = editor.Apply(tag, edit);
                    one.Commit();
                    if (changed.All(t => t.Id != tag.Id)) changed.Add(tag);
                    if (off.Count > 0) notKept[id] = off;
                }
                catch (Exception ex)
                {
                    one.RollBack();
                    failed.Add(new { id, reason = ex.Message });
                }
            }
            if (changed.Count == 0)
            {
                tx.RollBack();
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No tag was changed",
                    context: new Dictionary<string, object> { ["failed"] = failed });
            }
            if (tx.Commit() != TransactionStatus.Committed)
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                    $"Revit rolled back the tags: {TransactionFailureHandling.Describe(failures)}");
        }

        var shapes = editor.Measure(editor.All());
        var reply = new JObject
        {
            ["viewId"] = Spec.Id(view.Id),
            ["changed"] = changed.Count,
            ["tags"] = JArray.FromObject(changed.Select(t => editor.Describe(t, Box(shapes, t))))
        };
        if (failed.Count > 0)
        {
            reply["success"] = false;
            reply["outcome"] = "partial";
            reply["failed"] = JArray.FromObject(failed);
        }
        if (notKept.Count > 0)
            reply["movedByRevit"] = new JArray(notKept.Select(k => new JObject { ["id"] = k.Key, ["positions"] = new JArray(k.Value) }));
        AddOverlaps(reply, editor, shapes, changed.Select(t => Spec.Id(t.Id)).ToList());
        return CortexResult<object>.Ok(reply);
    }

    private static Rect2? Box(List<TagShape> shapes, Element tag) =>
        shapes.FirstOrDefault(s => s.Id == Spec.Id(tag.Id))?.Head;

    private static void AddOverlaps(JObject reply, TagEditor editor, List<TagShape> shapes, ICollection<long>? only)
    {
        var overlaps = TagLayout.Overlaps(shapes, editor.Doors(out var linksUnchecked), only);
        reply["overlaps"] = Spec.Capped("pairs",
            overlaps.Select(o => new { tag = o.Tag, other = o.Other, kind = o.Kind }).ToList(), MaxOverlaps);
        var unmeasured = shapes.Where(s => s.Head == null && (only == null || only.Contains(s.Id))).Select(s => s.Id).ToList();
        if (unmeasured.Count > 0) reply["headNotMeasured"] = new JArray(unmeasured);
        if (linksUnchecked) reply["note"] = "Doors in linked models are not checked in Revit 2023.";
    }
}
