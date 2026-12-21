using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Elements;

/// <summary>
/// Performs UI operations on elements: select, selectionbox, setcolor, settransparency,
/// hide, temphide, isolate, unhide, resetisolate, delete.
/// Input uses a "data" wrapper to match the fork's OperateElementEventHandler schema.
/// </summary>
[ToolSafety(false, true)]
public class OperateElementTool : ICortexTool
{
    public string Name => "operate_element";
    public string Category => "Elements";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Performs UI operations on elements: select, selectionbox, setcolor, settransparency, hide, temphide, isolate, unhide, resetisolate, delete. Input uses a \"data\" wrapper to match the fork's OperateElementEventHandler schema.";
    // Supported action names (lowercase canonical form)
    private static readonly HashSet<string> KnownActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "select", "selectionbox", "setcolor", "settransparency",
        "hide", "temphide", "isolate", "unhide", "resetisolate", "delete"
    };

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        // The fork wraps parameters in a "data" object — support both layouts
        var data = input["data"] as JObject ?? input;

        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                "No active document in session");

        // Parse action
        var action = data["action"]?.ToString();
        if (string.IsNullOrWhiteSpace(action))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                "action is required",
                suggestion: $"Supported actions: {string.Join(", ", KnownActions)}");

        if (!KnownActions.Contains(action!))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                $"Unsupported action: '{action}'",
                suggestion: $"Supported actions: {string.Join(", ", KnownActions)}");

        // Parse elementIds (not required for resetisolate)
        var elementIdsToken = data["elementIds"];
        long[] rawIds = Array.Empty<long>();
        if (elementIdsToken != null && elementIdsToken.Type != JTokenType.Null)
        {
            try { rawIds = elementIdsToken.ToObject<long[]>() ?? Array.Empty<long>(); }
            catch { return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "elementIds must be an array of numbers"); }
        }

        bool isResetIsolate = string.Equals(action, "resetisolate", StringComparison.OrdinalIgnoreCase);
        if (rawIds.Length == 0 && !isResetIsolate)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                "elementIds is required for this action (use an array of element ID numbers)");

        // Build ElementId collection
#if REVIT2024_OR_GREATER
        ICollection<ElementId> elementIds = rawIds.Select(id => new ElementId(id)).ToList();
#else
        ICollection<ElementId> elementIds = rawIds.Select(id => new ElementId((int)id)).ToList();
