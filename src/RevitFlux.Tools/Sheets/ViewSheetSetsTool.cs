using System;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Sheets;

/// <summary>Saved view/sheet sets used for printing and batch export: list, create or replace, delete.</summary>
[ToolSafety(false, true)]
public class ViewSheetSetsTool : ICortexTool
{
    public string Name => "view_sheet_sets";
    public string Category => "Sheets";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "List, create/replace or delete saved view/sheet sets (print sets).";

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var (doc, docError) = ToolHelpers.RequireDocument(session);
        if (doc == null) return docError!;
        var action = (input["action"]?.Value<string>() ?? "list").ToLowerInvariant();
        var sets = new FilteredElementCollector(doc).OfClass(typeof(ViewSheetSet)).Cast<ViewSheetSet>().ToList();

        if (action == "list")
        {
            var rows = sets.Select(s => new JObject
            {
                ["id"] = Spec.Id(s.Id),
                ["name"] = s.Name,
                ["views"] = s.Views.Size
            }).ToList();
            if (input["name"]?.Value<string>() is string only)
            {
                var set = sets.FirstOrDefault(s => Same(s.Name, only));
                if (set == null) return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, $"No set named '{only}'");
                return CortexResult<object>.Ok(new JObject
                {
                    ["name"] = set.Name,
                    ["viewIds"] = new JArray(set.Views.Cast<View>().Select(v => Spec.Id(v.Id)))
                });
            }
            return CortexResult<object>.Ok(new JObject { ["sets"] = new JArray(rows) });
        }

        var name = input["name"]?.Value<string>();
        if (string.IsNullOrWhiteSpace(name)) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "name required");
        var existing = sets.FirstOrDefault(s => Same(s.Name, name!));
        var print = doc.PrintManager;

        try
        {
            using var tx = new Transaction(doc, "RevitFlux: View/Sheet Set");
            tx.Start();
            print.PrintRange = PrintRange.Select;
            var settings = print.ViewSheetSetting;
            if (action == "delete")
            {
                if (existing == null) { tx.RollBack(); return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, $"No set named '{name}'"); }
                if (ToolHelpers.GetDryRun(input))
                {
                    tx.RollBack();
                    return CortexResult<object>.Ok(new JObject { ["dryRun"] = true, ["wouldDelete"] = existing.Name, ["views"] = existing.Views.Size });
                }
                if (!session.RequestConfirmation("delete view/sheet set", 1, existing.Name)) { tx.RollBack(); return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Cancelled by the user"); }
                settings.CurrentViewSheetSet = existing;
                settings.Delete();
                tx.Commit();
                return CortexResult<object>.Ok(new JObject { ["deleted"] = name });
            }
            if (action != "create")
            {
                tx.RollBack();
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'", suggestion: "Use list, create or delete.");
            }

            var views = new ViewSet();
            var missing = 0;
            foreach (var id in Spec.Ids(input["viewIds"]))
            {
                if (doc.GetElement(ToolHelpers.ToElementId(id)) is View v && v.CanBePrinted) views.Insert(v);
                else missing++;
            }
            if (views.IsEmpty) { tx.RollBack(); return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "viewIds has no printable views or sheets"); }

            if (existing != null)
            {
                settings.CurrentViewSheetSet = existing;
                settings.CurrentViewSheetSet.Views = views;
                settings.Save();
            }
            else
            {
                settings.CurrentViewSheetSet.Views = views;
                settings.SaveAs(name);
            }
            tx.Commit();
            var result = new JObject { [existing != null ? "replaced" : "created"] = name, ["views"] = views.Size };
            if (missing > 0) result["skipped"] = missing;
            return CortexResult<object>.Ok(result);
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"view_sheet_sets {action} failed: {ex.Message}");
        }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
