using RevitFlux.Core.Security;
using Xunit;

namespace RevitFlux.Tests.Security;

public class ScriptReferencesTests
{
    [Theory]
    [InlineData("RevitAPI", @"C:\Program Files\Autodesk\Revit 2024\RevitAPI.dll", true)]
    [InlineData("RevitAPIIFC", @"C:\Program Files\Autodesk\Revit 2024\RevitAPIIFC.dll", true)]
    [InlineData("RevitFlux.Core", @"C:\addins\RevitFlux.Core.dll", true)]
    [InlineData("System.Core", @"C:\Windows\Microsoft.Net\assembly\GAC_MSIL\System.Core.dll", true)]
    [InlineData("System.Memory", @"C:\addins\Other\System.Memory.dll", false)] // another add-in's copy
    [InlineData("OtherAddin", @"C:\addins\Other\OtherAddin.dll", false)]
    [InlineData("SystemTools", @"C:\Windows\SystemTools.dll", false)]
    public void IsBasic_LeavesOutWhatOtherAddinsBring(string name, string location, bool expected) =>
        Assert.Equal(expected, ScriptReferences.IsBasic(name, location, @"C:\WINDOWS"));

    [Theory]
    [InlineData("CS0103", "The name 'Other' does not exist in the current context", "Other.Tools,Other")]
    [InlineData("CS0246", "The type or namespace name 'Other' could not be found", "Other.Tools,Other")]
    [InlineData("CS0012", "The type 'X' is defined in an assembly that is not referenced. You must add a reference to assembly 'Deep.Lib, Version=1.0.0.0'.", "Deep.Lib")]
    [InlineData("CS0103", "The name 'wallz' does not exist in the current context", "")] // a typo: no second try
    [InlineData("CS1002", "'Other' ; expected", "")]
    public void Wanted_OnlyAssembliesThatCanHoldTheName(string number, string text, string expected) =>
        Assert.Equal(expected, string.Join(",", ScriptReferences.Wanted(new[] { (number, text) }, new[] { "Other.Tools", "Other", "Others", "Deep.Lib" })));
}
