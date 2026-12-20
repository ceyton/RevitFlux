using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitFlux.Core.Index;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Index;

/// <summary>
/// Reads one element at a time for the model index: what it is and what it refers to (type,
/// level, host, tagged and dimensioned elements, owner view, viewport view, template, a door's
/// rooms, an element's room, room boundaries, scheduled category, phases, design option).
/// Read only. Every property is read on its own so one failing property never hides the rest.
/// </summary>
public sealed class RevitIndexReader : IIndexReader
{
    private readonly Document _doc;
    private readonly Dictionary<int, string> _worksets = new Dictionary<int, string>();
    private SpatialElementBoundaryOptions? _boundary;

    public RevitIndexReader(Document doc) => _doc = doc;

    public IEnumerable<long> AllIds()
    {
        var instances = new FilteredElementCollector(_doc).WhereElementIsNotElementType().ToElementIds();
        var types = new FilteredElementCollector(_doc).WhereElementIsElementType().ToElementIds();
        return instances.Concat(types).Select(ToolHelpers.GetElementIdValue).ToList();
    }

    public IndexNode? Read(long id)
    {
        var e = _doc.GetElement(ToolHelpers.ToElementId(id));
        if (e == null || !Covered(e)) return null;
        var node = new IndexNode { Id = id, UniqueId = e.UniqueId, Kind = e.GetType().Name };
        Try(() =>
        {
            var cat = e.Category;
            if (cat == null) return;
            node.Category = e is ElementType ? cat.Name + " type" : cat.Name;
            node.CategoryId = ToolHelpers.GetElementIdValue(cat.Id);
        });
        Try(() => node.Name = e.Name);
        Try(() => node.Workset = Workset(e));

        void Edge(ElementId? to, Relation rel)
        {
            if (to == null || to == ElementId.InvalidElementId) return;
            node.Out.Add((ToolHelpers.GetElementIdValue(to), rel));
        }

        Try(() => Edge(e.GetTypeId(), Relation.OfType));
        Try(() => Edge(e.LevelId, Relation.OnLevel));
        Try(() => Edge(e.OwnerViewId, Relation.DrawnIn));
        Try(() => Edge(e.CreatedPhaseId, Relation.CreatedIn));
        Try(() => Edge(e.DemolishedPhaseId, Relation.DemolishedIn));
        Try(() => Edge(e.DesignOption?.Id, Relation.InOption));

        switch (e)
        {
            case FamilyInstance fi:
                Try(() => Edge(fi.Host?.Id, Relation.HostedBy));
                if (IsOpening(fi))
                {
                    Try(() => Edge(fi.FromRoom?.Id, Relation.OpensInto));
                    Try(() => Edge(fi.ToRoom?.Id, Relation.OpensInto));
                }
                else Try(() => Edge(fi.Room?.Id, Relation.InRoom));
                break;
            case IndependentTag tag:
                Try(() => { foreach (var t in tag.GetTaggedLocalElementIds()) Edge(t, Relation.Tags); });
                break;
            case Dimension dim:
                Try(() =>
                {
                    foreach (Reference r in dim.References) Edge(r.ElementId, Relation.Dimensions);
                });
                break;
            case SpatialElement room:
                Try(() =>
                {
                    _boundary ??= new SpatialElementBoundaryOptions();
                    var loops = room.GetBoundarySegments(_boundary);
                    if (loops == null) return;
                    foreach (var seg in loops.SelectMany(l => l)) Edge(seg.ElementId, Relation.BoundedBy);
                });
                break;
            case Viewport vp:
                Try(() => Edge(vp.ViewId, Relation.Shows));
                break;
            case ScheduleSheetInstance ssi:
                Try(() => Edge(ssi.ScheduleId, Relation.Shows));
                break;
            case ViewSchedule schedule:
                Try(() => Edge(schedule.ViewTemplateId, Relation.UsesTemplate));
                // A schedule template lists nothing: a change of an element never reaches it.
                if (!schedule.IsTemplate) Try(() => Edge(schedule.Definition.CategoryId, Relation.Schedules));
                break;
            case View view:
                Try(() => Edge(view.ViewTemplateId, Relation.UsesTemplate));
                Try(() => Edge(view.GenLevel?.Id, Relation.OnLevel));
                break;
        }
        return node;
    }

    /// <summary>Elements a person works with: anything with a category, and views, levels, phases, options.</summary>
    private static bool Covered(Element e)
    {
        try
        {
            if (e is View || e is Level || e is Phase || e is DesignOption) return true;
            return e.Category != null;
        }
        catch (Exception) { return false; }
    }

    private static bool IsOpening(FamilyInstance fi)
    {
        try
        {
            var cat = fi.Category?.Id;
            if (cat == null) return false;
            var v = ToolHelpers.GetElementIdValue(cat);
            return v == (long)BuiltInCategory.OST_Doors || v == (long)BuiltInCategory.OST_Windows;
        }
        catch (Exception) { return false; }
    }

    private string? Workset(Element e)
    {
        if (!_doc.IsWorkshared) return null;
        var id = e.WorksetId.IntegerValue;
        if (_worksets.TryGetValue(id, out var name)) return name;
        name = _doc.GetWorksetTable().GetWorkset(e.WorksetId)?.Name ?? "";
        _worksets[id] = name;
        return name;
    }

    private static void Try(Action read)
    {
        try { read(); }
        catch (Exception) { }
    }
}
