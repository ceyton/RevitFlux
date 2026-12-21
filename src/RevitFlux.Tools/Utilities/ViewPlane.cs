using System;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Packages;
using RevitFlux.Core.Workflows;

namespace RevitFlux.Tools.Utilities;

/// <summary>
/// The plane of a view in mm, with the same origin and directions as view_crop, so numbers read
/// from one tool fit the other.
/// </summary>
internal sealed class ViewPlane
{
    private readonly Transform _toModel;
    private readonly Transform _toView;

    private ViewPlane(Transform toModel)
    {
        _toModel = toModel;
        _toView = toModel.Inverse;
    }

    public static ViewPlane Of(View view)
    {
        try
        {
            if (view.CropBox?.Transform is Transform crop) return new ViewPlane(crop);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { /* drafting views and legends have none */ }
        var own = Transform.Identity;
        own.Origin = view.Origin;
        own.BasisX = view.RightDirection;
        own.BasisY = view.UpDirection;
        own.BasisZ = view.ViewDirection;
        return new ViewPlane(own);
    }

    public P2 ToView(XYZ point)
    {
        var p = _toView.OfPoint(point);
        return new P2(Math.Round(p.X * Spec.Mm, 1), Math.Round(p.Y * Spec.Mm, 1));
    }

    /// <summary>The model point at a place in the view, at the depth of <paramref name="depthOf"/>.</summary>
    public XYZ ToModel(P2 point, XYZ? depthOf = null) => _toModel.OfPoint(new XYZ(
        point.X / Spec.Mm, point.Y / Spec.Mm, depthOf == null ? 0 : _toView.OfPoint(depthOf).Z));

    /// <summary>[right, up] mm in the view, or [x, y, z] mm in the model. Null when it is neither.</summary>
    public XYZ? Point(JToken? token, XYZ? depthOf = null) => token is not JArray a ? null
        : a.Count == 2 ? ToModel(new P2(a[0].Value<double>(), a[1].Value<double>()), depthOf)
        : a.Count == 3 ? Spec.Point(a)
        : null;

    /// <summary>The box around a bounding box as seen in the view.</summary>
    public Rect2 Box(BoundingBoxXYZ box, Transform? extra = null)
    {
        var place = extra == null ? box.Transform : extra.Multiply(box.Transform);
        var corners = (from x in new[] { box.Min.X, box.Max.X }
                       from y in new[] { box.Min.Y, box.Max.Y }
                       from z in new[] { box.Min.Z, box.Max.Z }
                       select ToView(place.OfPoint(new XYZ(x, y, z)))).ToList();
        return new Rect2(corners.Min(c => c.X), corners.Min(c => c.Y), corners.Max(c => c.X), corners.Max(c => c.Y));
    }

    public static double[] Row(P2 p) => new[] { p.X, p.Y };
    public static double[] Row(Rect2 b) => new[] { b.MinX, b.MinY, b.MaxX, b.MaxY };
}
