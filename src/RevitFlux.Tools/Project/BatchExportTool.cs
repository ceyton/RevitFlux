using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;

namespace RevitFlux.Tools.Project;

/// <summary>
/// Exports multiple views/sheets to DWG, DXF, DGN, or image formats.
/// PDF export requires Revit 2023+ PDF export API.
/// </summary>
[ToolSafety(true, false)]
public class BatchExportTool : ICortexTool, ICommandTimeoutTool
{
    // DWG export of several sheets can take minutes. Pass waitSeconds to get a job id instead.
    public int CommandTimeoutSeconds => 900;
    public string Name => "batch_export";
    public string Category => "Project";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Exports views/sheets to DWG, DXF, DGN, PDF, PNG, DWF, FBX or NWC, or the model to gbXML, under Documents, Desktop, Downloads, the user profile or temp.";
    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No active document in session");

        var format = input["format"]?.Value<string>() ?? "DWG";
        var sheetIds = input["sheetIds"]?.ToObject<List<long>>() ?? new List<long>();
        var viewIds = input["viewIds"]?.ToObject<List<long>>() ?? new List<long>();
        var outputDir = input["outputDirectory"]?.Value<string>();

        if (sheetIds.Count == 0 && viewIds.Count == 0 && !format.Equals("GBXML", StringComparison.OrdinalIgnoreCase))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "sheetIds or viewIds required");

        if (string.IsNullOrEmpty(outputDir))
        {
            outputDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "RevitExport");
        }

        // H25-wave: this tool creates directories and writes export files — restrict the
        // target to user-owned directories; reject traversal/UNC/system paths.
        if (!Utilities.PathSafety.TryResolveSafe(outputDir, out var safeOutputDir, out var pathError))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                pathError,
                suggestion: "Use a folder under Documents, Desktop, Downloads, the user profile or temp, e.g. Documents\\Exports.");
        outputDir = safeOutputDir;

        if (!Directory.Exists(outputDir))
            Directory.CreateDirectory(outputDir);

        try
        {
            // Collect all view/sheet IDs
            var allIds = new List<ElementId>();
            foreach (var sid in sheetIds)
            {
#if REVIT2024_OR_GREATER
                allIds.Add(new ElementId(sid));
#else
                allIds.Add(new ElementId((int)sid));
#endif
            }
            foreach (var vid in viewIds)
            {
#if REVIT2024_OR_GREATER
                allIds.Add(new ElementId(vid));
#else
                allIds.Add(new ElementId((int)vid));
#endif
            }

            var results = new List<object>();

            switch (format.ToUpperInvariant())
            {
                case "DWG":
                {
                    // One file per sheet: exporting every viewport as an xref is what made
                    // six sheets take minutes.
                    var options = new DWGExportOptions { MergedViews = true };
                    foreach (var id in allIds)
                    {
                        var view = doc.GetElement(id) as View;
                        if (view == null) continue;
                        var viewSet = new List<ElementId> { id };
                        var name = SanitizeFileName(view.Name);
                        try
                        {
                            doc.Export(outputDir, name, viewSet, options);
                            results.Add(new { name = view.Name, file = $"{name}.dwg", success = true });
                        }
                        catch (Exception ex)
                        {
                            results.Add(new { name = view.Name, success = false, reason = ex.Message });
                        }
                    }
                    break;
                }
                case "DXF":
                {
                    var options = new DXFExportOptions();
                    foreach (var id in allIds)
                    {
                        var view = doc.GetElement(id) as View;
                        if (view == null) continue;
                        var viewSet = new List<ElementId> { id };
                        var name = SanitizeFileName(view.Name);
                        try
                        {
                            doc.Export(outputDir, name, viewSet, options);
                            results.Add(new { name = view.Name, file = $"{name}.dxf", success = true });
                        }
                        catch (Exception ex)
                        {
                            results.Add(new { name = view.Name, success = false, reason = ex.Message });
                        }
                    }
                    break;
                }
                case "DGN":
                {
                    var options = new DGNExportOptions();
                    foreach (var id in allIds)
                    {
                        var view = doc.GetElement(id) as View;
                        if (view == null) continue;
                        var viewSet = new List<ElementId> { id };
                        var name = SanitizeFileName(view.Name);
                        try
                        {
                            doc.Export(outputDir, name, viewSet, options);
                            results.Add(new { name = view.Name, file = $"{name}.dgn", success = true });
                        }
                        catch (Exception ex)
                        {
                            results.Add(new { name = view.Name, success = false, reason = ex.Message });
                        }
                    }
                    break;
                }
                case "IMAGE":
                {
                    foreach (var id in allIds)
                    {
                        var view = doc.GetElement(id) as View;
                        if (view == null) continue;
                        var name = SanitizeFileName(view.Name);
                        try
                        {
                            var imgOptions = new ImageExportOptions
                            {
                                FilePath = Path.Combine(outputDir, $"{name}.png"),
                                ExportRange = ExportRange.SetOfViews,
                                ZoomType = ZoomFitType.FitToPage,
                                ImageResolution = ImageResolution.DPI_300,
                                HLRandWFViewsFileType = ImageFileType.PNG
                            };
                            imgOptions.SetViewsAndSheets(new List<ElementId> { id });
                            doc.ExportImage(imgOptions);
                            results.Add(new { name = view.Name, file = $"{name}.png", success = true });
                        }
                        catch (Exception ex)
                        {
                            results.Add(new { name = view.Name, success = false, reason = ex.Message });
                        }
                    }
                    break;
                }
                case "PDF":
                {
                    foreach (var id in allIds)
                    {
                        var view = doc.GetElement(id) as View;
                        if (view == null) continue;
                        var name = SanitizeFileName(view.Name);
                        try
                        {
                            var pdfOptions = new PDFExportOptions
                            {
                                FileName = name,
                                Combine = false
                            };
                            doc.Export(outputDir, new List<ElementId> { id }, pdfOptions);
                            results.Add(new { name = view.Name, file = $"{name}.pdf", success = true });
                        }
                        catch (Exception ex)
                        {
                            results.Add(new { name = view.Name, success = false, reason = ex.Message });
                        }
                    }
                    break;
                }
                case "NWC":
                {
                    if (!OptionalFunctionalityUtils.IsNavisworksExporterAvailable())
                        return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                            "The Navisworks exporter for this Revit version is not installed",
                            suggestion: "Install 'Navisworks NWC Export Utility' from Autodesk, or use another format.");
                    foreach (var id in allIds)
                    {
                        if (doc.GetElement(id) is not View3D view || view.IsTemplate)
                        {
                            results.Add(new { name = doc.GetElement(id)?.Name ?? id.ToString(), success = false, reason = "NWC needs a 3D view" });
                            continue;
                        }
                        var name = SanitizeFileName(view.Name);
                        try
                        {
                            doc.Export(outputDir, name, new NavisworksExportOptions { ExportScope = NavisworksExportScope.View, ViewId = id });
                            results.Add(new { name = view.Name, file = $"{name}.nwc", success = true });
                        }
                        catch (Exception ex)
                        {
                            results.Add(new { name = view.Name, success = false, reason = ex.Message });
                        }
                    }
                    break;
                }
                case "FBX":
                case "DWF":
                {
                    var fbx = format.ToUpperInvariant() == "FBX";
                    foreach (var id in allIds)
                    {
                        var view = doc.GetElement(id) as View;
                        if (view == null) continue;
                        if (fbx && view is not View3D)
                        {
                            results.Add(new { name = view.Name, success = false, reason = "FBX needs a 3D view" });
                            continue;
                        }
                        var name = SanitizeFileName(view.Name);
                        try
                        {
                            var set = new ViewSet();
                            set.Insert(view);
                            var ok = fbx
                                ? doc.Export(outputDir, name, set, new FBXExportOptions())
                                : InRolledBackTransaction(doc, () => doc.Export(outputDir, name, set, new DWFExportOptions()));
                            results.Add(ok
                                ? new { name = view.Name, file = $"{name}.{format.ToLowerInvariant()}", success = true }
                                : (object)new { name = view.Name, success = false, reason = "Revit did not export the view" });
                        }
                        catch (Exception ex)
                        {
                            results.Add(new { name = view.Name, success = false, reason = ex.Message });
                        }
                    }
                    break;
                }
                case "GBXML":
                {
                    // gbXML is one file for the whole model: views are not used.
                    var name = SanitizeFileName(string.IsNullOrEmpty(doc.Title) ? "model" : doc.Title);
                    try
                    {
                        // The building-element export needs the energy model Revit's own Create Energy Model
                        // made (one built through the API is refused). Without it, rooms and spaces are used.
                        var basis = "energy model";
                        bool ok;
                        try
                        {
                            ok = Autodesk.Revit.DB.Analysis.EnergyAnalysisDetailModel.GetMainEnergyAnalysisDetailModel(doc) != null
                                 && InRolledBackTransaction(doc, () => doc.Export(outputDir, name,
                                     new GBXMLExportOptions { ExportEnergyModelType = ExportEnergyModelType.BuildingElement }));
                        }
                        catch (Autodesk.Revit.Exceptions.ArgumentException) { ok = false; }
                        if (!ok)
                        {
                            basis = "rooms and spaces";
                            // This export also needs an energy model: a temporary one, rolled back with the rest.
                            ok = InRolledBackTransaction(doc, () =>
                            {
                                if (Autodesk.Revit.DB.Analysis.EnergyAnalysisDetailModel.GetMainEnergyAnalysisDetailModel(doc) == null)
                                    Autodesk.Revit.DB.Analysis.EnergyAnalysisDetailModel.Create(doc,
                                        new Autodesk.Revit.DB.Analysis.EnergyAnalysisDetailModelOptions
                                        {
                                            EnergyModelType = Autodesk.Revit.DB.Analysis.EnergyModelType.BuildingElement
                                        });
                                return doc.Export(outputDir, name,
                                    new GBXMLExportOptions { ExportEnergyModelType = ExportEnergyModelType.SpatialElement });
                            });
                        }
                        // Revit may write a valid file with no zones at all: say so instead of reporting a plain success.
                        var path = Path.Combine(outputDir, name + ".xml");
                        var empty = ok && File.Exists(path) && !File.ReadAllText(path).Contains("<Space ");
                        results.Add(ok
                            ? new
                            {
                                name, file = $"{name}.xml", success = true, basis,
                                note = empty ? "The file holds no zones. Create the energy model in Revit (Analyze > Create Energy Model) and export again." : null
                            }
                            : (object)new { name, success = false, reason = "Revit did not export; create the energy model in Revit (Analyze > Create Energy Model)" });
                    }
                    catch (Exception ex)
                    {
                        results.Add(new { name, success = false, reason = ex.Message });
                    }
                    break;
                }
                default:
                    return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                        $"Unsupported format: {format}", suggestion: "Use: DWG, DXF, DGN, PDF, IMAGE, DWF, FBX, NWC, GBXML");
            }

            return CortexResult<object>.Ok(new
            {
                format,
                outputDirectory = outputDir,
                exportedCount = results.Count(r => ((dynamic)r).success),
                results
            });
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"Failed: {ex.Message}");
        }
    }

    /// <summary>DWF and gbXML need a modifiable document. The transaction is rolled back after
    /// the export: the file stays, the model does not change.</summary>
    private static bool InRolledBackTransaction(Document doc, Func<bool> export)
    {
        using var tx = new Transaction(doc, "RevitFlux: Export");
        tx.Start();
        try { return export(); }
        finally { if (tx.HasStarted() && !tx.HasEnded()) tx.RollBack(); }
    }

    private static string SanitizeFileName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name;
    }
}
