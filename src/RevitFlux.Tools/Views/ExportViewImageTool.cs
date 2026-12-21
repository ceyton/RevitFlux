using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Security;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Views;

/// <summary>
/// Exports one view or sheet to a PNG or JPG file, optionally limited to a region of the
/// view. The region is set on the crop box inside a transaction group that is rolled back.
/// Several views at once get file names that stay the same from one export to the next.
/// </summary>
[ToolSafety(true, false)]
public class ExportViewImageTool : ICortexTool, ICommandTimeoutTool
{
    public string Name => "export_view_image";
    public string Category => "Views";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public int CommandTimeoutSeconds => 180;
    public string Description => "Export a view or sheet to a PNG/JPG image, optionally a region of it.";

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No active document in session");

        var many = Spec.Ids(input["viewIds"]);
        var viewIdValue = many.Count > 0 ? many[0] : input["viewId"]?.Value<long>() ?? 0;
        var view = viewIdValue > 0 ? doc.GetElement(ToolHelpers.ToElementId(viewIdValue)) as View : doc.ActiveView;
        if (view == null || view.IsTemplate || !view.CanBePrinted)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"View {viewIdValue} cannot be exported");

        var format = (input["format"]?.Value<string>() ?? "png").ToLowerInvariant();
        if (format is not ("png" or "jpg" or "jpeg"))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "format must be png or jpg");
        var pixels = Math.Max(200, Math.Min(8000, input["pixelSize"]?.Value<int>() ?? 1600));

        string folder;
        var requested = input["folder"]?.Value<string>();
        if (string.IsNullOrWhiteSpace(requested))
            // Revit's own temp folder is per session and removed when Revit closes.
            folder = WorkFolders.Images;
        else if (!PathSafety.TryResolveSafe(requested, out folder, out var pathError))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, pathError,
                suggestion: "Use a folder under Documents, Desktop, Downloads, the user profile or temp, or leave folder out.");
        Directory.CreateDirectory(folder);

        var right = Range(input["right"]);
        var up = Range(input["up"]);
        bool region = right != null || up != null;
        if (region && view is ViewSheet)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "A region needs a view with a crop box, not a sheet");

        var namePrefix = input["namePrefix"]?.Value<string>();
        if (many.Count > 0 || namePrefix != null)
        {
            if (region) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "right and up go with one viewId, without namePrefix");
            return ExportMany(doc, many.Count > 0 ? many.Distinct().ToList() : new List<long> { Spec.Id(view.Id) }, folder, namePrefix, pixels, format == "png");
        }

        var prefix = "rf_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
        var started = DateTime.Now.AddSeconds(-2);
        var options = Pictures.Options(view, Path.Combine(folder, prefix), pixels, format == "png");

        try
        {
            if (!region)
                doc.ExportImage(options);
            else
            {
                // The temporary crop is rolled back: the call report must not count it.
                using var pause = CallReport.Current?.Pause();
                using var group = new TransactionGroup(doc, "RevitFlux: Export View Region");
                group.Start();
                try
                {
                    using (var tx = new Transaction(doc, "RevitFlux: Temporary Crop"))
                    {
                        TransactionFailureHandling.SuppressWarnings(tx);
                        tx.Start();
                        // A scope box would keep its own crop; it is restored by the rollback.
                        ViewCropTool.ScopeBox(view)?.param.Set(ElementId.InvalidElementId);
                        doc.Regenerate();
                        var box = view.CropBox;
                        var min = box.Min;
                        var max = box.Max;
                        if (right != null) { min = new XYZ(right.Value.a / GeometryTools.Mm, min.Y, min.Z); max = new XYZ(right.Value.b / GeometryTools.Mm, max.Y, max.Z); }
                        if (up != null) { min = new XYZ(min.X, up.Value.a / GeometryTools.Mm, min.Z); max = new XYZ(max.X, up.Value.b / GeometryTools.Mm, max.Z); }
                        box.Min = min;
                        box.Max = max;
                        view.CropBox = box;
                        view.CropBoxActive = true;
                        view.CropBoxVisible = false;
                        // Annotations outside the region (north arrow, scale) would widen the image.
                        var annotationCrop = view.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE);
                        if (annotationCrop != null && !annotationCrop.IsReadOnly) annotationCrop.Set(1);
                        if (tx.Commit() != TransactionStatus.Committed)
                            return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, "Revit refused the temporary crop");
                    }
                    doc.ExportImage(options);
                }
                finally
                {
                    group.RollBack();
                }
            }
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"Image export failed: {ex.Message}");
        }

        // Revit appends the view type and name to the file name.
        var file = new DirectoryInfo(folder).GetFiles(prefix + "*")
            .Where(f => f.LastWriteTime >= started)
            .OrderByDescending(f => f.LastWriteTime).FirstOrDefault();
        if (file == null)
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, "Revit reported no error but wrote no image");
        return CortexResult<object>.Ok(new
        {
            file = file.FullName, sizeKb = file.Length / 1024, pixelSize = pixels,
            view = view.Name, region = region ? (bool?)true : null,
        });
    }

    /// <summary>After this the rest is left for a next call, so Revit is not held for minutes.</summary>
    private const int BudgetSeconds = 120;

    private static CortexResult<object> ExportMany(Document doc, List<long> ids, string folder, string? prefix, int pixels, bool png)
    {
        var clock = Stopwatch.StartNew();
        var taken = new HashSet<string>();
        var files = new List<object>();
        var failed = new List<object>();
        var remaining = new List<long>();
        foreach (var id in ids)
        {
            var view = doc.GetElement(ToolHelpers.ToElementId(id)) as View;
            if (view == null || view.IsTemplate || !view.CanBePrinted) { failed.Add(new { viewId = id, reason = "cannot be exported" }); continue; }
            // Named before the time check, so a name does not depend on how far a call came.
            var name = PictureNames.For(prefix, view is ViewSheet sheet ? sheet.SheetNumber : view.Name, id, taken);
            if (clock.Elapsed.TotalSeconds > BudgetSeconds) { remaining.Add(id); continue; }
            try
            {
                var file = Path.Combine(folder, name + (png ? ".png" : ".jpg"));
                Pictures.Export(doc, view, file, pixels, png);
                files.Add(new { viewId = id, file = Path.GetFileName(file), sizeKb = new FileInfo(file).Length / 1024 });
            }
            catch (Exception ex) { failed.Add(new { viewId = id, reason = ex.Message }); }
        }
        if (files.Count == 0)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "Nothing was exported",
                context: new Dictionary<string, object> { ["failed"] = failed });
        return ToolHelpers.OkLean(new
        {
            success = failed.Count > 0 ? false : (bool?)null,
            outcome = failed.Count > 0 ? "partial" : null,
            folder, pixelSize = pixels, files,
            failed = failed.Count > 0 ? failed : null,
            remaining = remaining.Count > 0 ? remaining : null,
            next = remaining.Count > 0 ? "Not finished: call again with viewIds = remaining" : null
        });
    }

    private static (double a, double b)? Range(JToken? token)
    {
        if (token is not JArray a || a.Count != 2) return null;
        double x = a[0].Value<double>(), y = a[1].Value<double>();
        return (Math.Min(x, y), Math.Max(x, y));
    }
}
