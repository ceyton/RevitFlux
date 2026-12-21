using Newtonsoft.Json.Linq;
using RevitFlux.Core.Execution;
using RevitFlux.Core.Packages;
using RevitFlux.Core.Tasks;
using RevitFlux.Core.Tools;
using RevitFlux.Core.Workflows;
using Xunit;

namespace RevitFlux.Tests.Workflows;

public class DatumLineTests
{
    private static readonly Rect2 Crop = new(0, 0, 10000, 6000);
    private static readonly DatumLine GridUp = new(new P2(2000, -1000), new P2(2000, 7000));
    private static readonly DatumLine GridDown = new(new P2(2000, 7000), new P2(2000, -1000));
    private static readonly DatumLine Level = new(new P2(-1000, 3000), new P2(11000, 3000));

    [Fact]
    public void Parts_KeepTheDirectionOfTheLine()
    {
        // Revit refuses a line that runs against the one it has, whatever way the range is given.
        Assert.Equal((0.125, 0.875), GridUp.Parts(0, 6000));
        Assert.Equal((0.125, 0.875), GridUp.Parts(6000, 0));
        Assert.Equal((0.125, 0.875), GridDown.Parts(0, 6000));
        Assert.Equal((-0.125, 1.0), GridUp.Parts(-2000, 7000));
    }

    [Fact]
    public void Parts_RefuseANothingLongLine()
    {
        Assert.Null(GridUp.Parts(500, 500.5));
        Assert.Null(new DatumLine(new P2(0, 0), new P2(0, 0)).Parts(0, 1000));
    }

    [Fact]
    public void Parts_OfASlantedGrid_CountAlongItsMainAxis() =>
        Assert.Equal((0.5, 1.0), new DatumLine(new P2(0, 0), new P2(1000, 4000)).Parts(2000, 4000));

    [Fact]
    public void Across_AndStub_FollowTheCrop()
    {
        Assert.Equal((-500, 6500), GridUp.Across(Crop, 500));
        Assert.Equal((-500, 10500), Level.Across(Crop, 500));
        Assert.Equal((6200, 7200), GridUp.Stub(Crop, "top", 1000, 200));
        Assert.Equal((-1200, -200), Level.Stub(Crop, "left", 1000, 200));
        Assert.Null(GridUp.Stub(Crop, "left", 1000, 200));
    }

    [Fact]
    public void Bubbles_GoToASide_WhicheverWayTheLineWasDrawn()
    {
        Assert.Equal((false, true), GridUp.Bubbles("top"));
        Assert.Equal((true, false), GridDown.Bubbles("top"));
        Assert.Equal((true, false), Level.Bubbles("left"));
        Assert.Equal((false, false), Level.Bubbles("none"));
        Assert.Null(Level.Bubbles("top"));
        Assert.Equal("top", GridUp.SideOf(end: true));
        Assert.Equal("top", GridDown.SideOf(end: false));
        Assert.Equal("bottom", GridDown.SideOf(end: true));
    }

    [Fact]
    public void Tool_ReadsByDefault_AndDependsOnTheActiveView()
    {
        Assert.Equal(CallMode.Read, PreviewPolicy.Resolve("datum_extents", new JObject(), readOnlyTool: false).Mode);
        Assert.Equal(CallMode.Apply, PreviewPolicy.Resolve("datum_extents", JObject.Parse("{action:'copy'}"), readOnlyTool: false).Mode);
        Assert.True(ActionContract.DependenciesOf("datum_extents", JObject.Parse("{action:'set'}")).HasFlag(ScopeDependency.View));
    }
}
