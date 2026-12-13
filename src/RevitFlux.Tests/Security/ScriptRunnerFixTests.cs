using RevitFlux.Core.Security;
using RevitFlux.Core.Tools;
using RevitFlux.Plugin.Threading;
using Xunit;

namespace RevitFlux.Tests.Security;

/// <summary>Canopy-project fixes: sandbox false positives (C1/C2), scope tracking (A1/A3),
/// auto transaction mode (C6) and the journal dialog probe (A4).</summary>
public class ScriptRunnerFixTests
{
    [Theory]
    [InlineData("var n = e.GetType().Name + \" x\";")]
    [InlineData("names.Add(e.GetType().Name);")]
    [InlineData("if (f.GetType() == typeof(PlanarFace)) n++;")]
    [InlineData("var f = vs.Definition.GetField(i); names.Add(f.GetName());")]
    [InlineData("var p = System.IO.Path.Combine(a, \"b.png\");")]
    [InlineData("var s = \"RevitFlux test\";")]
    public void FalsePositives_AreAllowed(string code) => Assert.Null(CodeSandboxV2.Validate(code));

    [Theory]
    [InlineData("var t = asm.GetType(\"System.IO.File\");")]
    [InlineData("var f = t.GetField(\"_secret\");")]
    [InlineData("var f = typeof(Foo).GetField(n);")]
    [InlineData("var f = x.GetType().GetField(n);")]
    [InlineData("var b = BindingFlags.NonPublic;")]
    [InlineData("System.IO.File.ReadAllText(p);")]
    [InlineData("var x = RevitFlux.Core.Security.CortexSettings.Load();")]
    public void RealEscapes_StayBlocked(string code) => Assert.NotNull(CodeSandboxV2.Validate(code));

    [Fact]
    public void TrackScopes_WrapsCreationsAndKeepsLines()
    {
        var code = "using (var t = new Transaction(document, \"a (b)\"))\n{ var s = new SubTransaction(document); }\nvar e = new SketchEditScope(document, \"x\");";
        var rewritten = ScriptRewriter.TrackScopes(code);
        Assert.Contains("__scopes.Track(new Transaction(document, \"a (b)\"))", rewritten);
        Assert.Contains("__scopes.Track(new SubTransaction(document))", rewritten);
        Assert.Contains("__scopes.Track(new SketchEditScope(document, \"x\"))", rewritten);
        Assert.Equal(code.Split('\n').Length, rewritten.Split('\n').Length);
    }

    [Fact]
    public void TrackScopes_IgnoresStringsAndComments()
    {
        var code = "// new Transaction(x)\nvar s = \"new Transaction(\";";
        Assert.Equal(code, ScriptRewriter.TrackScopes(code));
    }

    [Theory]
    [InlineData("var x = 1;", ScriptTransactionMode.Auto, null)]
    [InlineData("using (var t = new Transaction(document, \"a\")) { }", ScriptTransactionMode.Group, "group")]
    [InlineData("var s = new SketchEditScope(document, \"a\");", ScriptTransactionMode.Manual, "manual")]
    public void Auto_PicksAWorkingMode(string code, ScriptTransactionMode expected, string? note)
    {
        var mode = ScriptRewriter.ResolveAuto(ScriptTransactionMode.Auto, code, out var n);
        Assert.Equal(expected, mode);
        if (note == null) Assert.Null(n); else Assert.StartsWith(note, n);
        Assert.Equal(ScriptTransactionMode.Manual, ScriptRewriter.ResolveAuto(ScriptTransactionMode.Manual, code, out _));
    }

    [Fact]
    public void JournalProbe_FindsUnansweredDialogOnly()
    {
        var answered = "' 0:< TaskDialog \"About to load family\"\n Jrn.Data \"TaskDialogResult\" , \"About to load family\" , \"Yes\"\n";
        Assert.Null(JournalProbe.OpenDialogIn(answered));
        Assert.Equal("Save changes?", JournalProbe.OpenDialogIn(answered + "' 0:< TaskDialog \"Save changes?\"\n"));
    }
}
