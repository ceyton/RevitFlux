using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitFlux.Plugin.Threading;

namespace RevitFlux.Plugin.UI;

/// <summary>Auto mode as the status panel shows it.</summary>
public readonly struct AutoApproveState
{
    public AutoApproveState(bool on, int approved, DateTime sinceUtc)
    {
        On = on;
        Approved = approved;
        SinceUtc = sinceUtc;
    }

    public bool On { get; }
    public int Approved { get; }
    public DateTime SinceUtc { get; }
}

/// <summary>
/// Selects (and optionally zooms to) the elements a call added or changed, from the status
/// panel. Runs on Revit's thread through an ExternalEvent; reports back in one short line.
/// </summary>
internal sealed class SelectElementsHandler : IExternalEventHandler
{
    private readonly object _lock = new object();
    private IReadOnlyList<long> _ids = Array.Empty<long>();
    private bool _zoom;
    private string? _document;
    private Action<string>? _done;

    public void Set(IReadOnlyList<long> ids, bool zoom, string? document, Action<string> done)
    {
        lock (_lock)
        {
            _ids = ids;
            _zoom = zoom;
            _document = document;
            _done = done;
        }
    }

    public string GetName() => "RevitFlux select";

    public void Execute(UIApplication app)
    {
        IReadOnlyList<long> ids;
        bool zoom;
        string? document;
        Action<string>? done;
        lock (_lock)
        {
            ids = _ids;
            zoom = _zoom;
            document = _document;
            done = _done;
            _done = null;
        }
        if (done == null) return;
        try { done(Run(app, ids, zoom, document)); }
        catch (Exception ex) { done($"Could not select: {ex.Message}"); }
    }

    private static string Run(UIApplication app, IReadOnlyList<long> ids, bool zoom, string? document)
    {
        var uiDoc = app.ActiveUIDocument;
        if (uiDoc == null) return "No model is open.";
        var doc = uiDoc.Document;
        if (document != null && RevitThreadDispatcher.DocumentKey(doc) != document)
            return "These elements belong to another model.";

        var existing = ids.Select(ToId).Where(id => doc.GetElement(id) != null).ToList();
        var gone = ids.Count - existing.Count;
        if (existing.Count == 0) return "These elements no longer exist.";
        var tail = gone > 0 ? $" ({gone} no longer exist)" : "";
        if (!zoom)
        {
            uiDoc.Selection.SetElementIds(existing);
            return $"Selected {existing.Count}{tail}.";
        }

        // Zoom the active view only: asking Revit to open another view can raise a modal dialog.
        var view = doc.ActiveView;
        var inView = new HashSet<ElementId>(new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType().ToElementIds());
        var shown = existing.Where(inView.Contains).ToList();
        if (shown.Count == 0) return $"None of them show in {view.Name}. Open a view that shows them.";
        XYZ? min = null, max = null;
        foreach (var id in shown)
        {
            var b = doc.GetElement(id)?.get_BoundingBox(view);
            if (b == null) continue;
            min = min == null ? b.Min : new XYZ(Math.Min(min.X, b.Min.X), Math.Min(min.Y, b.Min.Y), Math.Min(min.Z, b.Min.Z));
            max = max == null ? b.Max : new XYZ(Math.Max(max.X, b.Max.X), Math.Max(max.Y, b.Max.Y), Math.Max(max.Z, b.Max.Z));
        }
        var uiView = uiDoc.GetOpenUIViews().FirstOrDefault(v => v.ViewId == view.Id);
        if (min != null && max != null && uiView != null)
        {
            var pad = Math.Max(max.DistanceTo(min) * 0.15, 1.0);
            uiView.ZoomAndCenterRectangle(min - new XYZ(pad, pad, pad), max + new XYZ(pad, pad, pad));
        }
        uiDoc.Selection.SetElementIds(shown);
        var notInView = existing.Count - shown.Count;
        return $"Zoomed to {shown.Count} in {view.Name}" + (notInView > 0 ? $"; {notInView} not in this view" : "") + tail + ".";
    }

    private static ElementId ToId(long id) =>
#if REVIT2024_OR_GREATER
        new ElementId(id);
#else
        new ElementId((int)id);
#endif
}
