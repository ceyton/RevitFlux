using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Execution;
using RevitFlux.Core.Memory;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tasks;
using RevitFlux.Core.Workflows;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Annotations;

/// <summary>
/// tag_elements with exampleTagId: "tag the untagged doors in this view like this one". Reads the
/// view into the host-free <see cref="DoorTagPlanner"/>, returns the plan (2 retained, 4 proposed,
/// 1 unresolved...) bound to a digest, and applies only the doors approved against that digest,
/// in one undo step, verified before the group closes. An unchanged rerun proposes nothing.
/// </summary>
internal static class TagFromExample
{
    private const double Mm = 304.8;

    public static CortexResult<object> Execute(Document doc, JObject input, CortexSession session)
    {
        var exampleId = input["exampleTagId"]!.Value<long>();
        if (doc.GetElement(ToolHelpers.ToElementId(exampleId)) is not IndependentTag exampleTag)
            return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, $"{exampleId} is not a tag");
        var viewIdValue = input["viewId"]?.Value<long>() ?? 0;
        var view = viewIdValue > 0 ? doc.GetElement(ToolHelpers.ToElementId(viewIdValue)) as View : doc.ActiveView;
        if (view == null || view.IsTemplate || view is ViewSheet || view.ViewType == ViewType.Schedule)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "viewId must be a model view (plan, section, elevation)");

        var example = ReadExample(doc, exampleTag, out var exampleError);
        if (example == null) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, exampleError!);
        if (input["families"] is JArray families) example.Families = families.Select(f => f.ToString()).ToList();

        var snapshot = Read(doc, view, example);
        snapshot.View.DocumentToken = session.DocumentToken ?? "";
        var plan = DoorTagPlanner.Plan(snapshot.View, example, snapshot.Doors.Values.Select(d => d.door), snapshot.Occupied);

        // The preview and the apply of one plan are one task in the status panel.
        var report = CallReport.Current;
        var givenDigest = input["planDigest"]?.ToString();
        if (report != null) report.TaskKey = "door-tags:" + (string.IsNullOrEmpty(givenDigest) ? plan.Digest : givenDigest);

        var approve = input["approve"] as JArray;
        if (approve == null || (input["dryRun"]?.Value<bool?>() ?? true))
        {
            report?.NoteStep(TaskStage.Plan, StepState.Done, $"'{view.Name}': {plan.Summary()}");
            report?.NoteStep(TaskStage.Preview, StepState.Done, "nothing changed yet: approve the proposed tags to place them");
            return CortexResult<object>.Ok(Describe(plan, view, preview: true));
        }

        var approval = new DoorTagApproval(input["planDigest"]?.ToString() ?? "", approve.Select(t => t.Value<long>()));
        var items = DoorTagPlanner.Approved(plan, approval, out var approvalError);
        if (approvalError != null)
        {
            report?.NoteStep(TaskStage.Plan, StepState.Failed, approvalError);
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, approvalError,
                context: new Dictionary<string, object> { ["current"] = Describe(plan, view, preview: true) });
        }

        // Authority: Inspect refuses, a delegated policy for tag_elements in this view may run it,
        // otherwise the user reviews it now. Adding tags has no critical effect.
        var scope = session.CurrentScope();
        var decision = scope == null ? null : session.Authority.Decide(new ChangeRequest
        {
            Operation = "tag_elements", Scope = scope, Elements = items.Count,
            PlanId = "door-tags:" + snapshot.View.ViewId, PlanRevision = 1, PlanDigest = plan.Digest
        }, session.CurrentScope());
        if (decision?.Verdict == AuthorityVerdict.Refused)
        {
            report?.NoteStep(TaskStage.Authorize, StepState.Failed, decision.Reason);
            return CortexResult<object>.Fail(CortexErrorCode.PermissionDenied, decision.Reason);
        }
        if (decision?.Verdict == AuthorityVerdict.Allowed)
            CallReport.Current?.NoteApproval(decision.Reason);
        else if (!session.RequestConfirmation("tag doors like the example", items.Count,
                $"{items.Count} door tag(s) in '{view.Name}', type {example.TagFamily}: {example.TagType}."))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Cancelled: nothing changed.");

        var steps = items.Select((it, i) => new BatchStep(i, "tag_door", new JObject { ["doorId"] = it.DoorId })).ToList();
        var created = new Dictionary<long, long>();
        BatchOutcome outcome;
        using (var group = new TransactionGroup(doc, "RevitFlux: Tag doors like the example"))
        {
            if (group.Start() != TransactionStatus.Started)
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, "Revit did not start the change; nothing changed.");
            outcome = BatchRunner.Run(steps, atomic: true, new UndoGroup(group),
                step => Create(doc, view, example, snapshot, items[step.Index], created),
                postcondition: _ => DoorTagPlanner.Verify(plan, items, ReadBack(doc, view, created), snapshot.Occupied, snapshot.View.Scale));
        }
        var result = outcome.ToResult();
        // A delegated run that raised a new warning ends the delegation (the next one asks).
        var delegationEnded = decision?.Verdict == AuthorityVerdict.Allowed
            && session.Authority.NoteWarnings(decision.PolicyId, CallReport.Current?.NewWarnings ?? 0);
        if (!result.Success)
        {
            if (outcome.Postconditions.Count > 0)
                report?.NoteStep(TaskStage.Verify, StepState.Failed, string.Join("; ", outcome.Postconditions));
            else
                report?.NoteStep(TaskStage.Execute, StepState.Failed, result.Error?.Message ?? "failed");
            report?.NoteStep(TaskStage.Recover, outcome.RolledBack ? StepState.Done : StepState.Failed,
                outcome.RolledBack ? "rolled back: nothing was kept" : "Revit did not roll back: check the view");
            return result;
        }
        report?.NoteStep(TaskStage.Execute, StepState.Done, $"{created.Count} tag(s) placed in one undo step");
        report?.NoteStep(TaskStage.Verify, StepState.Done, "every new tag is where the plan put it, of the example's type");
        var body = Describe(plan, view, preview: false);
        if (RecordRun(doc, session, view, exampleTag, plan, created.Values) is { } memoryNote) body["memory"] = memoryNote;
        if (decision?.PolicyId != null) body["approvedBy"] = delegationEnded ? "delegation (now ended: new warnings)" : "delegation";
        body["created"] = new JArray(created.Values);
        body["verified"] = true;
        body["unresolved"] = new JArray(plan.Of(DoorTagStatus.Unresolved).Select(i => Item(i)));
        return CortexResult<object>.Ok(body);
    }

    /// <summary>
    /// Keeps the verified state for the next session: the doors (inputs) and their tags (outputs)
    /// with fingerprints, so "what changed since" can say which doors moved and which tags someone
    /// edited. Returns a note when it could not be kept (the tags are placed either way).
    /// </summary>
    private static string? RecordRun(Document doc, CortexSession session, View view, IndependentTag exampleTag, DoorTagPlan plan, IEnumerable<long> created)
    {
        try
        {
            var run = new VerifiedRun
            {
                Id = "door-tags-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"),
                Task = "door-tags",
                Summary = $"Door tags like the example in '{view.Name}': {plan.Summary()}",
                At = DateTime.Now,
                View = view.UniqueId,
                ViewName = view.Name,
                Rerun = $"tag_elements exampleTag {exampleTag.UniqueId} in view {view.UniqueId}"
            };
            foreach (var item in plan.Items.Where(i => !string.IsNullOrEmpty(i.UniqueId)))
                if (Fingerprint.Of(doc, item.UniqueId) is { } fp) run.Inputs[item.UniqueId] = fp;
            var tags = created.Concat(plan.Of(DoorTagStatus.Retained).SelectMany(i => i.ExistingTags)).Distinct();
            foreach (var id in tags)
                if (doc.GetElement(ToolHelpers.ToElementId(id)) is { } tag) run.Outputs[tag.UniqueId] = Fingerprint.Of(tag);
            var identity = ModelIdentity.Resolve(doc, session);
            RevitFlux.Core.Memory.ProjectMemory.Shared.RecordRun(identity.Key, doc.Title, run);
            return null;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "Not remembered for later sessions: " + ex.Message;
        }
    }

    private static TagExample? ReadExample(Document doc, IndependentTag tag, out string? error)
    {
        error = null;
        var owner = doc.GetElement(tag.OwnerViewId) as View;
        var doorId = tag.GetTaggedLocalElementIds().FirstOrDefault(id => id != ElementId.InvalidElementId);
        var door = doorId == null ? null : doc.GetElement(doorId);
        if (owner == null || door == null) { error = "The example tag must tag an element in this model"; return null; }
        var anchor = Anchor(door);
        if (anchor == null) { error = "The example's door has no location"; return null; }
        var scale = Math.Max(1, owner.Scale);
        var head = tag.TagHeadPosition - anchor;
        var box = tag.get_BoundingBox(owner);
        var size = box == null ? (10.0, 5.0)
            : (Math.Abs((box.Max - box.Min).DotProduct(owner.RightDirection)) * Mm / scale,
               Math.Abs((box.Max - box.Min).DotProduct(owner.UpDirection)) * Mm / scale);
        var type = doc.GetElement(tag.GetTypeId()) as FamilySymbol;
        return new TagExample
        {
            TagTypeId = ToolHelpers.GetElementIdValue(tag.GetTypeId()),
            TagFamily = type?.FamilyName ?? "",
            TagType = type?.Name ?? "",
            Category = door.Category?.Id == new ElementId(BuiltInCategory.OST_Doors) ? "Doors" : door.Category?.Name ?? "",
            OffsetX = head.DotProduct(owner.RightDirection) * Mm / scale,
            OffsetY = head.DotProduct(owner.UpDirection) * Mm / scale,
            Leader = tag.HasLeader,
            Width = Math.Max(1, size.Item1),
            Height = Math.Max(1, size.Item2),
            Scale = scale
        };
    }

    private sealed class Snapshot
    {
        public TagView View = new TagView();
        public readonly Dictionary<long, (DoorInView door, Element element, XYZ anchor)> Doors = new Dictionary<long, (DoorInView, Element, XYZ)>();
        public readonly List<Occupant> Occupied = new List<Occupant>();
    }

    private static Snapshot Read(Document doc, View view, TagExample example)
    {
        var s = new Snapshot();
        Rect2? crop = null;
        if (view.CropBoxActive)
        {
            var cb = view.CropBox;
            crop = Project(view, cb.Transform.OfPoint(cb.Min), cb.Transform.OfPoint(cb.Max));
        }
        s.View = new TagView
        {
            ViewId = ToolHelpers.GetElementIdValue(view.Id), ViewName = view.Name, ViewType = view.ViewType.ToString(),
            Scale = view.Scale, Crop = crop, TagTypeAvailable = doc.GetElement(ToolHelpers.ToElementId(example.TagTypeId)) is FamilySymbol
        };

        var tagsByDoor = new Dictionary<long, List<long>>();
        foreach (var tag in new FilteredElementCollector(doc, view.Id).OfClass(typeof(IndependentTag)).Cast<IndependentTag>())
        {
            foreach (var id in tag.GetTaggedLocalElementIds())
            {
                var key = ToolHelpers.GetElementIdValue(id);
                if (!tagsByDoor.TryGetValue(key, out var list)) tagsByDoor[key] = list = new List<long>();
                list.Add(ToolHelpers.GetElementIdValue(tag.Id));
            }
            Occupy(s, view, tag, "tag");
        }
        foreach (var e in new FilteredElementCollector(doc, view.Id).OfClass(typeof(TextNote))) Occupy(s, view, e, "text");
        foreach (var e in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension))) Occupy(s, view, e, "dimension");
        foreach (var e in new FilteredElementCollector(doc, view.Id).OfClass(typeof(SpatialElementTag))) Occupy(s, view, e, "tag");

        foreach (var e in new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_Doors).WhereElementIsNotElementType())
        {
            var anchor = Anchor(e);
            if (anchor == null) continue;
            var id = ToolHelpers.GetElementIdValue(e.Id);
            var door = new DoorInView
            {
                Id = id, UniqueId = e.UniqueId, Category = "Doors",
                Family = (e as FamilyInstance)?.Symbol?.FamilyName ?? "",
                X = Math.Round(anchor.DotProduct(view.RightDirection) * Mm, 3),
                Y = Math.Round(anchor.DotProduct(view.UpDirection) * Mm, 3),
                Visible = !e.IsHidden(view),
                TagIds = tagsByDoor.TryGetValue(id, out var t) ? t : new List<long>()
            };
            s.Doors[id] = (door, e, anchor);
        }
        return s;
    }

    private static void Occupy(Snapshot s, View view, Element e, string kind)
    {
        var box = e.get_BoundingBox(view);
        if (box == null) return;
        var r = Project(view, box.Min, box.Max);
        s.Occupied.Add(new Occupant(ToolHelpers.GetElementIdValue(e.Id), kind, r));
    }

    private static Rect2 Project(View view, XYZ a, XYZ b)
    {
        double X(XYZ p) => p.DotProduct(view.RightDirection) * Mm;
        double Y(XYZ p) => p.DotProduct(view.UpDirection) * Mm;
        return new Rect2(Math.Round(X(a), 3), Math.Round(Y(a), 3), Math.Round(X(b), 3), Math.Round(Y(b), 3));
    }

    private static XYZ? Anchor(Element e) => e.Location switch
    {
        LocationPoint lp => lp.Point,
        LocationCurve lc => lc.Curve.Evaluate(0.5, true),
        _ => null
    };

    private static CortexResult<object> Create(Document doc, View view, TagExample example, Snapshot s, DoorTagItem item, Dictionary<long, long> created)
    {
        if (!s.Doors.TryGetValue(item.DoorId, out var d)) return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, $"door {item.DoorId} is gone");
        var point = d.anchor + view.RightDirection * ((item.X!.Value - d.door.X) / Mm) + view.UpDirection * ((item.Y!.Value - d.door.Y) / Mm);
        using var tx = new Transaction(doc, "RevitFlux: Tag door");
        var failures = TransactionFailureHandling.SuppressWarnings(tx);
        if (tx.Start() != TransactionStatus.Started) return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, "Revit did not start the tag");
        var typeId = ToolHelpers.ToElementId(example.TagTypeId);
        if (doc.GetElement(typeId) is FamilySymbol { IsActive: false } inactive) { inactive.Activate(); doc.Regenerate(); }
        var tag = IndependentTag.Create(doc, typeId, view.Id, new Reference(d.element), example.Leader, TagOrientation.Horizontal, point);
        if (tx.Commit() != TransactionStatus.Committed)
            return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, $"Revit rolled the tag back: {TransactionFailureHandling.Describe(failures)}");
        created[item.DoorId] = ToolHelpers.GetElementIdValue(tag.Id);
        return CortexResult<object>.Ok(new JObject { ["tagId"] = created[item.DoorId] });
    }

    /// <summary>What the model actually holds for the created tags: requeried, not assumed.</summary>
    private static List<TagReadback> ReadBack(Document doc, View view, Dictionary<long, long> created)
    {
        var list = new List<TagReadback>();
        foreach (var tagId in created.Values)
        {
            if (doc.GetElement(ToolHelpers.ToElementId(tagId)) is not IndependentTag tag) continue;
            foreach (var door in tag.GetTaggedLocalElementIds())
                list.Add(new TagReadback
                {
                    TagId = tagId,
                    DoorId = ToolHelpers.GetElementIdValue(door),
                    TagTypeId = ToolHelpers.GetElementIdValue(tag.GetTypeId()),
                    ViewId = ToolHelpers.GetElementIdValue(tag.OwnerViewId),
                    Leader = tag.HasLeader,
                    X = tag.TagHeadPosition.DotProduct(view.RightDirection) * Mm,
                    Y = tag.TagHeadPosition.DotProduct(view.UpDirection) * Mm
                });
        }
        return list;
    }

    private static JObject Item(DoorTagItem i)
    {
        var o = new JObject { ["doorId"] = i.DoorId, ["reason"] = i.Reason };
        if (i.BlockedBy.Count > 0) o["blockedBy"] = new JArray(i.BlockedBy);
        return o;
    }

    private static JObject Describe(DoorTagPlan plan, View view, bool preview)
    {
        var o = new JObject
        {
            ["view"] = view.Name,
            ["summary"] = plan.Summary(),
            ["planDigest"] = plan.Digest,
            ["example"] = new JObject
            {
                ["tagType"] = $"{plan.Example.TagFamily}: {plan.Example.TagType}",
                ["offsetMm"] = new JArray(Math.Round(plan.Example.OffsetX, 1), Math.Round(plan.Example.OffsetY, 1)),
                ["leader"] = plan.Example.Leader,
                ["scale"] = plan.Example.Scale
            },
            ["retained"] = new JArray(plan.Of(DoorTagStatus.Retained).Select(i => i.DoorId)),
            ["proposed"] = new JArray(plan.Of(DoorTagStatus.Proposed).Select(i => new JObject
            {
                ["doorId"] = i.DoorId, ["at"] = new JArray(i.X, i.Y), ["reason"] = i.Reason
            })),
        };
        if (plan.Blockers.Count > 0) o["blockers"] = new JArray(plan.Blockers);
        var unresolved = plan.Of(DoorTagStatus.Unresolved).ToList();
        if (unresolved.Count > 0) o["unresolved"] = new JArray(unresolved.Select(Item));
        var skipped = plan.Of(DoorTagStatus.Skipped).ToList();
        if (skipped.Count > 0) o["skipped"] = new JArray(skipped.Select(Item));
        if (preview)
        {
            o["dryRun"] = true;
            if (!plan.NoChanges)
                o["next"] = "Show the user, then call again with dryRun false, planDigest and approve: [doorIds they accepted]";
            else o["next"] = "Nothing to do: every door is tagged or unresolved";
        }
        return o;
    }

    private sealed class UndoGroup : IUndoGroup
    {
        private readonly TransactionGroup _g;
        public UndoGroup(TransactionGroup g) => _g = g;
        public bool Commit() => _g.HasStarted() && !_g.HasEnded() && _g.Assimilate() == TransactionStatus.Committed;
        public bool RollBack() => _g.HasStarted() && !_g.HasEnded() && _g.RollBack() == TransactionStatus.RolledBack;
    }
}
