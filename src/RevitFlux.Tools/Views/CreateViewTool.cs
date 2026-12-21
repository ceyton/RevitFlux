using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Packages;
using RevitFlux.Core.Tools;
using RevitFlux.Core.Workflows;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Views;

/// <summary>
/// Creates a new view (floor plan, ceiling plan, section, elevation, 3D).
/// </summary>
[ToolSafety(false, false)]
public class CreateViewTool : ICortexTool
{
    public string Name => "create_view";
    public string Category => "Views";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Creates a new view (floor plan, ceiling plan, section, elevation, 3D).";
    private const double MmPerFoot = 304.8;

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No active document in session");

        var viewType = input["viewType"]?.Value<string>() ?? "floorplan";
        var name = input["name"]?.Value<string>();
        var scale = input["scale"]?.Value<int?>() ?? 100;
        var levelElevationMm = input["levelElevation"]?.Value<double?>();
        var levelId = input["levelId"]?.Value<long>() ?? 0;
        var levelName = input["levelName"]?.Value<string>();

        try
        {
            using var tx = new Transaction(doc, "RevitFlux: Create View");
            var txFailures = TransactionFailureHandling.SuppressWarnings(tx);
            tx.Start();

            View? createdView = null;

            switch (viewType.ToLowerInvariant().Replace(" ", "").Replace("_", ""))
            {
                case "floorplan":
                case "floor":
                    createdView = CreatePlanView(doc, input, ViewFamily.FloorPlan, levelId, levelElevationMm, levelName);
                    break;
                case "ceilingplan":
                case "ceiling":
                    createdView = CreatePlanView(doc, input, ViewFamily.CeilingPlan, levelId, levelElevationMm, levelName);
                    break;
                case "3d":
                case "isometric":
                    var vft3d = Type(doc, input, ViewFamily.ThreeDimensional);
                    if (vft3d != null) createdView = View3D.CreateIsometric(doc, vft3d.Id);
                    break;
                case "camera":
                case "perspective":
                {
                    // eye and target in mm; up is world Z made perpendicular to the view direction.
                    var eye = Utilities.Spec.Point(input["eye"]);
                    var target = Utilities.Spec.Point(input["target"]);
                    if (eye == null || target == null || eye.DistanceTo(target) < 1e-3)
                    {
                        tx.RollBack();
                        return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "camera needs eye and target [x, y, z] mm, apart");
                    }
                    var vftCam = Type(doc, input, ViewFamily.ThreeDimensional);
                    if (vftCam == null) break;
                    var camera = View3D.CreatePerspective(doc, vftCam.Id);
                    var forward = (target - eye).Normalize();
                    var side = forward.CrossProduct(XYZ.BasisZ);
                    var up = side.GetLength() < 1e-6 ? XYZ.BasisY : side.CrossProduct(forward).Normalize();
                    camera.SetOrientation(new ViewOrientation3D(eye, up, forward));
                    createdView = camera;
                    break;
                }
                case "section":
                    createdView = CreateSectionView(doc, input);
                    break;
                case "elevation":
                    createdView = CreateElevationView(doc, input);
                    break;
                case "drafting":
                case "draftingview":
                    var vftDraft = Type(doc, input, ViewFamily.Drafting);
                    if (vftDraft != null) createdView = ViewDrafting.Create(doc, vftDraft.Id);
                    break;
                default:
                    return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                        $"Unsupported viewType: {viewType}",
                        suggestion: "Use: floorplan, ceilingplan, section, elevation, drafting, 3d");
            }

            if (createdView == null)
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, "Could not create view");

            if (!string.IsNullOrEmpty(name))
                try { createdView.Name = name; } catch { /* duplicate name */ }

            // Perspective views have no scale.
            var perspective = createdView is View3D v3 && v3.IsPerspective;
            if (!perspective) createdView.Scale = scale;

            // Detail level
            var detailLevel = input["detailLevel"]?.Value<string>();
            if (!string.IsNullOrEmpty(detailLevel))
            {
                createdView.DetailLevel = detailLevel!.ToLowerInvariant() switch
                {
                    "fine" => ViewDetailLevel.Fine,
                    "medium" => ViewDetailLevel.Medium,
                    _ => ViewDetailLevel.Coarse
                };
            }

            // Optional crop box (mm bounds in the view's coordinate system) + crop toggle
            ApplyCropBox(createdView, input);

            // Optional view template by id or name
            ApplyViewTemplate(doc, createdView, input);

            if (tx.Commit() != TransactionStatus.Committed)
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                    $"Revit rolled back the transaction: {TransactionFailureHandling.Describe(txFailures)}",
                    suggestion: "Fix the reported model errors and retry.");

            return CortexResult<object>.Ok(new
            {
                viewId = ToolHelpers.GetElementIdValue(createdView.Id),
                viewName = createdView.Name,
                viewType = createdView.ViewType.ToString(),
                scale = perspective ? (int?)null : createdView.Scale
            });
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"Failed to create view: {ex.Message}");
        }
    }

    /// <summary>The view type with the given name, or the first of its kind.</summary>
    private static ViewFamilyType? Type(Document doc, JObject input, ViewFamily family)
    {
        var types = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
            .Where(v => v.ViewFamily == family).ToList();
        var name = input["viewFamilyType"]?.Value<string>();
        if (string.IsNullOrWhiteSpace(name)) return types.FirstOrDefault();
        return types.FirstOrDefault(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"no {family} type '{name}'; there are: {string.Join(", ", types.Select(v => v.Name))}");
    }

    private static ViewPlan? CreatePlanView(Document doc, JObject input, ViewFamily family, long levelIdLong, double? levelElevationMm, string? levelName)
    {
        var vft = Type(doc, input, family);
        if (vft == null) return null;

        var allLevels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();

        Level? level = null;
        if (levelIdLong > 0)
        {
#if REVIT2024_OR_GREATER
            level = doc.GetElement(new ElementId(levelIdLong)) as Level;
#else
            level = doc.GetElement(new ElementId((int)levelIdLong)) as Level;
#endif
        }
        level ??= !string.IsNullOrEmpty(levelName)
            ? allLevels.FirstOrDefault(l => string.Equals(l.Name, levelName, StringComparison.OrdinalIgnoreCase))
            : levelElevationMm.HasValue
                ? allLevels.OrderBy(l => Math.Abs(l.Elevation - levelElevationMm.Value / MmPerFoot)).FirstOrDefault()
                : null;

        return level != null ? ViewPlan.Create(doc, vft.Id, level.Id) : null;
    }

    /// <summary>
    /// A section by its line (start is the left side of the drawing), or by origin, direction and
    /// width. zRange gives bottom and top as model heights; without it the origin is the middle.
    /// </summary>
    internal static ViewSection? CreateSectionView(Document doc, JObject input)
    {
        var vft = Type(doc, input, ViewFamily.Section);
        if (vft == null) return null;

        var origin = Origin(input);
        var width = input["width"]?.Value<double>() ?? 10000;
        ViewAim aim;
        if (Plan(input["lineStart"]) is P2 start && Plan(input["lineEnd"]) is P2 end)
        {
            aim = ViewAim.Line(start, end, "right".Equals(input["side"]?.Value<string>(), StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("lineStart and lineEnd are the same point");
            width = (end - start).Length;
            var middle = (start + end) * 0.5;
            origin = new XYZ(middle.X / MmPerFoot, middle.Y / MmPerFoot, origin.Z);
        }
        else aim = Aim(doc, input, origin) ?? throw new InvalidOperationException("direction must be north, south, east, west or [x, y]");

        var height = input["height"]?.Value<double>() ?? 5000;
        if (Heights(input) is (double Bottom, double Top) z)
        {
            height = z.Top - z.Bottom;
            origin = new XYZ(origin.X, origin.Y, (z.Top + z.Bottom) / 2 / MmPerFoot);
        }
        var depth = (input["depth"]?.Value<double>() ?? 5000) / MmPerFoot;
        if (width < 1 || height < 1 || depth <= 0) throw new InvalidOperationException("width, height and depth must be more than 0");

        // CreateSection looks along the box's BasisZ, from Min.Z to Max.Z, with BasisX to the left.
        var transform = Transform.Identity;
        transform.Origin = origin;
        transform.BasisX = new XYZ(-aim.Right.X, -aim.Right.Y, 0);
        transform.BasisY = XYZ.BasisZ;
        transform.BasisZ = new XYZ(aim.Look.X, aim.Look.Y, 0);
        var bb = new BoundingBoxXYZ
        {
            Min = new XYZ(-width / MmPerFoot / 2, -height / MmPerFoot / 2, 0),
            Max = new XYZ(width / MmPerFoot / 2, height / MmPerFoot / 2, depth),
            Transform = transform
        };
        return ViewSection.CreateSection(doc, vft.Id, bb);
    }

    /// <summary>An elevation from a point, looking in a direction or square at a wall.</summary>
    internal static ViewSection? CreateElevationView(Document doc, JObject input)
    {
        var vft = Type(doc, input, ViewFamily.Elevation);
        if (vft == null) return null;

        var origin = Origin(input);
        var aim = Aim(doc, input, origin) ?? throw new InvalidOperationException("direction must be north, south, east, west or [x, y]");

        // The marker is placed in a plan: the one named, the one open, else the one of the level the point stands on.
        var ownerPlan = Spec.Get(doc, input["planId"]) is ViewPlan named ? named : doc.ActiveView is ViewPlan { IsTemplate: false } open ? open
            : new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().Where(v => !v.IsTemplate && v.GenLevel != null)
                .OrderBy(v => v.GenLevel.ProjectElevation <= origin.Z + 1e-6 ? origin.Z - v.GenLevel.ProjectElevation : double.MaxValue).FirstOrDefault();
        if (ownerPlan == null) throw new InvalidOperationException("an elevation needs a plan view to stand in, and there is none");

        var marker = ElevationMarker.CreateElevationMarker(doc, vft.Id, origin, input["scale"]?.Value<int?>() ?? 100);
        var view = marker.CreateElevation(doc, ownerPlan.Id, 0);
        doc.Regenerate();
        // Which way a marker's index looks is not documented: read it, then turn the marker.
        double Off() => ViewAim.Turn(new P2(-view.ViewDirection.X, -view.ViewDirection.Y), aim.Look);
        if (Math.Abs(Off()) > 1e-7)
        {
            ElementTransformUtils.RotateElement(doc, marker.Id, Line.CreateBound(origin, origin + XYZ.BasisZ), Off());
            doc.Regenerate();
            if (Math.Abs(Off()) > 1e-5) throw new InvalidOperationException("Revit did not turn the elevation to this direction");
        }

        var width = input["width"]?.Value<double?>();
        var heights = Heights(input);
        if (width != null || heights != null)
        {
            var box = view.CropBox;
            var at = box.Transform.Inverse.OfPoint(origin);
            var min = box.Min;
            var max = box.Max;
            if (width is double w) { min = new XYZ(at.X - w / MmPerFoot / 2, min.Y, min.Z); max = new XYZ(at.X + w / MmPerFoot / 2, max.Y, max.Z); }
            if (heights is (double Bottom, double Top) z)
            {
                min = new XYZ(min.X, z.Bottom / MmPerFoot - box.Transform.Origin.Z, min.Z);
                max = new XYZ(max.X, z.Top / MmPerFoot - box.Transform.Origin.Z, max.Z);
            }
            box.Min = min;
            box.Max = max;
            view.CropBox = box;
            view.CropBoxActive = true;
        }
        if (input["depth"]?.Value<double?>() is double depth)
        {
            if (view.get_Parameter(BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING) is { IsReadOnly: false } clip && clip.AsInteger() == 0) clip.Set(1);
            if (view.get_Parameter(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR) is not { IsReadOnly: false } far || !far.Set(depth / MmPerFoot))
                throw new InvalidOperationException("Revit does not let the depth of this elevation be set");
        }
        return view;
    }

    private static XYZ Origin(JObject input) => new XYZ((input["originX"]?.Value<double>() ?? 0) / MmPerFoot,
        (input["originY"]?.Value<double>() ?? 0) / MmPerFoot, (input["originZ"]?.Value<double>() ?? 0) / MmPerFoot);

    private static P2? Plan(JToken? token) => token is JArray { Count: >= 2 } a ? new P2(a[0].Value<double>(), a[1].Value<double>()) : (P2?)null;

    private static (double Bottom, double Top)? Heights(JObject input)
    {
        if (input["zRange"] is not JArray a) return null;
        if (a.Count != 2 || a[1].Value<double>() - a[0].Value<double>() < 1) throw new InvalidOperationException("zRange must be [bottom, top] in mm");
        return (a[0].Value<double>(), a[1].Value<double>());
    }

    /// <summary>Square at wallId (also in a link), else direction: a name or [x, y]. North by default.</summary>
    private static ViewAim? Aim(Document doc, JObject input, XYZ origin)
    {
        if (input["wallId"]?.Value<long?>() is long wallId)
        {
            var source = doc;
            var place = Autodesk.Revit.DB.Transform.Identity;
            if (input["linkInstanceId"]?.Value<long?>() is long linkId)
            {
                var link = doc.GetElement(ToolHelpers.ToElementId(linkId)) as RevitLinkInstance;
                source = link?.GetLinkDocument() ?? throw new InvalidOperationException($"{linkId} is not a loaded Revit link");
                place = link.GetTotalTransform();
            }
            if (source.GetElement(ToolHelpers.ToElementId(wallId)) is not Wall { Location: LocationCurve { Curve: Line line } })
                throw new InvalidOperationException($"{wallId} is not a straight wall");
            P2 Flat(XYZ p) => new P2(p.X * MmPerFoot, p.Y * MmPerFoot);
            return ViewAim.At(Flat(origin), Flat(place.OfPoint(line.GetEndPoint(0))), Flat(place.OfPoint(line.GetEndPoint(1))))
                ?? throw new InvalidOperationException("the origin is on the wall's line: put it in front of the wall");
        }
        if (Plan(input["direction"]) is P2 look) return ViewAim.Along(look);
        return ViewAim.Named(input["direction"]?.Type == JTokenType.String ? input["direction"]!.Value<string>() : "north");
    }

    /// <summary>
    /// Applies an optional crop box. cropActive toggles cropping; cropMin/cropMax (mm,
    /// {x,y} in the view plane) set the crop rectangle when both are supplied.
    /// </summary>
    private static void ApplyCropBox(View view, JObject input)
    {
        var cropActive = input["cropActive"]?.Value<bool?>();
        if (cropActive.HasValue)
        {
            view.CropBoxActive = cropActive.Value;
            view.CropBoxVisible = cropActive.Value;
        }

        var minToken = input["cropMin"];
        var maxToken = input["cropMax"];
        if (minToken == null || maxToken == null) return;

        try
        {
            var current = view.CropBox; // keep Z range + transform; only swap XY extents
            var minX = (minToken["x"]?.Value<double>() ?? 0) / MmPerFoot;
            var minY = (minToken["y"]?.Value<double>() ?? 0) / MmPerFoot;
            var maxX = (maxToken["x"]?.Value<double>() ?? 0) / MmPerFoot;
            var maxY = (maxToken["y"]?.Value<double>() ?? 0) / MmPerFoot;

            current.Min = new XYZ(minX, minY, current.Min.Z);
            current.Max = new XYZ(maxX, maxY, current.Max.Z);
            view.CropBox = current;
            view.CropBoxActive = true;
            view.CropBoxVisible = true;
        }
        catch { /* some view types reject an explicit crop box; ignore */ }
    }

    /// <summary>Applies an optional view template by templateId or templateName.</summary>
    private static void ApplyViewTemplate(Document doc, View view, JObject input)
    {
        var templateIdLong = input["templateId"]?.Value<long?>() ?? 0;
        var templateName = input["templateName"]?.Value<string>();

        View? template = null;
        if (templateIdLong > 0)
            template = doc.GetElement(ToolHelpers.ToElementId(templateIdLong)) as View;
        if (template == null && !string.IsNullOrEmpty(templateName))
            template = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                .FirstOrDefault(v => v.IsTemplate && v.Name.Equals(templateName, StringComparison.OrdinalIgnoreCase));

        if (template != null && template.IsTemplate)
        {
            try { view.ViewTemplateId = template.Id; } catch { /* incompatible template type */ }
        }
    }
}
