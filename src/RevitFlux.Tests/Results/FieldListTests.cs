using System.Collections.Generic;
using System.IO;
using RevitFlux.Core.Results;
using Xunit;

namespace RevitFlux.Tests.Results;

public class FieldListTests
{
    [Fact]
    public void Normalize_FixesSpelling_DropsIdBlanksAndRepeats()
    {
        Assert.Equal(new[] { "typeName", "Mark", "LocationX" },
            FieldList.Normalize(new[] { "TYPENAME", " Mark ", "id", "ElementId", "", null, "mark", "locationx" }));
        Assert.Empty(FieldList.Normalize(null));
    }

    [Fact]
    public void Unknown_NamesOnlyParametersNoRowHad()
    {
        var wanted = new List<string> { "name", "Mark", "Makr" };
        Assert.Equal(new[] { "Makr" }, FieldList.Unknown(wanted, new HashSet<string> { "Mark" }));
    }

    [Fact]
    public void ViewElements_ReturnOnlyAskedFields_AndSurviveUnboundCurves()
    {
        var src = Read("Elements", "GetCurrentViewElementsTool.cs");
        Assert.Contains("onlyFields ? BuildRow(doc, e, wanted, foundFields)", src);
        // GetEndPoint throws on a full circle, so it may only follow the IsBound check.
        Assert.True(src.IndexOf("if (curve.IsBound)", System.StringComparison.Ordinal)
            < src.IndexOf("GetEndPoint", System.StringComparison.Ordinal));
        Assert.Equal(2, src.Split("GetEndPoint").Length - 1);
        Assert.Contains("anyBuiltIn: true", src);
    }

    [Fact]
    public void Categories_OutsideTheVisibilityDialog_AreCategoriesToo()
    {
        var src = Read("Utilities", "CategoryResolver.cs");
        Assert.Contains("Category.GetCategory(doc, bic.Value)", src);
        Assert.Contains("Category.IsBuiltInCategoryValid(bic)", src);
    }

    private static string Read(string folder, string file) => File.ReadAllText(Path.GetFullPath(
        Path.Combine("..", "..", "..", "..", "RevitFlux.Tools", folder, file)));
}
