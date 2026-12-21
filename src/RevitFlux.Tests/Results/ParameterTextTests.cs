using System.Collections.Generic;
using RevitFlux.Core.Results;
using Xunit;

namespace RevitFlux.Tests.Results;

public class ParameterTextTests
{
    [Theory]
    [InlineData(297.00000000000006, "mm", "297 mm")]
    [InlineData(12.34567, "m²", "12.3457 m²")]
    [InlineData(45, "°", "45°")]
    [InlineData(0.000123456789, "W/(m·K)", "0.000123457 W/(m·K)")]
    [InlineData(1e-12, "mm", "0 mm")]
    [InlineData(-2.5, "", "-2.5")]
    public void Format_WritesTheUnit(double value, string symbol, string expected) =>
        Assert.Equal(expected, UnitText.Format(value, symbol));

    [Theory]
    [InlineData("autodesk.unit.unit:feetFractionalInches-1.0.0", "ft")]
    [InlineData("autodesk.unit.unit:general-1.0.1", "")]
    [InlineData("autodesk.unit.unit:millimeters-1.0.1", null)]
    public void SpecialSymbol_CoversUnitsWithoutOne(string id, string? expected) =>
        Assert.Equal(expected, UnitText.SpecialSymbol(id));

    [Fact]
    public void Labels_TellDifferentValuesApart_AndLeaveEqualOnesAlone()
    {
        var labels = ParameterLabels.For(new List<ParameterLabel>
        {
            new() { Name = "Width", BuiltIn = "DOOR_WIDTH", Value = "900 mm" },
            new() { Name = "Width", BuiltIn = "FAMILY_WIDTH_PARAM", Value = "950 mm" },
            new() { Name = "Level", BuiltIn = "A", Value = "1" },
            new() { Name = "Level", BuiltIn = "B", Value = "1" },
            new() { Name = "Code", IsShared = true, Id = 7, Value = "x" },
            new() { Name = "Code", IsShared = true, Id = 8, Value = null },
            new() { Name = "Mark", Value = "1" }
        });
        Assert.Equal(new[]
        {
            "Width (DOOR_WIDTH)", "Width (FAMILY_WIDTH_PARAM)", "Level", "Level",
            "Code (shared, id 7)", "Code (shared, id 8)", "Mark"
        }, labels);
    }
}
