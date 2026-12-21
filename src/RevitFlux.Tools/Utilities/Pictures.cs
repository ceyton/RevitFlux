using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Revit.DB;

namespace RevitFlux.Tools.Utilities;

/// <summary>Writes views and sheets to picture files, and reads and writes the pixels.</summary>
internal static class Pictures
{
    public static ImageExportOptions Options(View view, string path, int pixels, bool png)
    {
        var options = new ImageExportOptions
        {
            FilePath = path,
            ExportRange = ExportRange.SetOfViews,
            ZoomType = ZoomFitType.FitToPage,
            FitDirection = FitDirectionType.Horizontal,
            PixelSize = pixels,
            ImageResolution = ImageResolution.DPI_150,
            HLRandWFViewsFileType = png ? ImageFileType.PNG : ImageFileType.JPEGLossless,
            ShadowViewsFileType = png ? ImageFileType.PNG : ImageFileType.JPEGLossless,
        };
        options.SetViewsAndSheets(new List<ElementId> { view.Id });
        return options;
    }

    /// <summary>
    /// One view to exactly <paramref name="file"/>, over an earlier one. Revit adds the view's type and
    /// name to the name it is given, so the picture is made under a name of its own and then moved.
    /// </summary>
    public static void Export(Document doc, View view, string file, int pixels, bool png)
    {
        var folder = Path.GetDirectoryName(file)!;
        var own = "rf_" + Guid.NewGuid().ToString("N");
        doc.ExportImage(Options(view, Path.Combine(folder, own), pixels, png));
        var made = Directory.GetFiles(folder, own + "*").FirstOrDefault()
            ?? throw new InvalidOperationException("Revit reported no error but wrote no image");
        if (File.Exists(file)) File.Delete(file);
        File.Move(made, file);
    }

    public static (byte[] Pixels, int Width, int Height) Read(string file)
    {
        // The whole file is read at once, so it is not kept open.
        using var stream = new MemoryStream(File.ReadAllBytes(file));
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        var bgra = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[bgra.PixelWidth * bgra.PixelHeight * 4];
        bgra.CopyPixels(pixels, bgra.PixelWidth * 4, 0);
        return (pixels, bgra.PixelWidth, bgra.PixelHeight);
    }

    public static void WritePng(string file, byte[] pixels, int width, int height)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4)));
        using var stream = File.Create(file);
        encoder.Save(stream);
    }
}
