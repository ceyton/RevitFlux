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

namespace RevitFlux.Tools.Sheets;

/// <summary>
/// Shows that work on some sheets left the others alone: pictures of the sheets are kept
/// (baseline), and later compared with new ones (compare). The model is only read.
/// </summary>
[ToolSafety(true, false)]
public class SheetCompareTool : ICortexTool, ICommandTimeoutTool
{
    public string Name => "sheet_compare";
    public string Category => "Sheets";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public int CommandTimeoutSeconds => 240;
    public string Description => "Keep pictures of sheets (baseline) and later say which sheets look different, and where (compare).";

    /// <summary>After this the rest is left for a next call, so Revit is not held for minutes.</summary>
    private const int BudgetSeconds = 120;
    private const int MaxAreas = 8;

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No active document in session");
        var name = PictureNames.Clean(input["name"]?.Value<string>() ?? "sheets");
        // Two models may use the same name.
        var project = doc.ProjectInformation?.UniqueId + "|" + doc.Title;
        var folder = Path.Combine(WorkFolders.Temp, "baselines", name + "-" + Hash(project));
        var ids = input["sheetIds"] is JArray ? Spec.Ids(input["sheetIds"]) : null;
        try
        {
            switch ((input["action"]?.Value<string>() ?? "").ToLowerInvariant())
            {
                case "baseline": return Baseline(doc, folder, name, ids, Math.Max(500, Math.Min(8000, input["pixelSize"]?.Value<int?>() ?? 3000)));
                case "compare": return Compare(doc, folder, name, ids);
                default: return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "action must be baseline or compare");
            }
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"sheet_compare failed: {ex.Message}");
        }
    }

    private static List<ViewSheet> AllSheets(Document doc) => new FilteredElementCollector(doc).OfClass(typeof(ViewSheet))
        .Cast<ViewSheet>().Where(s => !s.IsPlaceholder && !s.IsTemplate).OrderBy(s => s.SheetNumber, StringComparer.Ordinal).ToList();

    /// <summary>Without sheet ids a new baseline of every sheet; with them those sheets are added or replaced.</summary>
    private static CortexResult<object> Baseline(Document doc, string folder, string name, List<long>? ids, int pixels)
    {
        var sheets = ids == null ? AllSheets(doc)
            : ids.Distinct().Select(i => doc.GetElement(ToolHelpers.ToElementId(i))).OfType<ViewSheet>().Where(s => !s.IsPlaceholder).ToList();
        if (sheets.Count == 0 || (ids != null && sheets.Count != ids.Distinct().Count()))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, ids == null ? "The model has no sheets" : "sheetIds has ids that are not sheets of this model");

        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "baseline.json");
        var kept = ids != null && File.Exists(file) ? JObject.Parse(File.ReadAllText(file)) : null;
        // One size for the whole baseline.
        var size = kept?["pixels"]?.Value<int>() ?? pixels;
        var rows = kept?["sheets"] as JObject ?? new JObject();
        var clock = Stopwatch.StartNew();
        var remaining = new List<long>();
        foreach (var sheet in sheets)
        {
            if (clock.Elapsed.TotalSeconds > BudgetSeconds) { remaining.Add(Spec.Id(sheet.Id)); continue; }
            Pictures.Export(doc, sheet, Path.Combine(folder, sheet.UniqueId + ".png"), size, true);
            rows[sheet.UniqueId] = new JObject { ["id"] = Spec.Id(sheet.Id), ["number"] = sheet.SheetNumber, ["paper"] = new JArray(Paper(sheet).Cast<object>()) };
        }
        File.WriteAllText(file, new JObject { ["made"] = DateTime.Now.ToString("s"), ["pixels"] = size, ["sheets"] = rows }.ToString());
        return ToolHelpers.OkLean(new
        {
            name, sheets = rows.Count, added = sheets.Count - remaining.Count, pixelSize = size,
            remaining = remaining.Count > 0 ? remaining : null,
            next = remaining.Count > 0 ? "Not finished: call baseline again with sheetIds = remaining" : null
        });
    }

    private static CortexResult<object> Compare(Document doc, string folder, string name, List<long>? ids)
    {
        var file = Path.Combine(folder, "baseline.json");
        if (!File.Exists(file))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"No baseline '{name}' for this model", suggestion: "Make one with action baseline before the change.");
        var baseline = JObject.Parse(File.ReadAllText(file));
        var size = baseline["pixels"]!.Value<int>();
        var all = ((JObject)baseline["sheets"]!).Properties().ToList();
        var chosen = ids == null ? all : all.Where(p => ids.Contains(p.Value["id"]!.Value<long>())).ToList();
        var known = new HashSet<long>(all.Select(p => p.Value["id"]!.Value<long>()));

        var changed = new List<object>();
        var same = new List<string>();
        var remaining = new List<long>();
        var clock = Stopwatch.StartNew();
        foreach (var entry in chosen)
        {
            var id = entry.Value["id"]!.Value<long>();
            var number = entry.Value["number"]!.Value<string>()!;
            if (clock.Elapsed.TotalSeconds > BudgetSeconds) { remaining.Add(id); continue; }
            var before = Path.Combine(folder, entry.Name + ".png");
            if (doc.GetElement(entry.Name) is not ViewSheet sheet) { changed.Add(Row(id, number, "deleted")); continue; }
            if (!File.Exists(before)) { changed.Add(Row(id, number, "its baseline picture is gone")); continue; }

            var after = Path.Combine(folder, entry.Name + ".after.png");
            Pictures.Export(doc, sheet, after, size, true);
            var a = Pictures.Read(before);
            var b = Pictures.Read(after);
            File.Delete(after);
            if (a.Width != b.Width || a.Height != b.Height) { changed.Add(Row(id, number, "the sheet has another size, or something was put outside its edge")); continue; }
            var diff = new PictureDiff(a.Pixels, b.Pixels, a.Width, a.Height);
            if (diff.ChangedPixels == 0) { same.Add(sheet.SheetNumber); continue; }

            var picture = Path.Combine(folder, PictureNames.Clean("diff_" + sheet.SheetNumber + "_" + id) + ".png");
            Pictures.WritePng(picture, diff.Picture(), a.Width, a.Height);
            var paper = Paper(sheet);
            var areas = diff.Areas.Take(MaxAreas).Select(x => PictureDiff.ToPaper(x, a.Width, a.Height, paper)).ToList();
            var placed = areas.All(x => x != null);
            changed.Add(Row(id, sheet.SheetNumber, placed ? "changed" : "changed (the place on paper is not known; see the picture)",
                placed ? areas : null, diff.Areas.Count - Math.Min(diff.Areas.Count, MaxAreas), picture));
        }
        var added = ids == null ? AllSheets(doc).Where(s => !known.Contains(Spec.Id(s.Id))).Select(s => s.SheetNumber).ToList() : new List<string>();
        var notInBaseline = ids?.Where(i => !known.Contains(i)).ToList();
        return ToolHelpers.OkLean(new
        {
            name, baselineMade = baseline["made"]?.ToString(),
            compared = chosen.Count - remaining.Count,
            changedCount = changed.Count,
            changed,
            same,
            newSheets = added.Count > 0 ? added : null,
            notInBaseline = notInBaseline?.Count > 0 ? notInBaseline : null,
            remaining = remaining.Count > 0 ? remaining : null,
            next = remaining.Count > 0 ? "Not finished: call compare again with sheetIds = remaining" : null
        });
    }

    /// <summary>One row per sheet that is not the same; areas are [left, bottom, right, top] in paper mm.</summary>
    private static object Row(long id, string number, string result, List<double[]?>? areas = null, int more = 0, string? picture = null) => new Dictionary<string, object?>
    {
        ["sheetId"] = id, ["number"] = number, ["result"] = result, ["areas"] = areas, ["moreAreas"] = more, ["picture"] = picture
    };

    /// <summary>What a picture of the sheet shows, in paper mm.</summary>
    private static double[] Paper(ViewSheet sheet)
    {
        var o = sheet.Outline;
        return new[] { o.Min.U * Spec.Mm, o.Min.V * Spec.Mm, o.Max.U * Spec.Mm, o.Max.V * Spec.Mm };
    }

    private static string Hash(string text)
    {
        // Stable between sessions, unlike GetHashCode.
        var h = 14695981039346656037UL;
        foreach (var c in text) h = unchecked((h ^ c) * 1099511628211UL);
        return h.ToString("x").Substring(0, 8);
    }
}
