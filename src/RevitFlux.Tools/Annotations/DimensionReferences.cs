using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitFlux.Core.Packages;
using RevitFlux.Core.Workflows;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Annotations;

/// <summary>
/// The faces, planes and lines of one element a dimension can measure to, as seen in a view.
/// The element may be in a linked model.
/// </summary>
internal sealed class DimensionTarget
{
    private readonly View _view;
    private readonly Transform _place;

    public long Id { get; }
    public string Face { get; }
    public Element Element { get; }
    public RevitLinkInstance? Link { get; }
    public P2 Center { get; }
    public List<DimensionPlane> Planes { get; } = new List<DimensionPlane>();

    public DimensionTarget(View view, Element element, RevitLinkInstance? link, string face)
    {
        _view = view;
        Element = element;
        Link = link;
        Face = face;
        Id = Spec.Id(element.Id);
        _place = link?.GetTotalTransform() ?? Transform.Identity;
        Read();
        Center = GeometryTools.HostBox(element, _place) is BoundingBoxXYZ box ? Flat((box.Min + box.Max) / 2)
            : Planes.Count > 0 ? Planes[0].Point : new P2(0, 0);
    }

    private void Read()
    {
        switch (Element)
        {
            case Grid { Curve: Line line } grid:
                Add(new Reference(grid), line.Direction.CrossProduct(XYZ.BasisZ), line.Origin, true);
                return;
            case Level level:
                Add(new Reference(level), XYZ.BasisZ, new XYZ(0, 0, level.ProjectElevation), true);
                return;
            case ReferencePlane plane:
                Add(plane.GetReference(), plane.Normal, plane.BubbleEnd, true);
                return;
            case CurveElement { GeometryCurve: Line curve }:
                Add(curve.Reference, curve.Direction.CrossProduct(_place.Inverse.OfVector(_view.ViewDirection)), curve.Origin, true);
                return;
            case Wall wall when Face is "exterior" or "interior":
                foreach (var side in HostObjectUtils.GetSideFaces(wall, Face == "exterior" ? ShellLayerType.Exterior : ShellLayerType.Interior))
                    if (wall.GetGeometryObjectFromReference(side) is PlanarFace sideFace) Add(side, sideFace.FaceNormal, sideFace.Origin, false);
                return;
            case FamilyInstance instance:
                ReadFamilyPlanes(instance);
                // Its faces are read too: the named planes only run one way.
                break;
        }
        if (Face == "center") return;

        // A view of this model cannot be used to read a link.
        var options = Link == null
            ? new Options { View = _view, ComputeReferences = true }
            : new Options { DetailLevel = _view.DetailLevel == ViewDetailLevel.Undefined ? ViewDetailLevel.Medium : _view.DetailLevel, ComputeReferences = true };
        if (Element.get_Geometry(options) is GeometryElement geometry) ReadFaces(geometry, Transform.Identity);
    }

    /// <summary>
    /// The planes named Left, Right, Center and so on in the family: what a drafter dimensions a
    /// door or window to, and what stays when the family's shape changes.
    /// </summary>
    private void ReadFamilyPlanes(FamilyInstance instance)
    {
        var at = instance.GetTransform();
        void Take(FamilyInstanceReferenceType type, XYZ normal, double offset)
        {
            foreach (var reference in instance.GetReferences(type) ?? new List<Reference>())
                Add(reference, normal, at.Origin + normal * offset, true);
        }
        var half = Width(instance) / 2;
        if (Face == "center")
        {
            Take(FamilyInstanceReferenceType.CenterLeftRight, at.BasisX, 0);
            Take(FamilyInstanceReferenceType.CenterFrontBack, at.BasisY, 0);
        }
        else if (half > 0)
        {
            // Without a width the side of the plane is unknown; the faces are read instead.
            Take(FamilyInstanceReferenceType.Left, at.BasisX, -half);
            Take(FamilyInstanceReferenceType.Right, at.BasisX, half);
        }
    }

    private static double Width(FamilyInstance instance)
    {
        foreach (var source in new Element[] { instance, instance.Symbol })
            foreach (var name in new[] { BuiltInParameter.FAMILY_WIDTH_PARAM, BuiltInParameter.DOOR_WIDTH, BuiltInParameter.WINDOW_WIDTH })
                if (source.get_Parameter(name) is { HasValue: true, StorageType: StorageType.Double } width && width.AsDouble() > 0) return width.AsDouble();
        return 0;
    }

    private void ReadFaces(GeometryElement geometry, Transform inner)
    {
        foreach (var part in geometry)
        {
            if (part is GeometryInstance nested)
            {
                // Only the geometry of the symbol has references Revit accepts; its place is the instance's.
                if (nested.GetSymbolGeometry() is GeometryElement symbol) ReadFaces(symbol, inner.Multiply(nested.Transform));
            }
            else if (part is Solid solid)
            {
                foreach (var face in solid.Faces.OfType<PlanarFace>())
                    if (face.Reference != null) Add(face.Reference, inner.OfVector(face.FaceNormal), inner.OfPoint(face.Origin), false);
            }
        }
    }

    /// <summary>Keeps a plane that stands upright on the view, as seen in it.</summary>
    private void Add(Reference? reference, XYZ normal, XYZ point, bool named)
    {
        if (reference == null) return;
        normal = _place.OfVector(normal);
        if (normal.GetLength() < 1e-9) return;
        normal = normal.Normalize();
        if (Math.Abs(normal.DotProduct(_view.ViewDirection)) > 1e-3) return;
        Planes.Add(new DimensionPlane(reference,
            new P2(normal.DotProduct(_view.RightDirection), normal.DotProduct(_view.UpDirection)), Flat(_place.OfPoint(point)), named));
    }

    private P2 Flat(XYZ point)
    {
        var p = point - _view.Origin;
        return new P2(p.DotProduct(_view.RightDirection) * Spec.Mm, p.DotProduct(_view.UpDirection) * Spec.Mm);
    }

    /// <summary>
    /// The reference as this model names it. <paramref name="plain"/> is Revit's own form; the other
    /// one is the form NewDimension accepts where it refuses the first.
    /// </summary>
    public Reference InHost(Document doc, Reference reference, bool plain)
    {
        if (Link == null) return reference;
        var linked = reference.CreateLinkReference(Link);
        if (plain) return linked;
        var text = DimensionFaces.LinkReference(linked.ConvertToStableRepresentation(doc));
        return text == null ? linked : Reference.ParseFromStableRepresentation(doc, text);
    }
}

/// <summary>A plane to dimension to: normal and a point on it, in mm right and up from the view origin.</summary>
internal sealed class DimensionPlane
{
    public DimensionPlane(Reference reference, P2 normal, P2 point, bool named)
    {
        Reference = reference;
        Normal = normal;
        Point = point;
        Named = named;
    }

    public Reference Reference { get; }
    public P2 Normal { get; }
    public P2 Point { get; }
    /// <summary>A plane or line of its own, not a face: preferred where an element has both.</summary>
    public bool Named { get; }
}
