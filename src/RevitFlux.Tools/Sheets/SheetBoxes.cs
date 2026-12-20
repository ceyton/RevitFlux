using System;
using System.Linq;
using Autodesk.Revit.DB;
using RevitFlux.Core.Workflows;

namespace RevitFlux.Tools.Sheets;

/// <summary>Where a viewport's drawing sits on the sheet (paper mm).</summary>
internal static class SheetBoxes
{
    private const double Mm = DrawingPackageTool.Mm;

    /// <summary>Revit's own box: the crop plus level heads, section marks and other annotation.</summary>
    public static Rect2 Outline(Viewport vp)
    {
        var o = vp.GetBoxOutline();
        return new Rect2(o.MinimumPoint.X * Mm, o.MinimumPoint.Y * Mm, o.MaximumPoint.X * Mm, o.MaximumPoint.Y * Mm);
    }

    /// <summary>The view title, or null when the viewport type shows none.</summary>
    public static Rect2? Label(Viewport vp)
    {
        try
        {
            var o = vp.GetLabelOutline();
            if (o == null || o.IsEmpty) return null;
            return new Rect2(o.MinimumPoint.X * Mm, o.MinimumPoint.Y * Mm, o.MaximumPoint.X * Mm, o.MaximumPoint.Y * Mm);
        }
        catch (Exception) { return null; }
    }

    /// <summary>The crop region alone: its size follows from the model and the scale, so a plan can
    /// predict it. The outline when the view is not cropped or Revit gives no usable transform.</summary>
    public static Rect2 Crop(Viewport vp, View view)
    {
        var outline = Outline(vp);
        if (!view.CropBoxActive || view.Scale <= 0) return outline;
        try
        {
            var toProjection = view.GetModelToProjectionTransforms().FirstOrDefault()?.GetModelToProjectionTransform();
            if (toProjection == null) return outline;
            var toSheet = vp.GetProjectionToSheetTransform();
            var crop = view.CropBox;
            var a = toSheet.OfPoint(toProjection.OfPoint(crop.Transform.OfPoint(new XYZ(crop.Min.X, crop.Min.Y, crop.Max.Z))));
            var b = toSheet.OfPoint(toProjection.OfPoint(crop.Transform.OfPoint(new XYZ(crop.Max.X, crop.Max.Y, crop.Max.Z))));
            var box = new Rect2(a.X * Mm, a.Y * Mm, b.X * Mm, b.Y * Mm);
            // The size must be the crop's at the view's scale (either way round when rotated).
            var w = (crop.Max.X - crop.Min.X) * Mm / view.Scale; var h = (crop.Max.Y - crop.Min.Y) * Mm / view.Scale;
            var bw = box.MaxX - box.MinX; var bh = box.MaxY - box.MinY;
            return (Math.Abs(bw - w) < 1 && Math.Abs(bh - h) < 1) || (Math.Abs(bw - h) < 1 && Math.Abs(bh - w) < 1) ? box : outline;
        }
        catch (Exception) { return outline; }
    }
}
