using System;
using System.Collections.Generic;
using System.Linq;
using RevitFlux.Core.Results;
using Xunit;

namespace RevitFlux.Tests.Results;

public class PictureDiffTests
{
    private const int W = 400, H = 200;

    private static byte[] White() => Enumerable.Repeat((byte)255, W * H * 4).ToArray();

    private static byte[] With(params (int X, int Y, byte Shade)[] dots)
    {
        var p = White();
        foreach (var (x, y, shade) in dots)
            for (var c = 0; c < 3; c++) p[(y * W + x) * 4 + c] = shade;
        return p;
    }

    [Fact]
    public void Same_AndSmoothing_AreNoChange()
    {
        var d = new PictureDiff(White(), With((10, 10, 240)), W, H);
        Assert.Equal(0, d.ChangedPixels);
        Assert.Empty(d.Areas);
    }

    [Fact]
    public void NearbyChanges_AreOneArea_FarOnesAreNot()
    {
        var d = new PictureDiff(White(), With((10, 10, 0), (30, 20, 0), (300, 150, 0)), W, H);
        Assert.Equal(3, d.ChangedPixels);
        Assert.Equal(new[] { (10, 10, 31, 21), (300, 150, 301, 151) }, d.Areas.Select(a => (a.Left, a.Top, a.Right, a.Bottom)));
    }

    [Fact]
    public void RemovedLine_IsSeen_AndMarkedRed()
    {
        var d = new PictureDiff(With((5, 6, 0)), White(), W, H);
        var p = (6 * W + 5) * 4;
        Assert.Equal(new byte[] { 0, 0, 230, 255 }, d.Picture().Skip(p).Take(4));
        Assert.Equal(new byte[] { 255, 255, 255, 255 }, d.Picture().Take(4));
    }

    [Fact]
    public void ToPaper_CountsFromTheBottomLeft_AndRefusesOtherProportions()
    {
        Assert.Equal(new double[] { 10, 90, 20, 95 }, PictureDiff.ToPaper(new PixelBox(20, 10, 40, 20), W, H, new double[] { 0, 0, 200, 100 }));
        Assert.Null(PictureDiff.ToPaper(new PixelBox(0, 0, 1, 1), W, H, new double[] { 0, 0, 200, 150 }));
    }

    [Fact]
    public void DifferentSizes_AreRefused() =>
        Assert.Throws<ArgumentException>(() => new PictureDiff(new byte[4], White(), W, H));

    [Fact]
    public void Names_StayTheSame_AndNeverMeet()
    {
        var taken = new HashSet<string>();
        Assert.Equal("before_A-101", PictureNames.For("before", "A/101", 5, taken));
        Assert.Equal("before_A-101_6", PictureNames.For("before", "A:101", 6, taken));
        Assert.Equal("view", PictureNames.For(null, " . ", 7, taken));
    }
}
