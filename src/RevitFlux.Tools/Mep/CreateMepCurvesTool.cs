using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Mep;

/// <summary>
/// Draws a duct, pipe, conduit or cable tray run through a list of points, one segment per
/// leg, with elbows at the corners when the type's routing preferences allow them.
/// </summary>
[ToolSafety(false, false)]
public class CreateMepCurvesTool : ICortexTool
{
    public string Name => "create_mep_curves";
    public string Category => "MEP";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Draw a duct, pipe, conduit or cable tray run through points (mm), with elbows at corners.";

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var (doc, docError) = ToolHelpers.RequireDocument(session);
        if (doc == null) return docError!;

        var kind = (input["kind"]?.Value<string>() ?? "").ToLowerInvariant().Replace(" ", "_");
        if (kind is not ("duct" or "pipe" or "conduit" or "cable_tray"))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "kind must be duct, pipe, conduit or cable_tray");

        var points = (input["points"] as JArray)?.Select(Spec.Point).ToList() ?? new List<XYZ?>();
        if (points.Count < 2 || points.Any(p => p == null))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "points needs at least two [x, y, z] points in mm");
        for (var i = 1; i < points.Count; i++)
            if (points[i]!.DistanceTo(points[i - 1]!) < 10 / Spec.Mm)
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"points {i - 1} and {i} are closer than 10 mm");

        var level = Spec.Level(doc, input, points[0]!.Z);
        if (level == null) return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, "Level not found");

        var typeId = PickType(doc, kind, input["typeId"], input["typeName"]?.Value<string>(), input["diameter"] != null);
        if (typeId == null)
            return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, $"No {kind.Replace('_', ' ')} type found",
                suggestion: "Load one, or pass typeId (get_available_family_types).");

        ElementId? systemId = null;
        if (kind is "duct" or "pipe")
        {
            systemId = PickSystem(doc, kind, input["systemTypeId"], input["systemTypeName"]?.Value<string>());
            if (systemId == null)
                return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, $"No {kind} system type found");
        }

        var created = new List<MEPCurve>();
        var problems = new List<string>();
        var fittings = 0;
        using var tx = new Transaction(doc, $"RevitFlux: Create {kind.Replace('_', ' ')} run");
        var failures = TransactionFailureHandling.SuppressWarnings(tx);
        try
        {
            tx.Start();
            for (var i = 1; i < points.Count; i++)
            {
                var a = points[i - 1]!;
                var b = points[i]!;
                MEPCurve curve = kind switch
                {
                    "duct" => Duct.Create(doc, systemId!, typeId, level.Id, a, b),
                    "pipe" => Pipe.Create(doc, systemId!, typeId, level.Id, a, b),
                    "conduit" => Conduit.Create(doc, typeId, a, b, level.Id),
                    _ => CableTray.Create(doc, typeId, a, b, level.Id)
                };
                var sizeError = SetSize(curve, kind, input);
                if (sizeError != null) problems.Add(sizeError);
                created.Add(curve);
            }

            doc.Regenerate();
            for (var i = 1; i < created.Count; i++)
            {
                var c1 = End(created[i - 1], points[i]!);
                var c2 = End(created[i], points[i]!);
                if (c1 == null || c2 == null) continue;
                try
                {
                    if (c1.CoordinateSystem.BasisZ.IsAlmostEqualTo(c2.CoordinateSystem.BasisZ.Negate()))
                        c1.ConnectTo(c2); // straight on: join without a fitting
                    else
                    {
                        doc.Create.NewElbowFitting(c1, c2);
                        fittings++;
                    }
                }
                catch (Exception ex)
                {
                    problems.Add($"No elbow at point {i}: {ex.Message.TrimEnd('.')}" +
                        (doc.GetElement(typeId) is MEPCurveType t && !HasElbow(t) ? " (the type has no elbow in its routing preferences)" : ""));
                }
            }

            if (tx.Commit() != TransactionStatus.Committed)
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                    $"Revit rolled back the run: {TransactionFailureHandling.Describe(failures)}");
        }
        catch (Exception ex)
        {
            if (tx.HasStarted() && !tx.HasEnded()) tx.RollBack();
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"create_mep_curves failed: {ex.Message}");
        }

        var result = new JObject
        {
            ["kind"] = kind,
            ["createdIds"] = new JArray(created.Select(c => Spec.Id(c.Id))),
            ["level"] = level.Name
        };
        if (fittings > 0) result["elbows"] = fittings;
        if (problems.Count > 0) result["problems"] = new JArray(problems.Distinct().Take(10));
        return CortexResult<object>.Ok(result);
    }

    /// <summary>
    /// The given type, or the first one whose routing preferences have an elbow (so corners get
    /// fittings), round for a diameter and rectangular for width/height when it is a duct.
    /// </summary>
    private static ElementId? PickType(Document doc, string kind, JToken? id, string? name, bool round)
    {
        if (id != null) return Spec.Get(doc, id)?.Id;
        var type = kind switch
        {
            "duct" => typeof(DuctType),
            "pipe" => typeof(PipeType),
            "conduit" => typeof(ConduitType),
            _ => typeof(CableTrayType)
        };
        var types = new FilteredElementCollector(doc).OfClass(type).Cast<MEPCurveType>().ToList();
        if (name != null)
            return types.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))?.Id;
        if (kind == "duct")
        {
            var shape = round ? ConnectorProfileType.Round : ConnectorProfileType.Rectangular;
            var sameShape = types.Where(t => t.Shape == shape).ToList();
            if (sameShape.Count > 0) types = sameShape;
        }
        return (types.FirstOrDefault(HasElbow) ?? types.FirstOrDefault())?.Id;
    }

    private static bool HasElbow(MEPCurveType t)
    {
        try { return t.RoutingPreferenceManager?.GetNumberOfRules(RoutingPreferenceRuleGroupType.Elbows) > 0; }
        catch { return true; } // conduit and cable tray keep fittings on the type, not in routing preferences
    }

    private static ElementId? PickSystem(Document doc, string kind, JToken? id, string? name)
    {
        if (id != null) return Spec.Get(doc, id)?.Id;
        var types = new FilteredElementCollector(doc)
            .OfClass(kind == "duct" ? typeof(MechanicalSystemType) : typeof(PipingSystemType)).ToElements();
        return (name == null ? types.FirstOrDefault()
            : types.FirstOrDefault(t => t.Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0))?.Id;
    }

    /// <summary>Sets diameter, or width and height, from mm. Returns a problem or null.</summary>
    private static string? SetSize(MEPCurve curve, string kind, JObject input)
    {
        var problems = new List<string>();
        void Set(BuiltInParameter bip, string key)
        {
            if (input[key] == null) return;
            var p = curve.get_Parameter(bip);
            if (p == null || p.IsReadOnly) { problems.Add($"{key} cannot be set on this {kind.Replace('_', ' ')} type"); return; }
            p.Set(input[key]!.Value<double>() / Spec.Mm);
        }
        switch (kind)
        {
            case "duct":
                Set(BuiltInParameter.RBS_CURVE_DIAMETER_PARAM, "diameter");
                Set(BuiltInParameter.RBS_CURVE_WIDTH_PARAM, "width");
                Set(BuiltInParameter.RBS_CURVE_HEIGHT_PARAM, "height");
                break;
            case "pipe":
                Set(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM, "diameter");
                break;
            case "conduit":
                Set(BuiltInParameter.RBS_CONDUIT_DIAMETER_PARAM, "diameter");
                break;
            default:
                Set(BuiltInParameter.RBS_CABLETRAY_WIDTH_PARAM, "width");
                Set(BuiltInParameter.RBS_CABLETRAY_HEIGHT_PARAM, "height");
                break;
        }
        return problems.Count == 0 ? null : string.Join("; ", problems);
    }

    private static Connector? End(MEPCurve curve, XYZ at) =>
        curve.ConnectorManager.Connectors.Cast<Connector>()
            .Where(c => c.ConnectorType == ConnectorType.End)
            .OrderBy(c => c.Origin.DistanceTo(at)).FirstOrDefault();
}
