using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Tools;
using Xunit;

namespace RevitFlux.Tests.Tools;

/// <summary>The effect catalog covers every tool and agrees with what the tools declare.</summary>
public class EffectCatalogTests
{
    /// <summary>Name and [ToolSafety(readOnly)] of every tool, read from source: no Revit needed.</summary>
    private static List<(string name, bool readOnly)> ToolsInSource()
    {
        var root = Path.GetFullPath(Path.Combine("..", "..", "..", ".."));
        var found = new List<(string, bool)>();
        foreach (var project in new[] { "RevitFlux.Tools", "RevitFlux.Plugin" })
            foreach (var file in Directory.GetFiles(Path.Combine(root, project), "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")) continue;
                var text = File.ReadAllText(file);
                foreach (Match c in Regex.Matches(text, @"\[ToolSafety\((true|false)[^)]*\)\][\s\S]*?string\s+Name\s*=>\s*""(\w+)"""))
                    found.Add((c.Groups[2].Value, c.Groups[1].Value == "true"));
            }
        return found;
    }

    [Fact]
    public void EveryTool_IsClassified_AndNothingElseIs()
    {
        var tools = ToolsInSource().Select(t => t.name).ToList();
        Assert.True(tools.Count > 150, $"only {tools.Count} tools found in source");
        Assert.Equal(new string[0], tools.Where(t => !EffectCatalog.Knows(t)).OrderBy(t => t));
        Assert.Equal(new string[0], EffectCatalog.Names.Except(tools).OrderBy(t => t));
    }

    [Fact]
    public void ToolsDeclaredReadOnly_ChangeNoModel_AndTheOthersCanChangeSomething()
    {
        foreach (var (name, readOnly) in ToolsInSource())
        {
            if (readOnly) Assert.True((EffectCatalog.Of(name) & ToolEffects.Model) == 0, $"{name} is declared read-only but classified as changing the model");
            else Assert.False(EffectCatalog.OnlyReads(name), $"{name} is not declared read-only but classified as reading");
        }
    }

    [Theory]
    [InlineData("batch_export")]
    [InlineData("export_schedule")]
    [InlineData("export_to_excel")]
    [InlineData("export_view_image")]
    public void Exports_WriteFiles_AndAreNotReads(string tool)
    {
        Assert.True(EffectCatalog.Of(tool).HasFlag(ToolEffects.WriteFile));
        Assert.False(EffectCatalog.OnlyReads(tool));
    }

    [Theory]
    [InlineData("decisions")]
    [InlineData("corrections")]
    [InlineData("delegation")]
    [InlineData("monitors")]
    public void ToolsThatKeepRulesOrApprovals_AreNotReads(string tool) => Assert.False(EffectCatalog.OnlyReads(tool));

    [Theory]
    [InlineData("operate_element", "{\"action\":\"select\"}", ToolEffects.View)]
    [InlineData("operate_element", "{\"data\":{\"action\":\"delete\"}}", ToolEffects.Delete)]
    [InlineData("create_level", "{\"action\":\"delete\"}", ToolEffects.Delete)]
    [InlineData("create_level", "{}", ToolEffects.Create)]
    [InlineData("families", "{}", ToolEffects.Read)]
    [InlineData("tag_elements", "{\"exampleTagId\":5}", ToolEffects.Create)]
    public void Effects_FollowTheAction(string tool, string args, ToolEffects expected) =>
        Assert.Equal(expected, EffectCatalog.Of(tool, JObject.Parse(args)));

    [Fact]
    public void UnknownActionOrTool_CountsAsTheWorst()
    {
        Assert.Equal(EffectCatalog.Of("operate_element"), EffectCatalog.Of("operate_element", JObject.Parse("{\"action\":\"new_thing\"}")));
        Assert.Equal(ToolEffects.Everything, EffectCatalog.Of("no_such_tool", new JObject()));
        Assert.False(EffectCatalog.OnlyReads("no_such_tool"));
        Assert.False(EffectCatalog.OnlyReads(null));
    }

    [Fact]
    public void AnActionBesideData_CannotHideTheOneTheToolRuns()
    {
        var args = JObject.Parse("{\"action\":\"select\",\"data\":{\"action\":\"delete\",\"elementIds\":[1]}}");
        Assert.Equal("delete", PreviewPolicy.ActionOf("operate_element", args));
        Assert.Equal(ToolEffects.Delete, EffectCatalog.Of("operate_element", args));
        Assert.Equal(CallMode.Apply, PreviewPolicy.Resolve("operate_element", args, readOnlyTool: false).Mode);
        // Tools without a "data" wrapper ignore it, so it must not decide for them either.
        Assert.Equal(ToolEffects.Delete, EffectCatalog.Of("create_level", JObject.Parse("{\"action\":\"delete\",\"data\":{\"action\":\"create\"}}")));
        Assert.Equal("create", PreviewPolicy.ActionOf("create_level", JObject.Parse("{\"data\":{\"action\":\"delete\"}}")));
    }
}
