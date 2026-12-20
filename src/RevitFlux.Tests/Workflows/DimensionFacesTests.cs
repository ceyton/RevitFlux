using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using RevitFlux.Core.Packages;
using RevitFlux.Core.Workflows;
using RevitFlux.Server.Tools;
using Xunit;

namespace RevitFlux.Tests.Workflows;

public class DimensionFacesTests
{
    private static readonly P2 X = new(1, 0), Y = new(0, 1);

    [Fact]
    public void Direction_IsSquareToTheFaces_NotFromCentreToCentre()
    {
        // Two parallel walls of different length: their centres are not opposite each other.
        var d = DimensionFaces.Direction(new P2(-3000, 2000), new[] { new[] { X, Y }, new[] { new P2(-1, 0), Y } });
        Assert.Equal(new P2(-1, 0), d);
    }

    [Fact]
    public void Direction_NeedsAFaceOfEveryElement()
    {
        Assert.Equal(Y, DimensionFaces.Direction(new P2(1000, 10), new[] { new[] { X, Y }, new[] { Y } }));
        Assert.Null(DimensionFaces.Direction(new P2(1, 1), new[] { new[] { X }, new[] { new P2(0.7, 0.7) } }));
        Assert.Null(DimensionFaces.Direction(X, new[] { new[] { X }, new P2[0] }));
    }

    [Theory]
    [InlineData("near", new[] { 1 })]
    [InlineData("far", new[] { 0 })]
    [InlineData("both", new[] { 0, 1 })]
    [InlineData("exterior", new[] { 1 })]
    public void Pick_ChoosesTheFaceByItsSide(string face, int[] expected) =>
        Assert.Equal(expected, DimensionFaces.Pick(new[] { 0.0, 200.0, 100.0 }, 5000, face));

    [Fact]
    public void Pick_BothOfAThinElement_IsOneFace() =>
        Assert.Single(DimensionFaces.Pick(new[] { 10.0, 10.2 }, 0, "both"));

    [Theory]
    [InlineData("link:0:RVTLINK/type:12:0:INSTANCE:34:SURFACE", "link:0:RVTLINK:12:0:INSTANCE:34:SURFACE")]
    [InlineData("link:RVTLINK/type:12:SURFACE", "link:0:RVTLINK:12:SURFACE")]
    [InlineData("wall:12:SURFACE", null)]
    public void LinkReference_IsRewrittenForNewDimension(string stable, string? expected) =>
        Assert.Equal(expected, DimensionFaces.LinkReference(stable));

    [Fact]
    public void Description_NamesTheArgumentTheToolReads()
    {
        var text = typeof(CreationTools).GetMethod("CreateDimensions")!.GetCustomAttribute<DescriptionAttribute>()!.Description;
        Assert.Contains("elementIds", text);
        Assert.Contains("linkInstanceId", text);

        var src = File.ReadAllText(Path.GetFullPath(Path.Combine("..", "..", "..", "..", "RevitFlux.Tools", "Annotations", "CreateDimensionsTool.cs")));
        // Callers that followed the old description sent referenceIds.
        Assert.Contains("spec[\"elementIds\"] ?? spec[\"referenceIds\"]", src);
        Assert.Contains("notVisible", src);
    }
}
