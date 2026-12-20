using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Geometry;
using RevitFlux.Core.Results;
using RevitFlux.Core.Security;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Elements;

/// <summary>Builds a simple loadable family from extrusions and loads it into the model.</summary>
[ToolSafety(false, false)]
public class CreateFamilyTool : ICortexTool, ICommandTimeoutTool
{
    public string Name => "create_family";
    public string Category => "Elements";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public int CommandTimeoutSeconds => 280;
    public string Description => "Builds a simple family from vertical extrusions and cylinders and loads it into the model.";

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var (doc, error) = ToolHelpers.RequireDocument(session);
        if (error != null) return error;

        Document? family = null;
        var step = "";
        try
        {
            var name = input["name"]?.Value<string>()?.Trim() ?? "";
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return Invalid("name must be a valid file name");
            if (new FilteredElementCollector(doc).OfClass(typeof(Family)).Any(f => GeometryTools.Same(f.Name, name)))
                return Invalid($"family '{name}' is already loaded; choose another name");
            var solids = input["solids"] as JArray ?? new JArray();
            var box = input["box"] as JObject;
            if (solids.Count == 0 && box == null) return Invalid("solids (a non-empty array) or box is required");
            var size = new[] { "width", "depth", "height" }.Select(k => box?[k]?.Value<double?>() ?? 0).ToArray();
            if (box != null && size.Any(v => v < 1)) return Invalid("box needs width, depth and height, at least 1 mm each");

            var categoryName = input["category"]?.Value<string>() ?? "OST_GenericModel";
            var category = CategoryResolver.Resolve(categoryName);
            if (category == null) return Invalid($"category '{categoryName}' not found");

            var folder = Path.Combine(CortexSettings.HomeFolder, "families");
            var path = Path.Combine(folder, name + ".rfa");
            if (File.Exists(path)) return Invalid($"{path} already exists; choose another name");

            var template = FindTemplate(doc!.Application.FamilyTemplatePath);
            if (template == null) return Invalid("no 'Generic Model' family template is installed");

            // Parse everything before opening the template.
            var shapes = solids.Select((s, i) => Parse(s as JObject, i)).ToList();

            family = doc.Application.NewFamilyDocument(template);
            using (var tx = new Transaction(family, "RevitFlux: Create Family"))
            {
                var failures = TransactionFailureHandling.SuppressWarnings(tx);
                tx.Start();
                var target = family.Settings.Categories.get_Item(category.Value);
                if (family.OwnerFamily.FamilyCategory.Id != target.Id) family.OwnerFamily.FamilyCategory = target;

                var materials = new Dictionary<string, ElementId>(StringComparer.OrdinalIgnoreCase);
                foreach (var s in shapes)
                {
                    var plane = SketchPlane.Create(family, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, s.Z)));
                    var extrusion = family.FamilyCreate.NewExtrusion(!s.Void, s.Profile, plane, s.Height);
                    if (s.Material != null && !s.Void)
                    {
                        if (!materials.TryGetValue(s.Material, out var id))
                            materials[s.Material] = id = FindMaterial(family, s.Material);
                        extrusion.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)?.Set(id);
                    }
                }

                var fm = family.FamilyManager;
                var typeName = input["typeName"]?.Value<string>() ?? name;
                if (fm.CurrentType == null) fm.NewType(typeName); else fm.RenameCurrentType(typeName);
                if (box != null) Box(family, size[0] / GeometryTools.Mm, size[1] / GeometryTools.Mm, size[2] / GeometryTools.Mm,
                    box["material"]?.Value<string>() is string m ? FindMaterial(family, m) : null, at => step = at);
                if (input["parameters"] is JObject values)
                {
                    foreach (var v in values.Properties()) SetParameter(fm, v.Name, v.Value);
                }
                if (tx.Commit() != TransactionStatus.Committed)
                    return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                        $"Revit rolled back: {TransactionFailureHandling.Describe(failures)}");
            }

            Directory.CreateDirectory(folder);
            family.SaveAs(path);
            var loaded = family.LoadFamily(doc);
            var symbolId = loaded.GetFamilySymbolIds().First();
            return CortexResult<object>.Ok(new
            {
                familyId = ToolHelpers.GetElementIdValue(loaded.Id),
                typeId = ToolHelpers.GetElementIdValue(symbolId),
                solidCount = shapes.Count + (box == null ? 0 : 1),
                path
            });
        }
        catch (ArgumentException ex)
        {
            return Invalid(ex.Message);
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"create_family failed{(step.Length > 0 ? " while making the box (" + step + ")" : "")}: {ex.Message}");
        }
        finally
        {
            try { family?.Close(false); }
            catch (Exception) { /* nothing useful to do */ }
        }
    }

    /// <summary>
    /// A box with Width, Depth and Height instance parameters that drive it. It stands on the
    /// level, centred on the origin in x, from y = 0 to y = depth.
    /// </summary>
    private static void Box(Document family, double width, double depth, double height, ElementId? material, Action<string> at)
    {
        // Revit's own errors here say nothing ("external component"), so the step goes into the message.
        at("reference planes");
        var make = family.FamilyCreate;
        var fm = family.FamilyManager;
        var view = new FilteredElementCollector(family).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan)
            ?? throw new InvalidOperationException("the family template has no plan view");
        var planes = new FilteredElementCollector(family).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>().ToList();
        // The template's two centre planes: one along y, one along x, both through the origin.
        ReferencePlane Centre(XYZ normal) => planes.FirstOrDefault(p => p.Normal.CrossProduct(normal).GetLength() < 1e-6 && Math.Abs(p.BubbleEnd.DotProduct(normal)) < 1e-6)
            ?? throw new InvalidOperationException("the family template has no centre reference planes");
        var centre = Centre(XYZ.BasisX);
        var front = Centre(XYZ.BasisY);
        ReferencePlane Plane3(XYZ from, XYZ to, string name) { var p = make.NewReferencePlane(from, to, XYZ.BasisZ, view); p.Name = name; return p; }
        var reach = Math.Max(width, depth) + 1;
        var left = Plane3(new XYZ(-width / 2, -reach, 0), new XYZ(-width / 2, reach, 0), "Box Left");
        var right = Plane3(new XYZ(width / 2, -reach, 0), new XYZ(width / 2, reach, 0), "Box Right");
        var back = Plane3(new XYZ(-reach, depth, 0), new XYZ(reach, depth, 0), "Box Back");

        at("extrusion");
        var corners = new[] { new XYZ(-width / 2, 0, 0), new XYZ(width / 2, 0, 0), new XYZ(width / 2, depth, 0), new XYZ(-width / 2, depth, 0) };
        var loop = new CurveArray();
        for (var i = 0; i < 4; i++) loop.Append(Line.CreateBound(corners[i], corners[(i + 1) % 4]));
        var profile = new CurveArrArray();
        profile.Append(loop);
        var solid = make.NewExtrusion(true, profile, SketchPlane.Create(family, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero)), height);
        if (material != null) solid.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)?.Set(material);
        family.Regenerate();

        at("locking the sides");
        // Lock each side to its plane, then let labelled dimensions move the planes.
        var faces = solid.get_Geometry(new Options { ComputeReferences = true }).OfType<Solid>()
            .SelectMany(s => s.Faces.Cast<Face>()).OfType<PlanarFace>().ToList();
        void Lock(ReferencePlane plane, XYZ outward)
        {
            var face = faces.FirstOrDefault(f => f.FaceNormal.IsAlmostEqualTo(outward)) ?? throw new InvalidOperationException("a side of the box was not found");
            make.NewAlignment(view, plane.GetReference(), face.Reference).IsLocked = true;
        }
        Lock(left, -XYZ.BasisX);
        Lock(right, XYZ.BasisX);
        Lock(front, -XYZ.BasisY);
        Lock(back, XYZ.BasisY);

        Dimension Between(Line at, params ReferencePlane[] between)
        {
            var refs = new ReferenceArray();
            foreach (var p in between) refs.Append(p.GetReference());
            return make.NewLinearDimension(view, at, refs);
        }
        // The value goes in before the parameter is attached: it drives from that moment, and a new
        // one is 0, which would fold the box flat.
        FamilyParameter Length(string name, double value)
        {
            at("parameter " + name);
            var p = fm.AddParameter(name, GroupTypeId.Geometry, SpecTypeId.Length, true);
            fm.Set(p, value);
            return p;
        }
        Line Across(double y) => Line.CreateBound(new XYZ(-width / 2, y, 0), new XYZ(width / 2, y, 0));
        at("centring");
        Between(Across(-0.5), left, centre, right).AreSegmentsEqual = true;
        var w = Length("Width", width);
        Between(Across(-0.8), left, right).FamilyLabel = w;
        var d = Length("Depth", depth);
        Between(Line.CreateBound(new XYZ(width / 2 + 0.5, 0, 0), new XYZ(width / 2 + 0.5, depth, 0)), front, back).FamilyLabel = d;
        var h = Length("Height", height);
        fm.AssociateElementParameterToFamilyParameter(solid.get_Parameter(BuiltInParameter.EXTRUSION_END_PARAM), h);
        at("regenerating");
        family.Regenerate();
        at("");
    }

    private sealed class Shape
    {
        public CurveArrArray Profile = new();
        public double Z;
        public double Height;
        public bool Void;
        public string? Material;
    }

    private static CortexResult<object> Invalid(string message) =>
        CortexResult<object>.Fail(CortexErrorCode.InvalidInput, message);

    private static Shape Parse(JObject? item, int index)
    {
        var at = $"solids[{index}]";
        if (item == null) throw new ArgumentException($"{at} must be an object");
        var height = item["height"]?.Value<double?>() ?? 0;
        if (Math.Abs(height) < 1) throw new ArgumentException($"{at}: height must be at least 1 mm");
        var shape = new Shape
        {
            Z = (item["z"]?.Value<double?>() ?? 0) / GeometryTools.Mm,
            Height = height / GeometryTools.Mm,
            Void = item["void"]?.Value<bool>() ?? false,
            Material = item["material"]?.Value<string>()
        };
        Func<double, double, XYZ> map = (x, y) => new XYZ(x / GeometryTools.Mm, y / GeometryTools.Mm, shape.Z);
        if (item["circle"] != null)
        {
            var c = Path2D.Numbers(item["circle"], $"{at}.circle", 3);
            if (c[2] <= 0) throw new ArgumentException($"{at}: circle is [x,y,radius]");
            shape.Profile.Append(ToArray(GeometryTools.Circle(c[0], c[1], c[2], map)));
        }
        if (item["loops"] is JArray loops)
        {
            foreach (var l in loops) shape.Profile.Append(ToArray(GeometryTools.ToCurves(Path2D.Parse(l, true, $"{at}.loops"), map)));
        }
        if (shape.Profile.Size == 0) throw new ArgumentException($"{at}: needs loops or circle [x,y,radius]");
        return shape;
    }

    private static CurveArray ToArray(IEnumerable<Curve> curves)
    {
        var a = new CurveArray();
        foreach (var c in curves) a.Append(c);
        return a;
    }

    private static string? FindTemplate(string root)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return null;
        var files = Directory.GetFiles(root, "*Generic Model.rft", SearchOption.AllDirectories);
        return files.OrderByDescending(f => Path.GetFileName(f).StartsWith("Metric", StringComparison.OrdinalIgnoreCase))
            .ThenBy(f => f.Length).FirstOrDefault();
    }

    private static ElementId FindMaterial(Document family, string name)
    {
        var hit = new FilteredElementCollector(family).OfClass(typeof(Material)).FirstOrDefault(m => GeometryTools.Same(m.Name, name));
        return hit?.Id ?? Material.Create(family, name);
    }

    private static void SetParameter(FamilyManager fm, string name, JToken value)
    {
        var p = fm.Parameters.Cast<FamilyParameter>().FirstOrDefault(x => GeometryTools.Same(x.Definition.Name, name))
            ?? throw new ArgumentException($"parameter '{name}' not found in the family template");
        if (p.IsReadOnly || p.IsDeterminedByFormula) throw new ArgumentException($"parameter '{name}' is read-only");
        switch (p.StorageType)
        {
            case StorageType.String: fm.Set(p, value.ToString()); break;
            case StorageType.Integer: fm.Set(p, value.Value<int>()); break;
            case StorageType.Double:
                var d = value.Value<double>();
                fm.Set(p, p.Definition.GetDataType() == SpecTypeId.Length ? d / GeometryTools.Mm : d);
                break;
            default: throw new ArgumentException($"parameter '{name}' cannot be set");
        }
    }
}
