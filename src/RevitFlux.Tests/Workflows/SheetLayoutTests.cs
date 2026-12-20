using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Execution;
using RevitFlux.Core.Tasks;
using RevitFlux.Core.Tools;
using RevitFlux.Core.Workflows;
using Xunit;

namespace RevitFlux.Tests.Workflows;

public class SheetLayoutTests
{
    [Fact]
    public void Overlaps_GiveTheSize_AndLeaveOutEdgesAndOwnTitles()
    {
        var parts = new List<SheetPart>
        {
            new(1, "viewport", new Rect2(0, 0, 100, 100)),
            new(1, "title", new Rect2(10, 10, 60, 20)),       // in its own viewport
            new(2, "viewport", new Rect2(99.8, 0, 200, 100)), // shares an edge
            new(3, "schedule", new Rect2(90, 80, 140, 120))
        };
        var found = SheetLayout.Overlaps(parts).Select(o => $"{o.A.Id}-{o.B.Id} {o.Width}x{o.Height}");
        Assert.Equal(new[] { "1-3 10x20", "2-3 40.2x20" }, found);
    }

    [Fact]
    public void Outside_AllowsTheEdge()
    {
        var block = new Rect2(0, 0, 420, 297);
        var parts = new[] { new SheetPart(1, "viewport", new Rect2(-0.3, 0, 100, 100)), new SheetPart(2, "text", new Rect2(400, 10, 425, 20)) };
        Assert.Equal(new long[] { 2 }, SheetLayout.Outside(parts, block).Select(p => p.Id));
    }

    [Fact]
    public void Move_ByCentreOrCorner()
    {
        var box = new Rect2(10, 20, 30, 60);
        Assert.Equal((80.0, 60.0), SheetLayout.Move(box, 100, 100, topLeft: false));
        Assert.Equal((90.0, 40.0), SheetLayout.Move(box, 100, 100, topLeft: true));
    }

    [Fact]
    public void Tool_ReadsByDefault_AndDependsOnTheActiveSheet()
    {
        Assert.Equal(CallMode.Read, PreviewPolicy.Resolve("sheet_layout", new JObject(), readOnlyTool: false).Mode);
        Assert.True(ActionContract.DependenciesOf("sheet_layout", JObject.Parse("{action:'set'}")).HasFlag(ScopeDependency.View));
        Assert.False(ActionContract.DependenciesOf("sheet_layout", JObject.Parse("{action:'set',sheetId:5}")).HasFlag(ScopeDependency.View));
    }

    [Fact]
    public void PlaceViewport_PlacesSchedules_WhichAreNoViewports()
    {
        var src = File.ReadAllText(Path.GetFullPath(Path.Combine("..", "..", "..", "..", "RevitFlux.Tools", "Views", "PlaceViewportTool.cs")));
        // CanAddViewToSheet is false for every schedule, so it must come after the schedule branch.
        Assert.True(src.IndexOf("return PlaceSchedule(", System.StringComparison.Ordinal)
            < src.IndexOf("Viewport.CanAddViewToSheet", System.StringComparison.Ordinal));
        Assert.Contains("ScheduleSheetInstance.Create", src);
    }
}