#endif

        // 'delete' is the dedicated delete tool: same dependency preview, same dryRun, same
        // confirmation of the whole cascade. A preview can never fall through to a write here.
        if (string.Equals(action, "delete", StringComparison.OrdinalIgnoreCase))
        {
            var deleteArgs = new JObject
            {
                ["elementIds"] = new JArray(rawIds),
                ["dryRun"] = (input["dryRun"] ?? data["dryRun"])?.Value<bool?>() ?? false
            };
            return new DeleteElementTool().Execute(deleteArgs, session);
        }

        // The view actions work in the given views; the others know only the active one.
        var views = Views(doc, data, action!, out var viewError);
        if (viewError != null) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, viewError);

        // UIDocument for UI operations
        var uiDoc = new UIDocument(doc);

        try
        {
            if (action!.ToLowerInvariant() is "hide" or "unhide")
                return SetHidden(doc, views, elementIds, action.ToLowerInvariant() == "hide");
            string resultMessage = ExecuteAction(doc, uiDoc, action!, elementIds, data, views);
            return CortexResult<object>.Ok(new
            {
                message     = resultMessage,
                action,
                elementCount = elementIds.Count
            });
        }
        catch (TransactionRolledBackException trbe)
        {
            return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                $"Revit rolled back the transaction: {trbe.Message}",
                suggestion: "Fix the reported model errors and retry.");
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown,
                $"Operation '{action}' failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Raised by the action helpers when a Commit() does not return
    /// TransactionStatus.Committed, so Execute can surface a structured
    /// TransactionFailed result instead of a generic Unknown error.
    /// </summary>
    private sealed class TransactionRolledBackException : Exception
    {
        public TransactionRolledBackException(string message) : base(message) { }
    }

    // ── Action dispatcher ──────────────────────────────────────────────────

    private static string ExecuteAction(
        Document doc, UIDocument uiDoc,
        string action, ICollection<ElementId> elementIds,
        JObject data, List<View> views)
    {
        switch (action.ToLowerInvariant())
        {
            case "select":
                // No transaction needed — selection is a UI state
                uiDoc.Selection.SetElementIds(elementIds);
                return $"Selected {uiDoc.Selection.GetElementIds().Count} element(s)";

            case "selectionbox":
                return DoSelectionBox(doc, uiDoc, elementIds);

            case "setcolor":
                var colorToken = data["colorValue"];
                int[] colorValue = ParseColorArray(colorToken);
                using (var tx = new Transaction(doc, "RevitFlux: Set Element Color"))
                {
                    var txFailures = TransactionFailureHandling.SuppressWarnings(tx);
                    tx.Start();
                    foreach (var view in views) SetElementsColor(doc, view, elementIds, colorValue);
                    if (tx.Commit() != TransactionStatus.Committed)
                        throw new TransactionRolledBackException(TransactionFailureHandling.Describe(txFailures));
                }
                uiDoc.ShowElements(elementIds);
                return $"Set color on {elementIds.Count} element(s)";

            case "settransparency":
                var transparencyToken = data["transparencyValue"];
                int transparency = Math.Max(0, Math.Min(100, transparencyToken?.Value<int>() ?? 50));
                using (var tx = new Transaction(doc, "RevitFlux: Set Element Transparency"))
                {
                    var txFailures = TransactionFailureHandling.SuppressWarnings(tx);
                    tx.Start();
                    var overrideSettings = new OverrideGraphicSettings();
                    overrideSettings.SetSurfaceTransparency(transparency);
                    foreach (var view in views)
                        foreach (var id in elementIds)
                            view.SetElementOverrides(id, overrideSettings);
                    if (tx.Commit() != TransactionStatus.Committed)
                        throw new TransactionRolledBackException(TransactionFailureHandling.Describe(txFailures));
                }
                return $"Set transparency to {transparency}% on {elementIds.Count} element(s)";

            case "temphide":
                using (var tx = new Transaction(doc, "RevitFlux: Temp Hide Elements"))
                {
                    var txFailures = TransactionFailureHandling.SuppressWarnings(tx);
                    tx.Start();
                    foreach (var view in views) view.HideElementsTemporary(elementIds);
                    if (tx.Commit() != TransactionStatus.Committed)
                        throw new TransactionRolledBackException(TransactionFailureHandling.Describe(txFailures));
                }
                return $"Temporarily hidden {elementIds.Count} element(s)";

            case "isolate":
                using (var tx = new Transaction(doc, "RevitFlux: Isolate Elements"))
                {
                    var txFailures = TransactionFailureHandling.SuppressWarnings(tx);
                    tx.Start();
                    foreach (var view in views) view.IsolateElementsTemporary(elementIds);
                    if (tx.Commit() != TransactionStatus.Committed)
                        throw new TransactionRolledBackException(TransactionFailureHandling.Describe(txFailures));
                }
                return $"Isolated {elementIds.Count} element(s)";

            case "resetisolate":
                using (var tx = new Transaction(doc, "RevitFlux: Reset Isolation"))
                {
                    var txFailures = TransactionFailureHandling.SuppressWarnings(tx);
                    tx.Start();
                    foreach (var view in views) view.DisableTemporaryViewMode(TemporaryViewMode.TemporaryHideIsolate);
                    if (tx.Commit() != TransactionStatus.Committed)
                        throw new TransactionRolledBackException(TransactionFailureHandling.Describe(txFailures));
                }
                return $"Isolation reset in {views.Count} view(s)";

            default:
                throw new InvalidOperationException($"Unhandled action: {action}");
        }
    }

    // ── Views, hide and unhide ─────────────────────────────────────────────

    private static List<View> Views(Document doc, JObject data, string action, out string? error)
    {
        error = null;
        var ids = Spec.Ids(data["viewIds"]);
        if (ids.Count == 0 && data["viewId"]?.Value<long?>() is long one && one > 0) ids.Add(one);
        if (ids.Count == 0) return new List<View> { doc.ActiveView };
        if (action.ToLowerInvariant() is "select" or "selectionbox")
            error = $"{action} works in the active view only: leave viewIds out";
        var views = ids.Distinct().Select(id => doc.GetElement(ToolHelpers.ToElementId(id)) as View).ToList();
        var wrong = ids.Distinct().Where((id, i) => views[i] == null || views[i]!.IsTemplate).ToList();
        if (wrong.Count > 0) error = $"not a view: {string.Join(", ", wrong)}";
        return views.OfType<View>().ToList();
    }

    /// <summary>
    /// Revit refuses a whole list when one element in it cannot be hidden, so each element is checked
    /// first and the ones left out are named with the reason.
    /// </summary>
    private static CortexResult<object> SetHidden(Document doc, List<View> views, ICollection<ElementId> ids, bool hide)
    {
        var rows = new List<object>();
        var refused = new List<object>();
        var changed = 0;
        using var tx = new Transaction(doc, hide ? "RevitFlux: Hide Elements" : "RevitFlux: Unhide Elements");
        var failures = TransactionFailureHandling.SuppressWarnings(tx);
        tx.Start();
        foreach (var view in views)
        {
            var take = new List<ElementId>();
            var already = 0;
            var before = refused.Count;
            foreach (var id in ids.Distinct())
            {
                var e = doc.GetElement(id);
                string? reason = e == null ? "not found"
                    : e.IsHidden(view) == hide ? null
                    : hide && !e.CanBeHidden(view) ? "cannot be hidden in this view"
                    : "";
                if (reason == "") take.Add(id);
                else if (reason == null) already++;
                else refused.Add(new { viewId = Spec.Id(view.Id), id = Spec.Id(id), reason });
            }
            if (take.Count > 0)
            {
                if (hide) view.HideElements(take);
                else view.UnhideElements(take);
            }
            changed += take.Count;
            rows.Add(new { viewId = Spec.Id(view.Id), view = view.Name, changed = take.Count, already, refused = refused.Count - before });
        }
        if (changed == 0)
        {
            tx.RollBack();
            if (refused.Count > 0)
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, hide ? "Nothing could be hidden" : "Nothing could be shown",
                    context: new Dictionary<string, object> { ["refused"] = Spec.Capped("elements", refused, 50) });
        }
        else if (tx.Commit() != TransactionStatus.Committed)
            throw new TransactionRolledBackException(TransactionFailureHandling.Describe(failures));
        return ToolHelpers.OkLean(new
        {
            success = refused.Count > 0 ? false : (bool?)null,
            outcome = refused.Count > 0 ? "partial" : null,
            action = hide ? "hide" : "unhide",
            views = rows,
            refused = refused.Count > 0 ? Spec.Capped("elements", refused, 50) : null
        });
    }

    // ── SelectionBox ───────────────────────────────────────────────────────

    private static string DoSelectionBox(Document doc, UIDocument uiDoc, ICollection<ElementId> elementIds)
    {
        // Find or switch to a 3D view
        View3D? targetView;
        if (doc.ActiveView is View3D v3d)
        {
            targetView = v3d;
        }
        else
        {
            targetView = new FilteredElementCollector(doc)
                .OfClass(typeof(View3D))
                .Cast<View3D>()
                .FirstOrDefault(v => !v.IsTemplate && !v.IsLocked &&
                    (v.Name.Contains("{3D}") || v.Name.Contains("Default 3D")));

            if (targetView == null)
                throw new InvalidOperationException(
                    "Cannot find a suitable 3D view for creating section box. " +
                    "Open a 3D view first.");

            uiDoc.ActiveView = targetView;
        }

        // Calculate aggregate bounding box of all elements
        BoundingBoxXYZ? boundingBox = null;
        foreach (var id in elementIds)
        {
            var elem = doc.GetElement(id);
            var bb = elem?.get_BoundingBox(null);
            if (bb == null) continue;

            if (boundingBox == null)
            {
                boundingBox = new BoundingBoxXYZ
                {
                    Min = new XYZ(bb.Min.X, bb.Min.Y, bb.Min.Z),
                    Max = new XYZ(bb.Max.X, bb.Max.Y, bb.Max.Z)
                };
            }
            else
            {
                boundingBox.Min = new XYZ(
                    Math.Min(boundingBox.Min.X, bb.Min.X),
                    Math.Min(boundingBox.Min.Y, bb.Min.Y),
                    Math.Min(boundingBox.Min.Z, bb.Min.Z));
                boundingBox.Max = new XYZ(
                    Math.Max(boundingBox.Max.X, bb.Max.X),
                    Math.Max(boundingBox.Max.Y, bb.Max.Y),
                    Math.Max(boundingBox.Max.Z, bb.Max.Z));
            }
        }

        if (boundingBox == null)
            throw new InvalidOperationException(
                "Cannot create bounding box — no valid geometry found for the specified elements");

        // Expand by 1 foot offset
        const double offset = 1.0;
        boundingBox.Min = new XYZ(boundingBox.Min.X - offset, boundingBox.Min.Y - offset, boundingBox.Min.Z - offset);
        boundingBox.Max = new XYZ(boundingBox.Max.X + offset, boundingBox.Max.Y + offset, boundingBox.Max.Z + offset);

        using (var tx = new Transaction(doc, "RevitFlux: Create Section Box"))
        {
            var txFailures = TransactionFailureHandling.SuppressWarnings(tx);
            tx.Start();
            targetView.IsSectionBoxActive = true;
            targetView.SetSectionBox(boundingBox);
            if (tx.Commit() != TransactionStatus.Committed)
                throw new TransactionRolledBackException(TransactionFailureHandling.Describe(txFailures));
        }

        uiDoc.ShowElements(elementIds);
        return $"Section box created for {elementIds.Count} element(s) in view '{targetView.Name}'";
    }

    // ── SetColor ───────────────────────────────────────────────────────────

    private static void SetElementsColor(Document doc, View view, ICollection<ElementId> elementIds, int[] colorValue)
    {
        int r = Math.Max(0, Math.Min(255, colorValue[0]));
        int g = Math.Max(0, Math.Min(255, colorValue[1]));
        int b = Math.Max(0, Math.Min(255, colorValue[2]));

        var color = new Color((byte)r, (byte)g, (byte)b);

        var overrideSettings = new OverrideGraphicSettings();
        overrideSettings.SetProjectionLineColor(color);
        overrideSettings.SetCutLineColor(color);
        overrideSettings.SetSurfaceForegroundPatternColor(color);
        overrideSettings.SetSurfaceBackgroundPatternColor(color);

        // Find a solid fill pattern and apply it so the color is visible on surfaces
        var solidPattern = new FilteredElementCollector(doc)
            .OfClass(typeof(FillPatternElement))
            .Cast<FillPatternElement>()
            .FirstOrDefault(p => p.GetFillPattern().IsSolidFill);

        if (solidPattern != null)
        {
            overrideSettings.SetSurfaceForegroundPatternId(solidPattern.Id);
            overrideSettings.SetSurfaceForegroundPatternVisible(true);
        }

        foreach (var id in elementIds)
            view.SetElementOverrides(id, overrideSettings);
    }

    // ── Helpers ────────────────────────────────────────────────────────────

    private static int[] ParseColorArray(JToken? token)
    {
        if (token == null || token.Type == JTokenType.Null)
            return new[] { 255, 0, 0 }; // Default red

        try
        {
            var arr = token.ToObject<int[]>();
            if (arr != null && arr.Length >= 3)
                return arr;
        }
        catch { /* fall through to default */ }

        return new[] { 255, 0, 0 };
    }
}
