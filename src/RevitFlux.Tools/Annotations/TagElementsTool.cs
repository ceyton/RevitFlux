using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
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
    public string Description => "Tag elements in a view: tag type, offset, leader, orientation; skips elements already tagged. With exampleTagId: plan doors like the example, then apply an approved plan.";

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
        if (ids.Count == 0)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "elementIds required");
        if (ids.Count > MaxElements)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"At most {MaxElements} elements per call");

        var viewIdValue = input["viewId"]?.Value<long>() ?? 0;
        var view = viewIdValue > 0 ? doc.GetElement(ToolHelpers.ToElementId(viewIdValue)) as View : doc.ActiveView;
        if (view == null || view.IsTemplate || view is ViewSheet || view.ViewType == ViewType.Schedule)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "viewId must be a model view (plan, section, elevation, 3D locked)");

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

        var alreadyTagged = new HashSet<ElementId>();
        if (skipTagged)
            foreach (var tag in new FilteredElementCollector(doc, view.Id).OfClass(typeof(IndependentTag)).Cast<IndependentTag>())
                foreach (var id in tag.GetTaggedLocalElementIds()) alreadyTagged.Add(id);

        var tagIds = new List<long>();
        var failed = new List<object>();
        int failedCount = 0, skipped = 0;
        void Fail(long id, string reason)
        {
            failedCount++;
            if (failed.Count < MaxListed) failed.Add(new { id, reason });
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
                var element = doc.GetElement(ToolHelpers.ToElementId(raw));
                if (element == null) { Fail(raw, "not found"); continue; }
                if (alreadyTagged.Contains(element.Id)) { skipped++; continue; }
                if (element is SpatialElement)
                {
                    Fail(raw, "rooms, spaces and areas need tag_rooms");
                    continue;
                }
                var point = Anchor(element, view);
                if (point == null) { Fail(raw, "no location in this view"); continue; }
                try
                {
                    var reference = new Reference(element);
                    var tag = tagTypeId != ElementId.InvalidElementId
                        ? IndependentTag.Create(doc, tagTypeId, view.Id, reference, leader, orientation, point + offset)
                        : IndependentTag.Create(doc, view.Id, reference, leader, TagMode.TM_ADDBY_CATEGORY, orientation, point + offset);
                    tagIds.Add(ToolHelpers.GetElementIdValue(tag.Id));
                }
                catch (Exception ex)
                {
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

        return CortexResult<object>.Ok(new
        {
            // Some elements failed: the tags made are kept, but this is not a full success.
            success = failedCount > 0 ? false : (bool?)null,
            outcome = failedCount > 0 ? (tagIds.Count > 0 ? "partial" : "failed") : null,
            tagged = tagIds.Count,
            tagIds,
            alreadyTagged = skipped > 0 ? skipped : (int?)null,
            failedCount = failedCount > 0 ? failedCount : (int?)null,
            failed = failed.Count > 0 ? failed : null,
            failedListed = failedCount > failed.Count ? failed.Count : (int?)null,
        });
    }

    private static XYZ? Anchor(Element element, View view)
    {
        switch (element.Location)
        {
            case LocationPoint lp: return lp.Point;
            case LocationCurve lc: return lc.Curve.Evaluate(0.5, true);
        }
        var box = element.get_BoundingBox(view) ?? element.get_BoundingBox(null);
        return box == null ? null : (box.Min + box.Max) / 2;
    }
}
