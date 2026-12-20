using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Annotations;

/// <summary>
/// Tags any taggable elements in a view with a given or the default tag type of their category.
/// </summary>
[ToolSafety(false, false)]
public class TagElementsTool : ICortexTool
{
    public string Name => "tag_elements";
    public string Category => "Annotations";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Tag elements in a view, also in a link (linkInstanceId): tag type, offset, leader, orientation, placements; skips elements already tagged. With exampleTagId: plan doors like the example, then apply an approved plan.";

    private const int MaxElements = 1000;
    private const int MaxListed = 20;

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No active document in session");

        // Tag like an approved example: plan, review, apply only what was approved, verify.
        if (input["exampleTagId"] != null)
        {
            try { return TagFromExample.Execute(doc, input, session); }
            catch (Exception ex) { return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"tag_elements from example failed: {ex.Message}"); }
        }

        var ids = input["elementIds"]?.ToObject<List<long>>() ?? new List<long>();
        // Where each tag goes, by element id: the same keys as edit_tags.
        var places = new Dictionary<long, JObject>();
        foreach (var place in (input["placements"] as JArray ?? new JArray()).OfType<JObject>())
        {
            if (place["id"] == null)
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "Each placement needs the id of the element it tags");
            places[place["id"]!.Value<long>()] = place;
        }
        ids = ids.Concat(places.Keys).Distinct().ToList();
        if (ids.Count == 0)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "elementIds required");
        if (ids.Count > MaxElements)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"At most {MaxElements} elements per call");

        var viewIdValue = input["viewId"]?.Value<long>() ?? 0;
        var view = viewIdValue > 0 ? doc.GetElement(ToolHelpers.ToElementId(viewIdValue)) as View : doc.ActiveView;
        if (view == null || view.IsTemplate || view is ViewSheet || view.ViewType == ViewType.Schedule)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "viewId must be a model view (plan, section, elevation, 3D locked)");

        RevitLinkInstance? link = null;
        Document source = doc;
        var linkIdValue = input["linkInstanceId"]?.Value<long>() ?? 0;
        if (linkIdValue > 0)
        {
            link = doc.GetElement(ToolHelpers.ToElementId(linkIdValue)) as RevitLinkInstance;
            if (link?.GetLinkDocument() is not Document linked)
                return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound,
                    $"{linkIdValue} is not a loaded Revit link in this model",
                    suggestion: "get_linked_file_instances lists the link instances.");
            source = linked;
        }
        var toHost = link?.GetTotalTransform() ?? Transform.Identity;

        ElementId tagTypeId = ElementId.InvalidElementId;
        var tagTypeValue = input["tagTypeId"]?.Value<long>() ?? 0;
        if (tagTypeValue > 0)
        {
            var symbol = doc.GetElement(ToolHelpers.ToElementId(tagTypeValue)) as FamilySymbol;
            if (symbol == null)
                return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, $"No tag type with id {tagTypeValue}");
            tagTypeId = symbol.Id;
        }

        var offset = input["offset"] is JArray o && o.Count >= 2
            ? view.RightDirection * (o[0].Value<double>() / GeometryTools.Mm) + view.UpDirection * (o[1].Value<double>() / GeometryTools.Mm)
            : XYZ.Zero;
        var leader = input["leader"]?.Value<bool>() ?? false;
        var orientation = (input["orientation"]?.Value<string>() ?? "horizontal").Equals("vertical", StringComparison.OrdinalIgnoreCase)
            ? TagOrientation.Vertical : TagOrientation.Horizontal;
        var skipTagged = input["skipTagged"]?.Value<bool>() ?? true;

        // Ids repeat between models, so an element is its link (or none) and its id.
        var editor = new TagEditor(doc, view);
        var alreadyTagged = new HashSet<long>();
        if (skipTagged)
            foreach (var target in editor.All().SelectMany(TagEditor.Targets))
            {
                if (link == null && target.HostElementId != ElementId.InvalidElementId) alreadyTagged.Add(Spec.Id(target.HostElementId));
                if (link != null && target.LinkInstanceId == link.Id) alreadyTagged.Add(Spec.Id(target.LinkedElementId));
            }

        var tagIds = new List<long>();
        var moved = new List<object>();
        var failed = new List<object>();
        int failedCount = 0, skipped = 0;
        void Fail(long id, string reason)
        {
            failedCount++;
            if (failed.Count < MaxListed) failed.Add(new { id, reason });
        }

        void Place(Element tag, long id)
        {
            if (!places.TryGetValue(id, out var place)) return;
            doc.Regenerate();
            var off = editor.Apply(tag, place);
            if (off.Count > 0) moved.Add(new { id, positions = off });
        }

        try
        {
            using var tx = new Transaction(doc, "RevitFlux: Tag Elements");
            var failures = TransactionFailureHandling.SuppressWarnings(tx);
            tx.Start();
            if (tagTypeId != ElementId.InvalidElementId && doc.GetElement(tagTypeId) is FamilySymbol { IsActive: false } inactive)
            {
                inactive.Activate();
                doc.Regenerate();
            }

            foreach (var raw in ids)
            {
                var element = source.GetElement(ToolHelpers.ToElementId(raw));
                if (element == null) { Fail(raw, "not found"); continue; }
                if (alreadyTagged.Contains(raw)) { skipped++; continue; }
                if (element is SpatialElement && (link == null || element is not Room))
                {
                    Fail(raw, link == null ? "rooms, spaces and areas need tag_rooms" : "only rooms can be tagged through a link, no spaces or areas");
                    continue;
                }
                var point = Anchor(element, link == null ? view : null);
                if (point == null) { Fail(raw, "no location in this view"); continue; }
                point = toHost.OfPoint(point);
                // One tag, one step: a refused placement leaves no tag behind.
                using var one = new SubTransaction(doc);
                one.Start();
                try
                {
                    if (element is Room)
                    {
                        var at = point + offset;
                        var roomTag = doc.Create.NewRoomTag(new LinkElementId(link!.Id, element.Id), new UV(at.X, at.Y), view.Id)
                            ?? throw new InvalidOperationException("Revit made no room tag in this view");
                        if (tagTypeId != ElementId.InvalidElementId) roomTag.ChangeTypeId(tagTypeId);
                        if (leader) roomTag.HasLeader = true;
                        Place(roomTag, raw);
                        one.Commit();
                        tagIds.Add(ToolHelpers.GetElementIdValue(roomTag.Id));
                        continue;
                    }
                    var reference = link == null ? new Reference(element) : new Reference(element).CreateLinkReference(link);
                    var tag = tagTypeId != ElementId.InvalidElementId
                        ? IndependentTag.Create(doc, tagTypeId, view.Id, reference, leader, orientation, point + offset)
                        : IndependentTag.Create(doc, view.Id, reference, leader, TagMode.TM_ADDBY_CATEGORY, orientation, point + offset);
                    Place(tag, raw);
                    one.Commit();
                    tagIds.Add(ToolHelpers.GetElementIdValue(tag.Id));
                }
                catch (Exception ex)
                {
                    one.RollBack();
                    Fail(raw, ex.Message.Contains("tag") || tagTypeId != ElementId.InvalidElementId
                        ? ex.Message
                        : $"{ex.Message} (is a tag family for {element.Category?.Name} loaded?)");
                }
            }

            if (tx.Commit() != TransactionStatus.Committed)
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                    $"Revit rolled back the tags: {TransactionFailureHandling.Describe(failures)}");
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"tag_elements failed: {ex.Message}");
        }

        // A tag can be made and still print nothing, above all material tags on linked elements.
        var blank = tagIds.Where(id => string.IsNullOrWhiteSpace(TagEditor.Text(doc.GetElement(ToolHelpers.ToElementId(id))) ?? "?")).ToList();

        return ToolHelpers.OkLean(new
        {
            // Some elements failed: the tags made are kept, but this is not a full success.
            success = failedCount > 0 ? false : (bool?)null,
            outcome = failedCount > 0 ? (tagIds.Count > 0 ? "partial" : "failed") : null,
            tagged = tagIds.Count,
            tagIds,
            blank = blank.Count > 0 ? blank : null,
            blankNote = blank.Count > 0 ? "These tags print nothing: the value they show is empty on the element, or (material tags) cannot be read through a link." : null,
            movedByRevit = moved.Count > 0 ? moved : null,
            alreadyTagged = skipped > 0 ? skipped : (int?)null,
            failedCount = failedCount > 0 ? failedCount : (int?)null,
            failed = failed.Count > 0 ? failed : null,
            failedListed = failedCount > failed.Count ? failed.Count : (int?)null,
        });
    }

    private static XYZ? Anchor(Element element, View? view)
    {
        switch (element.Location)
        {
            case LocationPoint lp: return lp.Point;
            case LocationCurve { Curve: { IsBound: true } curve }: return curve.Evaluate(0.5, true);
        }
        var box = (view == null ? null : element.get_BoundingBox(view)) ?? element.get_BoundingBox(null);
        return box == null ? null : (box.Min + box.Max) / 2;
    }
}
