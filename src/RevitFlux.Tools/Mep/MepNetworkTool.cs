using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Mep;

/// <summary>
/// Reads and edits MEP connections: an element's connectors, connecting two elements,
/// open ends in the model or a view, and the MEP systems.
/// </summary>
[ToolSafety(false, false)]
public class MepNetworkTool : ICortexTool
{
    public string Name => "mep_network";
    public string Category => "MEP";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "MEP connectors, connect two elements, find open ends, list systems.";

    private static readonly BuiltInCategory[] MepCategories =
    {
        BuiltInCategory.OST_DuctCurves, BuiltInCategory.OST_PipeCurves, BuiltInCategory.OST_Conduit,
        BuiltInCategory.OST_CableTray, BuiltInCategory.OST_FlexDuctCurves, BuiltInCategory.OST_FlexPipeCurves,
        BuiltInCategory.OST_DuctFitting, BuiltInCategory.OST_PipeFitting, BuiltInCategory.OST_ConduitFitting,
        BuiltInCategory.OST_CableTrayFitting, BuiltInCategory.OST_DuctAccessory, BuiltInCategory.OST_PipeAccessory,
        BuiltInCategory.OST_MechanicalEquipment, BuiltInCategory.OST_DuctTerminal, BuiltInCategory.OST_PlumbingFixtures
    };

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var (doc, docError) = ToolHelpers.RequireDocument(session);
        if (doc == null) return docError!;
        var action = (input["action"]?.Value<string>() ?? "").ToLowerInvariant();
        try
        {
            return action switch
            {
                "connectors" => Connectors(doc, input),
                "connect" => Connect(doc, input),
                "open_ends" => OpenEnds(doc, input),
                "systems" => Systems(doc, input),
                _ => CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'",
                    suggestion: "Use connectors, connect, open_ends or systems.")
            };
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"mep_network {action} failed: {ex.Message}");
        }
    }

    internal static ConnectorManager? Manager(Element? e) => e switch
    {
        MEPCurve c => c.ConnectorManager,
        FamilyInstance f => f.MEPModel?.ConnectorManager,
        _ => null
    };

    private static CortexResult<object> Connectors(Document doc, JObject input)
    {
        var ids = Spec.Ids(input["elementIds"]);
        if (ids.Count == 0) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "elementIds required");
        var rows = new JArray();
        foreach (var id in ids.Take(50))
        {
            var e = doc.GetElement(ToolHelpers.ToElementId(id));
            var manager = Manager(e);
            var row = new JObject { ["id"] = id };
            if (manager == null) { row["error"] = e == null ? "not found" : "has no connectors"; rows.Add(row); continue; }
            row["connectors"] = new JArray(manager.Connectors.Cast<Connector>()
                .Where(c => c.ConnectorType != ConnectorType.Logical)
                .Select(c => Describe(c)));
            rows.Add(row);
        }
        var result = new JObject { ["elements"] = rows };
        if (ids.Count > 50) result["omitted"] = ids.Count - 50;
        return CortexResult<object>.Ok(result);
    }

    private static JObject Describe(Connector c)
    {
        var o = new JObject
        {
            ["index"] = c.Id,
            ["at"] = new JArray(Spec.ToMm(c.Origin)),
            ["domain"] = c.Domain.ToString().Replace("Domain", ""),
            ["connected"] = c.IsConnected
        };
        try
        {
            o["size"] = c.Shape == ConnectorProfileType.Round
                ? $"Ø{Math.Round(c.Radius * 2 * Spec.Mm)}"
                : $"{Math.Round(c.Width * Spec.Mm)}x{Math.Round(c.Height * Spec.Mm)}";
        }
        catch { /* some connectors have no size */ }
        if (c.IsConnected)
            o["to"] = new JArray(c.AllRefs.Cast<Connector>()
                .Where(r => r.Owner != null && r.Owner.Id != c.Owner.Id && r.ConnectorType != ConnectorType.Logical)
                .Select(r => Spec.Id(r.Owner.Id)).Distinct());
        return o;
    }

    private static CortexResult<object> Connect(Document doc, JObject input)
    {
        var ids = Spec.Ids(input["elementIds"]);
        if (ids.Count != 2) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "elementIds needs exactly two ids");
        var a = Manager(doc.GetElement(ToolHelpers.ToElementId(ids[0])));
        var b = Manager(doc.GetElement(ToolHelpers.ToElementId(ids[1])));
        if (a == null || b == null) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "Both elements need MEP connectors");

        var pair = (from ca in a.Connectors.Cast<Connector>()
                    from cb in b.Connectors.Cast<Connector>()
                    where !ca.IsConnected && !cb.IsConnected && ca.Domain == cb.Domain
                          && ca.ConnectorType == ConnectorType.End && cb.ConnectorType == ConnectorType.End
                    orderby ca.Origin.DistanceTo(cb.Origin)
                    select (ca, cb)).FirstOrDefault();
        if (pair.ca == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No free connectors of the same kind on both elements");

        var gap = pair.ca.Origin.DistanceTo(pair.cb.Origin) * Spec.Mm;
        var fitting = input["fitting"]?.Value<bool>() ?? true;
        using var tx = new Transaction(doc, "RevitFlux: Connect MEP");
        var failures = TransactionFailureHandling.SuppressWarnings(tx);
        tx.Start();
        string how;
        if (gap < 1)
        {
            pair.ca.ConnectTo(pair.cb);
            how = "connected";
        }
        else if (!fitting)
        {
            tx.RollBack();
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"The free ends are {Math.Round(gap)} mm apart",
                suggestion: "Move one element, or pass fitting=true to add a fitting.");
        }
        else
        {
            var parallel = pair.ca.CoordinateSystem.BasisZ.CrossProduct(pair.cb.CoordinateSystem.BasisZ).GetLength() < 1e-6;
            if (parallel) doc.Create.NewTransitionFitting(pair.ca, pair.cb);
            else doc.Create.NewElbowFitting(pair.ca, pair.cb);
            how = parallel ? "transition added" : "elbow added";
        }
        if (tx.Commit() != TransactionStatus.Committed)
            return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                $"Revit rolled back the connection: {TransactionFailureHandling.Describe(failures)}");
        return CortexResult<object>.Ok(new JObject { ["result"] = how, ["gapMm"] = Math.Round(gap, 1) });
    }

    private static CortexResult<object> OpenEnds(Document doc, JObject input)
    {
        var collector = input["viewId"] != null
            ? new FilteredElementCollector(doc, ToolHelpers.ToElementId(input["viewId"]!.Value<long>()))
            : new FilteredElementCollector(doc);
        var elements = collector
            .WherePasses(new ElementMulticategoryFilter(MepCategories.ToList()))
            .WhereElementIsNotElementType();
        var rows = new List<JObject>();
        foreach (var e in elements)
        {
            var manager = Manager(e);
            if (manager == null) continue;
            var open = manager.Connectors.Cast<Connector>()
                .Where(c => c.ConnectorType == ConnectorType.End && !c.IsConnected).ToList();
            if (open.Count == 0) continue;
            rows.Add(new JObject
            {
                ["id"] = Spec.Id(e.Id),
                ["category"] = e.Category?.Name,
                ["openAt"] = new JArray(open.Select(c => new JArray(Spec.ToMm(c.Origin))))
            });
        }
        return CortexResult<object>.Ok(Spec.Capped("openEnds", rows, input["limit"]?.Value<int>() ?? 100));
    }

    private static CortexResult<object> Systems(Document doc, JObject input)
    {
        // MEPSystem.Elements is empty for a network without equipment: count members from the
        // elements' side as well.
        var members = new Dictionary<ElementId, HashSet<ElementId>>();
        foreach (var e in new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(MepCategories.ToList()))
                     .WhereElementIsNotElementType())
        {
            var systemIds = e is MEPCurve c && c.MEPSystem != null
                ? new[] { c.MEPSystem.Id }
                : Manager(e)?.Connectors.Cast<Connector>().Select(x => SafeSystem(x)).Where(x => x != null).Select(x => x!).Distinct().ToArray()
                  ?? Array.Empty<ElementId>();
            foreach (var sid in systemIds)
            {
                if (!members.TryGetValue(sid, out var set)) members[sid] = set = new HashSet<ElementId>();
                set.Add(e.Id);
            }
        }
        var rows = new FilteredElementCollector(doc).OfClass(typeof(MEPSystem)).Cast<MEPSystem>()
            .Select(s => new JObject
            {
                ["id"] = Spec.Id(s.Id),
                ["name"] = s.Name,
                ["type"] = doc.GetElement(s.GetTypeId())?.Name,
                ["elements"] = Math.Max(SafeCount(s), members.TryGetValue(s.Id, out var m) ? m.Count : 0),
                ["equipment"] = s.BaseEquipment == null ? null : Spec.Id(s.BaseEquipment.Id)
            })
            .OrderBy(o => (string?)o["name"]).ToList();
        return CortexResult<object>.Ok(Spec.Capped("systems", rows, input["limit"]?.Value<int>() ?? 100));
    }

    private static ElementId? SafeSystem(Connector c)
    {
        try { return c.MEPSystem?.Id; } catch { return null; }
    }

    private static int SafeCount(MEPSystem s)
    {
        try { return s.Elements.Size; } catch { return 0; }
    }
}
