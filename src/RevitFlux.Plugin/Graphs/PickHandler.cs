using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace RevitFlux.Plugin.Graphs;

/// <summary>What the canvas asks Revit to pick.</summary>
public enum PickMode
{
    /// <summary>The user picks elements in the active view, then presses Finish (or Esc to cancel).</summary>
    Elements,
    /// <summary>What is selected in Revit now.</summary>
    Selection,
    /// <summary>One point on the active view's work plane.</summary>
    Point
}

/// <summary>What a pick gave: ids with a short summary, or a point in mm, or why it did not work.</summary>
public sealed class PickResult
{
    public List<long> Ids { get; } = new List<long>();
    public string Summary { get; set; } = "";
    public double[]? Point { get; set; }
    /// <summary>The identity key of the model the elements were picked in.</summary>
    public string? Model { get; set; }
    public string? Error { get; set; }
    public bool Cancelled { get; set; }

    public static PickResult Fail(string error) => new PickResult { Error = error };
}

/// <summary>
/// Picks elements or a point in Revit for the canvas (like Grasshopper's "set elements").
/// Runs on Revit's thread through an ExternalEvent; brings Revit to the front first.
/// </summary>
internal sealed class PickHandler : IExternalEventHandler
{
    private const double MmPerFoot = 304.8;
    private readonly object _lock = new object();
    private PickMode _mode;
    private Action<PickResult>? _done;

    public void Set(PickMode mode, Action<PickResult> done)
    {
        lock (_lock)
        {
            _mode = mode;
            _done = done;
        }
    }

    public string GetName() => "RevitFlux pick";

    public void Execute(UIApplication app)
    {
        PickMode mode;
        Action<PickResult>? done;
        lock (_lock)
        {
            mode = _mode;
            done = _done;
            _done = null;
        }
        if (done == null) return;
        PickResult result;
        try { result = Run(app, mode); }
        catch (Autodesk.Revit.Exceptions.OperationCanceledException) { result = new PickResult { Cancelled = true }; }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            result = PickResult.Fail(mode == PickMode.Point
                ? "Revit cannot pick a point in this view. Open a plan or a view with a work plane."
                : ex.Message);
        }
        catch (Exception ex) { result = PickResult.Fail(ex.Message); }
        done(result);
    }

    private static PickResult Run(UIApplication app, PickMode mode)
    {
        var uiDoc = app.ActiveUIDocument;
        if (uiDoc == null) return PickResult.Fail("No model is open in Revit.");
        var doc = uiDoc.Document;
        var result = new PickResult { Model = Threading.DocumentScope.IdentityOf(doc) };
        switch (mode)
        {
            case PickMode.Selection:
                foreach (var id in uiDoc.Selection.GetElementIds()) result.Ids.Add(Value(id));
                if (result.Ids.Count == 0) return PickResult.Fail("Nothing is selected in Revit. Select elements there first, or use Pick.");
                break;
            case PickMode.Elements:
            {
                Front(app);
                var picked = uiDoc.Selection.PickObjects(ObjectType.Element, "RevitFlux: pick elements, then click Finish (Esc cancels)");
                foreach (var r in picked)
                {
                    var v = Value(r.ElementId);
                    if (!result.Ids.Contains(v)) result.Ids.Add(v);
                }
                break;
            }
            case PickMode.Point:
            {
                Front(app);
                var p = uiDoc.Selection.PickPoint("RevitFlux: pick a point (Esc cancels)");
                result.Point = new[] { Math.Round(p.X * MmPerFoot, 1), Math.Round(p.Y * MmPerFoot, 1), Math.Round(p.Z * MmPerFoot, 1) };
                result.Summary = $"({result.Point[0]:0.#}, {result.Point[1]:0.#}, {result.Point[2]:0.#})";
                return result;
            }
        }
        result.Summary = Summarize(doc, result.Ids);
        return result;
    }

    /// <summary>"3 Walls, 1 Door": counts by category, most first.</summary>
    internal static string Summarize(Document doc, IEnumerable<long> ids)
    {
        var groups = ids.Select(id => doc.GetElement(ToId(id))?.Category?.Name ?? "Other")
            .GroupBy(n => n).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).ToList();
        var parts = groups.Take(3).Select(g => $"{g.Count()} {g.Key}").ToList();
        if (groups.Count > 3) parts.Add($"{groups.Skip(3).Sum(g => g.Count())} more");
        return string.Join(", ", parts);
    }

    private static void Front(UIApplication app)
    {
        try { SetForegroundWindow(app.MainWindowHandle); }
        catch (Exception) { }
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private static long Value(ElementId id) =>
#if REVIT2024_OR_GREATER
        id.Value;
#else
        id.IntegerValue;
#endif

    private static ElementId ToId(long id) =>
#if REVIT2024_OR_GREATER
        new ElementId(id);
#else
        new ElementId((int)id);
#endif
}
