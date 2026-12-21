using RevitFlux.Core.Security;
using Xunit;

namespace RevitFlux.Tests.Security;

public class ScriptReferencesTests
{
    [Theory]
    [InlineData("RevitAPI", @"C:\Program Files\Autodesk\Revit 2024\RevitAPI.dll", true)]
    [InlineData("RevitFlux.Core", @"C:\addins\RevitFlux.Core.dll", true)]
    [InlineData("System.Core", @"C:\Windows\Microsoft.Net\assembly\GAC_MSIL\System.Core.dll", true)]
    [InlineData("System.Memory", @"C:\addins\Other\System.Memory.dll", false)] // another add-in's copy
    [InlineData("OtherAddin", @"C:\addins\Other\OtherAddin.dll", false)]
    [InlineData("SystemTools", @"C:\Windows\SystemTools.dll", false)]
    public void IsBasic_LeavesOutWhatOtherAddinsBring(string name, string location, bool expected) =>
        Assert.Equal(expected, ScriptReferences.IsBasic(name, location, @"C:\WINDOWS"));

    [Theory]
    [InlineData("CS0246", true)]  // unknown type: maybe in an assembly left out
    [InlineData("CS1002", false)] // a missing semicolon stays one, however many references
    public void MayNeedMore_OnlyForNamesThatAreNotFound(string error, bool expected) =>
        Assert.Equal(expected, ScriptReferences.MayNeedMore(new[] { error }));

    [Fact]
    public void MayNeedMore_NoErrors_No() => Assert.False(ScriptReferences.MayNeedMore(new string[0]));
}
