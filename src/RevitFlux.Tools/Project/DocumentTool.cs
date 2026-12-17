using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Project;

/// <summary>
/// The open documents and the user's screen: state, save, active view, selection and zoom.
/// Save asks the user first; nothing here edits model elements.
/// </summary>
[ToolSafety(false, false)]
public class DocumentTool : ICortexTool
{
    public string Name => "document";
    public string Category => "Project";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Document state, save, activate a view, select or zoom to elements.";

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var (doc, docError) = ToolHelpers.RequireDocument(session);
        if (doc == null) return docError!;
        var uiApp = session.Store.Get<object>("uiApplication") as UIApplication;
        var uiDoc = uiApp?.ActiveUIDocument;
        var action = (input["action"]?.Value<string>() ?? "state").ToLowerInvariant();
        try
        {
            switch (action)
            {
                case "state":
                {
                    var state = State(doc, uiApp);
                    if (session.DocumentToken != null) state["revision"] = session.ModelRevision;
                    return CortexResult<object>.Ok(state);
                }
                case "save": return Save(doc, input, session);
            }
            if (uiDoc == null || !uiDoc.Document.Equals(doc))
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "The active document is not shown in Revit");
            return action switch
            {
                "activate_view" => ActivateView(doc, uiDoc, input),
                "select" => Select(doc, uiDoc, input),
                "show" => Show(doc, uiDoc, input),
                _ => CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'",
                    suggestion: "Use state, save, activate_view, select or show.")
            };
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"document {action} failed: {ex.Message}");
        }
    }

    private static JObject State(Document doc, UIApplication? uiApp)
    {
        var o = new JObject
        {
            ["title"] = doc.Title,
            ["path"] = doc.PathName,
            ["modified"] = doc.IsModified,
            ["workshared"] = doc.IsWorkshared,
            ["family"] = doc.IsFamilyDocument,
            ["activeView"] = doc.ActiveView == null ? null
                : new JObject { ["id"] = Spec.Id(doc.ActiveView.Id), ["name"] = doc.ActiveView.Name, ["type"] = doc.ActiveView.ViewType.ToString() }
        };
        if (uiApp != null)
        {
            var others = uiApp.Application.Documents.Cast<Document>()
                .Where(d => !d.Equals(doc) && !d.IsLinked)
                .Select(d => new JObject { ["title"] = d.Title, ["modified"] = d.IsModified, ["family"] = d.IsFamilyDocument })
                .ToList();
            if (others.Count > 0) o["otherOpen"] = new JArray(others);
        }
        return o;
    }

    private static CortexResult<object> Save(Document doc, JObject input, CortexSession session)
    {
        var saveAs = input["saveAsPath"]?.Value<string>();
        if (doc.IsLinked) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "A linked document cannot be saved");
        if (string.IsNullOrEmpty(doc.PathName) && string.IsNullOrEmpty(saveAs))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "The model was never saved: pass saveAsPath (.rvt)");

        string? target = null;
        if (!string.IsNullOrEmpty(saveAs))
        {
            if (!PathSafety.TryResolveSafe(saveAs, out var safe, out var pathError))
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, pathError,
                    suggestion: "Use a path under Documents, Desktop, Downloads, the user profile or temp.");
            var ext = doc.IsFamilyDocument ? ".rfa" : ".rvt";
            target = safe.EndsWith(ext, StringComparison.OrdinalIgnoreCase) ? safe : safe + ext;
            if (File.Exists(target))
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"{target} already exists; nothing was saved");
        }
        else if (!doc.IsModified)
        {
            return CortexResult<object>.Ok(new JObject { ["saved"] = false, ["reason"] = "no unsaved changes", ["path"] = doc.PathName });
        }

        var what = target == null ? $"save {doc.Title} (overwrites {Path.GetFileName(doc.PathName)})" : $"save {doc.Title} as {target}";
        if (!session.RequestConfirmation(what, 1, critical: true))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Save cancelled by the user");

        if (target == null) doc.Save();
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            doc.SaveAs(target, new SaveAsOptions { OverwriteExistingFile = false });
        }
        var result = new JObject { ["saved"] = true, ["path"] = doc.PathName };
        if (doc.IsWorkshared) result["note"] = "Saved locally; not synchronized with central.";
        return CortexResult<object>.Ok(result);
    }

    private static CortexResult<object> ActivateView(Document doc, UIDocument uiDoc, JObject input)
    {
        if (Spec.Get(doc, input["viewId"]) is not View view || view.IsTemplate)
            return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, "viewId is not a view");
        try
        {
            uiDoc.ActiveView = view;
            return CortexResult<object>.Ok(new JObject { ["activeView"] = view.Name });
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // Not allowed in this context: Revit switches after the call returns.
            uiDoc.RequestViewChange(view);
            return CortexResult<object>.Ok(new JObject { ["activeView"] = view.Name, ["note"] = "Revit switches after this call" });
        }
    }

    private static CortexResult<object> Select(Document doc, UIDocument uiDoc, JObject input)
    {
        var ids = Spec.Ids(input["elementIds"]).Select(ToolHelpers.ToElementId)
            .Where(id => doc.GetElement(id) != null).ToList();
        uiDoc.Selection.SetElementIds(ids);
        return CortexResult<object>.Ok(new JObject { ["selected"] = ids.Count });
    }

    /// <summary>Zooms the active view to the elements it shows. Never asks Revit to open
    /// another view: that can raise a modal dialog and block every later call.</summary>
    private static CortexResult<object> Show(Document doc, UIDocument uiDoc, JObject input)
    {
        var view = doc.ActiveView;
        var ids = Spec.Ids(input["elementIds"]).Select(ToolHelpers.ToElementId).ToList();
        if (ids.Count == 0) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "elementIds required");
        var inView = new HashSet<ElementId>(new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType().ToElementIds());
        var shown = ids.Where(inView.Contains).ToList();
        var notShown = ids.Where(id => !inView.Contains(id)).Select(Spec.Id).ToList();
        if (shown.Count > 0)
        {
            BoundingBoxXYZ? box = null;
            foreach (var id in shown)
            {
                var b = doc.GetElement(id)?.get_BoundingBox(view);
                if (b == null) continue;
                box = box == null ? new BoundingBoxXYZ { Min = b.Min, Max = b.Max }
                    : new BoundingBoxXYZ
                    {
                        Min = new XYZ(Math.Min(box.Min.X, b.Min.X), Math.Min(box.Min.Y, b.Min.Y), Math.Min(box.Min.Z, b.Min.Z)),
                        Max = new XYZ(Math.Max(box.Max.X, b.Max.X), Math.Max(box.Max.Y, b.Max.Y), Math.Max(box.Max.Z, b.Max.Z))
                    };
            }
            var uiView = uiDoc.GetOpenUIViews().FirstOrDefault(v => v.ViewId == view.Id);
            if (box != null && uiView != null)
            {
                var pad = Math.Max(box.Max.DistanceTo(box.Min) * 0.15, 1.0);
                var d = new XYZ(pad, pad, pad);
                uiView.ZoomAndCenterRectangle(box.Min - d, box.Max + d);
            }
            if (input["select"]?.Value<bool>() ?? true) uiDoc.Selection.SetElementIds(shown);
        }
        var result = new JObject { ["view"] = view.Name, ["shown"] = shown.Count };
        if (notShown.Count > 0) result["notInView"] = new JArray(notShown.Take(20));
        return CortexResult<object>.Ok(result);
    }
}
