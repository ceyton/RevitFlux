using System;
using System.Linq;
using RevitFlux.Core.Packages;
using RevitFlux.Core.Workflows;
using Xunit;

namespace RevitFlux.Tests.Workflows;

public class ViewShapeTests
{
    private static P2[] Points(params double[] xy) => xy.Where((_, i) => i % 2 == 0).Select((x, i) => new P2(x, xy[2 * i + 1])).ToArray();

    [Fact]
    public void Corners_TakeAnLShape_ClosedOrNot()
    {
        var l = Points(0, 0, 6000, 0, 6000, 2000, 3000, 2000, 3000, 5000, 0, 5000);
        Assert.Equal(6, CropShape.Corners(l, out _)!.Count);
        Assert.Equal(6, CropShape.Corners(l.Append(l[0]).ToArray(), out _)!.Count);
    }

    [Theory]
    [InlineData(new double[] { 0, 0, 100, 0 }, "3 corners")]
    [InlineData(new double[] { 0, 0, 100, 100, 100, 0, 0, 100 }, "cross")]              // a bow tie
    [InlineData(new double[] { 0, 0, 100, 0, 100, 0, 0, 100 }, "same point")]
    [InlineData(new double[] { 0, 0, 200, 0, 100, 0, 100, 100 }, "cross or touch")]      // runs back over itself
    [InlineData(new double[] { 0, 0, 200, 0, 200, 100, 100, 0, 0, 100 }, "cross or touch")] // a corner on another side
    public void Corners_SayWhatIsWrong(double[] xy, string reason)
    {
        Assert.Null(CropShape.Corners(Points(xy), out var problem));
        Assert.Contains(reason, problem);
    }

    [Fact]
    public void Aim_LookingNorth_HasEastOnTheRight()
    {
        Assert.Equal(new P2(1, 0), ViewAim.Named("north")!.Right);
        Assert.Equal(new P2(0, 1), ViewAim.Named("west")!.Right);
        Assert.Null(ViewAim.Named("up"));
        Assert.Null(ViewAim.Along(new P2(0, 0)));
    }

    [Fact]
    public void Aim_ByLine_PutsTheStartOnTheLeft()
    {
        var aim = ViewAim.Line(new P2(0, 0), new P2(3000, 3000), toRight: false)!;
        Assert.True(aim.Look.X < 0 && aim.Look.Y > 0);
        Assert.Equal(Math.Sqrt(0.5), aim.Right.X, 9);
        Assert.Equal(Math.Sqrt(0.5), aim.Right.Y, 9);
        Assert.True(ViewAim.Line(new P2(0, 0), new P2(3000, 3000), toRight: true)!.Look.X > 0);
    }

    [Fact]
    public void Aim_AtAWall_LooksTowardsIt_WhicheverWayItWasDrawn()
    {
        var a = ViewAim.At(new P2(0, 0), new P2(-1000, 2000), new P2(1000, 2000))!;
        var b = ViewAim.At(new P2(0, 0), new P2(1000, 2000), new P2(-1000, 2000))!;
        Assert.Equal(1, a.Look.Y, 9);
        Assert.Equal(1, b.Look.Y, 9);
        Assert.Null(ViewAim.At(new P2(0, 2000), new P2(-1000, 2000), new P2(1000, 2000)));
    }

    [Fact]
    public void Turn_AndDegrees()
    {
        Assert.Equal(Math.PI / 2, ViewAim.Turn(new P2(1, 0), new P2(0, 1)), 9);
        Assert.Equal(-Math.PI / 2, ViewAim.Turn(new P2(0, 1), new P2(1, 0)), 9);
        Assert.Equal(35, ViewAim.Degrees(new P2(Math.Cos(35 * Math.PI / 180), Math.Sin(35 * Math.PI / 180))));
        Assert.Equal(180, ViewAim.Degrees(new P2(-1, 0)));
    }
}
