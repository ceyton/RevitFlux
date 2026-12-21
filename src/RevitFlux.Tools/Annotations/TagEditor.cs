using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Session;
using RevitFlux.Core.Packages;
using RevitFlux.Core.Workflows;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Annotations;

/// <summary>Reads, moves and measures tags in one view. Points are in view mm (see <see cref="ViewPlane"/>).</summary>
internal sealed class TagEditor
{
    private const double Close = 0.5; // mm in the model: what counts as "Revit took it"

    private readonly Document _doc;
    private readonly View _view;
    private readonly ViewPlane _plane;

    public TagEditor(Document doc, View view)
    {
        _doc = doc;
        _view = view;
        _plane = ViewPlane.Of(view);
    }

    /// <summary>Tags the editor can work on in the view: element tags and room, space and area tags.</summary>
    public List<Element> All() => new FilteredElementCollector(_doc, _view.Id).WhereElementIsNotElementType()
        .WherePasses(new LogicalOrFilter(new ElementClassFilter(typeof(IndependentTag)), new ElementClassFilter(typeof(SpatialElementTag))))
        .ToList();

    /// <summary>What the tag points at: its own id, or the link and the id in it.</summary>
    public static List<LinkElementId> Targets(Element tag)
    {
        try
        {
            switch (tag)
            {
                case IndependentTag t: return t.GetTaggedElementIds().ToList();
                case RoomTag r: return new List<LinkElementId> { r.TaggedRoomId };
                case AreaTag { Area: Area area }: return new List<LinkElementId> { new LinkElementId(area.Id) };
                case Autodesk.Revit.DB.Mechanical.SpaceTag { Space: Element space }: return new List<LinkElementId> { new LinkElementId(space.Id) };
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        return new List<LinkElementId>();
    }

    /// <summary>The printed text; null when Revit cannot give it.</summary>
    public static string? Text(Element tag)
    {
        try
        {
            return tag switch
            {
                IndependentTag t => t.TagText ?? "",
                SpatialElementTag s => s.TagText ?? "",
                _ => null
            };
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
    }

    /// <summary>One row per tag, with the same keys in every row. Positions in view mm.</summary>
    public Dictionary<string, object?> Describe(Element tag, Rect2? head)
    {
        var first = Targets(tag).FirstOrDefault();
        var linked = first != null && first.LinkInstanceId != ElementId.InvalidElementId;
        var leader = Leaders(tag).FirstOrDefault();
        return new Dictionary<string, object?>
        {
            ["id"] = Spec.Id(tag.Id),
            ["text"] = Text(tag),
            ["element"] = first == null ? (long?)null : Spec.Id(linked ? first.LinkedElementId : first.HostElementId),
            ["linkInstanceId"] = linked ? Spec.Id(first!.LinkInstanceId) : (long?)null,
            ["head"] = Head(tag) is XYZ h ? ViewPlane.Row(_plane.ToView(h)) : null,
            ["leader"] = HasLeader(tag),
            ["attached"] = tag is IndependentTag { HasLeader: true } i ? i.LeaderEndCondition == LeaderEndCondition.Attached : (bool?)null,
            ["elbow"] = leader.Elbow == null ? null : ViewPlane.Row(_plane.ToView(leader.Elbow)),
            ["end"] = leader.End == null ? null : ViewPlane.Row(_plane.ToView(leader.End)),
            ["box"] = head is Rect2 b ? ViewPlane.Row(b) : null
        };
    }

    private static XYZ? Head(Element tag)
    {
        try
        {
            return tag switch
            {
                IndependentTag t => t.TagHeadPosition,
                SpatialElementTag s => s.TagHeadPosition,
                _ => null
            };
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
    }

    private static bool HasLeader(Element tag) =>
        tag is IndependentTag { HasLeader: true } or SpatialElementTag { HasLeader: true };

    /// <summary>Elbow and end of every drawn leader; an attached leader has no end Revit can give.</summary>
    private static List<(XYZ? Elbow, XYZ? End)> Leaders(Element tag)
    {
        var result = new List<(XYZ?, XYZ?)>();
        if (!HasLeader(tag)) return result;
        XYZ? Try(Func<XYZ?> read)
        {
            try { return read(); }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
        }
        if (tag is SpatialElementTag s)
            result.Add((Try(() => s.HasElbow ? s.LeaderElbow : null), Try(() => s.LeaderEnd)));
        else if (tag is IndependentTag t)
            foreach (var reference in t.GetTaggedReferences())
                result.Add((Try(() => t.HasLeaderElbow(reference) ? t.GetLeaderElbow(reference) : null), Try(() => t.GetLeaderEnd(reference))));
        return result;
    }

    /// <summary>
    /// Changes one tag: leader, attached, orientation, end, head, elbow, straighten. Points are
    /// [right, up] view mm or [x, y, z] model mm. Throws with the reason when Revit refuses.
    /// Returns the names of the positions Revit did not keep.
    /// </summary>
    public List<string> Apply(Element tag, JObject edit)
    {
        var headNow = Head(tag) ?? throw new InvalidOperationException("not a tag this tool can edit");
        XYZ? Read(string key)
        {
            if (edit[key] == null || edit[key]!.Type == JTokenType.Null) return null;
            return _plane.Point(edit[key], headNow) ?? throw new InvalidOperationException($"{key} must be [right, up] or [x, y, z] in mm");
        }
        var head = Read("head");
        var end = Read("end");
        var elbow = Read("elbow");
        var straighten = edit["straighten"]?.Value<string>();
        var leader = edit["leader"]?.Value<bool?>();
        var attached = edit["attached"]?.Value<bool?>();
        var needsLeader = end != null || elbow != null || straighten != null || attached != null;
        if (leader == false && needsLeader)
            throw new InvalidOperationException("leader false does not go with end, elbow, attached or straighten");
        if (attached == true && (end != null || straighten != null))
            throw new InvalidOperationException("an attached leader has no end of its own: leave end and straighten out, or pass attached false");
        if (needsLeader) leader = true;

        var reference = tag is IndependentTag it ? Target(it, edit["target"]?.Value<long?>()) : null;
        if (leader != null) SetLeader(tag, leader.Value);
        if (edit["orientation"]?.Value<string>() is string o) SetOrientation(tag, o);

        if (tag is IndependentTag free && (attached != null || end != null || straighten != null))
        {
            var condition = attached == true ? LeaderEndCondition.Attached : LeaderEndCondition.Free;
            if (free.LeaderEndCondition != condition)
            {
                if (!free.CanLeaderEndConditionBeAssigned(condition))
                    throw new InvalidOperationException($"this tag cannot have a {condition.ToString().ToLowerInvariant()} leader end");
                free.LeaderEndCondition = condition;
                _doc.Regenerate();
            }
        }

        // The end first: it fixes what the leader points at before the head and elbow move.
        if (end != null) SetEnd(tag, reference, end);
        if (straighten != null)
        {
            var at = end ?? LeaderOf(tag, reference).End
                ?? throw new InvalidOperationException("straighten needs a leader end: pass end");
            var line = TagLayout.Straighten(straighten, _plane.ToView(head ?? headNow), _plane.ToView(at))
                ?? throw new InvalidOperationException($"straighten '{straighten}': use horizontal, vertical or elbow");
            head = _plane.ToModel(line.Head, headNow);
            elbow ??= _plane.ToModel(line.Elbow, headNow);
        }
        if (head != null) SetHead(tag, head);
        if (elbow != null) SetElbow(tag, reference, elbow);
        _doc.Regenerate();

        var kept = LeaderOf(tag, reference);
        var off = new List<string>();
        void Check(string name, XYZ? wanted, XYZ? got)
        {
            if (wanted != null && (got == null || (_plane.ToView(wanted) - _plane.ToView(got)).Length > Close)) off.Add(name);
        }
        Check("head", head, Head(tag));
        Check("end", end, kept.End);
        // Revit drops the elbow of a straight leader: that is what was asked for.
        if (kept.Elbow != null || straighten == null) Check("elbow", elbow, kept.Elbow);
        return off;
    }

    private static Reference Target(IndependentTag tag, long? target)
    {
        var all = tag.GetTaggedReferences();
        if (all.Count == 0) throw new InvalidOperationException("the tag has lost its element");
        if (target == null)
            return all.Count == 1 ? all[0] : throw new InvalidOperationException(
                $"the tag has {all.Count} leaders: name one with target = " + string.Join(" or ", all.Select(TargetId)));
        return all.FirstOrDefault(r => TargetId(r) == target)
            ?? throw new InvalidOperationException($"the tag does not point at {target}");
    }

    private static long TargetId(Reference r) =>
        Spec.Id(r.LinkedElementId != ElementId.InvalidElementId ? r.LinkedElementId : r.ElementId);

    private static (XYZ? Elbow, XYZ? End) LeaderOf(Element tag, Reference? reference)
    {
        var all = Leaders(tag);
        if (tag is not IndependentTag t || reference == null) return all.FirstOrDefault();
        var index = t.GetTaggedReferences().ToList().FindIndex(r => TargetId(r) == TargetId(reference));
        return all.ElementAtOrDefault(Math.Max(0, index));
    }

    private static void SetLeader(Element tag, bool on)
    {
        if (tag is IndependentTag t) { if (t.HasLeader != on) t.HasLeader = on; }
        else if (tag is SpatialElementTag s) { if (s.HasLeader != on) s.HasLeader = on; }
    }

    private static void SetHead(Element tag, XYZ point)
    {
        if (tag is IndependentTag t) t.TagHeadPosition = point;
        else ((SpatialElementTag)tag).TagHeadPosition = point;
    }

    private static void SetEnd(Element tag, Reference? reference, XYZ point)
    {
        if (tag is IndependentTag t) t.SetLeaderEnd(reference!, point);
        else ((SpatialElementTag)tag).LeaderEnd = point;
    }

    private static void SetElbow(Element tag, Reference? reference, XYZ point)
    {
        if (tag is IndependentTag t) t.SetLeaderElbow(reference!, point);
        else ((SpatialElementTag)tag).LeaderElbow = point;
    }

    private static void SetOrientation(Element tag, string orientation)
    {
        var vertical = orientation.Equals("vertical", StringComparison.OrdinalIgnoreCase);
        if (!vertical && !orientation.Equals("horizontal", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("orientation must be horizontal or vertical");
        if (tag is IndependentTag t) t.TagOrientation = vertical ? TagOrientation.Vertical : TagOrientation.Horizontal;
        else ((SpatialElementTag)tag).TagOrientation = vertical ? SpatialElementTagOrientation.Vertical : SpatialElementTagOrientation.Horizontal;
    }

    /// <summary>
    /// The shape of each tag. A tag's bounding box includes its leader, so the heads are measured
    /// with the leaders off, in a change that is rolled back. A head that cannot be measured has no box.
    /// </summary>
    public List<TagShape> Measure(IReadOnlyCollection<Element> tags)
    {
        var shapes = new Dictionary<ElementId, TagShape>();
        var heads = new Dictionary<ElementId, P2>();
        foreach (var tag in tags)
        {
            if (Head(tag) is not XYZ at) continue;
            var shape = new TagShape { Id = Spec.Id(tag.Id) };
            heads[tag.Id] = _plane.ToView(at);
            foreach (var (elbow, end) in Leaders(tag))
            {
                if (end == null) continue;
                var line = new List<P2> { heads[tag.Id] };
                if (elbow != null) line.Add(_plane.ToView(elbow));
                line.Add(_plane.ToView(end));
                shape.Leaders.Add(line);
            }
            shapes[tag.Id] = shape;
        }

        using var pause = CallReport.Current?.Pause();
        using var trial = new Transaction(_doc, "RevitFlux: Measure tags");
        TransactionFailureHandling.SuppressWarnings(trial);
        trial.Start();
        var measurable = tags.Where(t => shapes.ContainsKey(t.Id)).ToList();
        foreach (var tag in measurable.Where(HasLeader).ToList())
        {
            using var one = new SubTransaction(_doc);
            one.Start();
            try
            {
                SetLeader(tag, false);
                one.Commit();
            }
            catch (Exception)
            {
                one.RollBack();
                measurable.Remove(tag);
            }
        }
        _doc.Regenerate();
        foreach (var tag in measurable)
        {
            if (tag.get_BoundingBox(_view) is not BoundingBoxXYZ box || Head(tag) is not XYZ now) continue;
            // Turning the leader off can move the head; put the box back where the head was.
            var moved = _plane.ToView(now);
            double dx = heads[tag.Id].X - moved.X, dy = heads[tag.Id].Y - moved.Y;
            var b = _plane.Box(box);
            shapes[tag.Id].Head = new Rect2(b.MinX + dx, b.MinY + dy, b.MaxX + dx, b.MaxY + dy);
        }
        trial.RollBack();
        return shapes.Values.ToList();
    }

    /// <summary>
    /// The doors drawn in the view, in this model and in links. Revit 2023 cannot list what a view
    /// shows of a link: <paramref name="linksUnchecked"/> is then true when the view has links.
    /// </summary>
    public List<Occupant> Doors(out bool linksUnchecked)
    {
        linksUnchecked = false;
        var doors = new List<Occupant>();
        foreach (var door in new FilteredElementCollector(_doc, _view.Id).OfCategory(BuiltInCategory.OST_Doors).WhereElementIsNotElementType())
            if (door.get_BoundingBox(_view) is BoundingBoxXYZ box) doors.Add(new Occupant(Spec.Id(door.Id), "door", _plane.Box(box)));

        foreach (var link in new FilteredElementCollector(_doc, _view.Id).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>().ToList())
        {
#if REVIT2024_OR_GREATER
            if (link.GetLinkDocument() == null) continue;
            var place = link.GetTotalTransform();
            foreach (var door in new FilteredElementCollector(_doc, _view.Id, link.Id).OfCategory(BuiltInCategory.OST_Doors).WhereElementIsNotElementType())
                if (door.get_BoundingBox(null) is BoundingBoxXYZ box) doors.Add(new Occupant(Spec.Id(door.Id), "door", _plane.Box(box, place)));
#else
            linksUnchecked = true;
#endif
        }
        return doors;
    }
}
