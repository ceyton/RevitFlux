using System;
using System.IO;
using RevitFlux.Core.Security;
using Xunit;

namespace RevitFlux.Tests.Security;

public class ScriptErrorTextTests
{
    private const string File = "rf_script.cs";

    private static string? Where(string file, int line) =>
        file.EndsWith(File, StringComparison.OrdinalIgnoreCase) ? "Line " + line : null;

    private static class Api
    {
        public static void SetThing(int value, Exception? inner = null) => throw new InvalidOperationException("", inner);
    }

    [Fact]
    public void Describe_NamesLineStatementCallAndCause()
    {
        Exception? caught = null;
        try { Script(); } catch (Exception ex) { caught = ex; }

        var text = ScriptErrorText.Describe(caught!, Where,
            f => Where(f, 1) == null ? null : "var a = 1;\nApi.SetThing(\n    2, cause);\nreturn a;");

        Assert.StartsWith("InvalidOperationException at Line 2 `Api.SetThing( 2, cause)` in Api.SetThing: ", text);
        Assert.Contains("(Revit gave no message)", text);
        Assert.EndsWith(" | Caused by ArgumentException: bad curve", text);
    }

    private static void Script()
    {
        var cause = new ArgumentException("bad curve");
#line 2 "rf_script.cs"
Api.SetThing(2, cause);
#line default
    }

    [Fact]
    public void Describe_WithoutLineInfo_ShowsTheTrace()
    {
        Exception? caught = null;
        try { Api.SetThing(1); } catch (Exception ex) { caught = ex; }
        Assert.Contains(" | at ", ScriptErrorText.Describe(caught!, (_, _) => null, _ => null));
    }

    [Theory]
    [InlineData("a(); b(\"x;y\", 1); c();", 1, 6, "b(\"x;y\", 1)")]
    [InlineData("var t = __scopes.Track(new Transaction(document, \"n\"));", 1, 1, "var t = new Transaction(document, \"n\")")]
    [InlineData("foreach (var e in list.Where(x => x.Ok)) { f(e); }", 1, 1, "foreach (var e in list.Where(x => x.Ok))")]
    [InlineData("one();", 5, 1, "")]
    public void Statement_IsTheOneAtThePosition(string code, int line, int column, string expected) =>
        Assert.Equal(expected, ScriptErrorText.Statement(code, line, column));

    [Fact]
    public void ImagesFolder_IsOneFolder_ForExportAndScripts()
    {
        string Read(params string[] parts) => System.IO.File.ReadAllText(Path.GetFullPath(
            Path.Combine("..", "..", "..", "..", "RevitFlux.Tools", Path.Combine(parts))));
        Assert.Contains("WorkFolders.Images", Read("Views", "ExportViewImageTool.cs"));
        var files = Read("CodeExecution", "ScriptFiles.cs");
        Assert.Contains("public string ImagesFolder", files);
        Assert.Contains("Under(full, WorkFolders.Temp)", files);
    }
}
