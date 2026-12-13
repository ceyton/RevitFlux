using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RevitFlux.Server.Connection;
using RevitFlux.Server.Tools;
using Xunit;

namespace RevitFlux.Tests.Server;

public class ArgumentCheckTests
{
    private static Tool DeleteElement()
    {
        var method = typeof(ProjectTools).GetMethod(nameof(ProjectTools.DeleteElement), BindingFlags.Public | BindingFlags.Static)!;
        var services = new ServiceCollection().AddSingleton(new RevitConnectionManager()).BuildServiceProvider();
        return McpServerTool.Create(method, options: new McpServerToolCreateOptions { Services = services }).ProtocolTool;
    }

    private static Dictionary<string, JsonElement> Args(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    [Fact]
    public void FittingArguments_Pass()
    {
        Assert.Null(ArgumentCheck.Problems(DeleteElement(), Args("""{"elementIds":[1,2],"dryRun":false}""")));
        Assert.Null(ArgumentCheck.Problems(DeleteElement(), Args("""{"elementIds":["12"]}""")));
    }

    [Fact]
    public void MisspelledSafetyFlag_IsRefused_WithTheLikelyName()
    {
        var problems = ArgumentCheck.Problems(DeleteElement(), Args("""{"elementIds":[1],"dryrun":false}"""));
        Assert.NotNull(problems);
        Assert.Contains("unknown 'dryrun' (did you mean 'dryRun'?)", problems);
        Assert.Contains("nothing was run", problems);
    }

    [Fact]
    public void MissingAndWrongTypes_AreNamed()
    {
        var problems = ArgumentCheck.Problems(DeleteElement(), Args("""{"dryRun":"yes"}"""))!;
        Assert.Contains("missing 'elementIds'", problems);
        Assert.Contains("'dryRun' must be boolean, got a string", problems);

        problems = ArgumentCheck.Problems(DeleteElement(), Args("""{"elementIds":["wall"]}"""))!;
        Assert.Contains("'elementIds' must be array, got an array with a string", problems);
    }

    [Theory]
    [InlineData("dryrun", "dryRun")]
    [InlineData("elementId", "elementIds")]
    [InlineData("elemntIds", "elementIds")]
    [InlineData("view", null)]
    public void Closest_FindsTypos_Only(string given, string? expected) =>
        Assert.Equal(expected, ArgumentCheck.Closest(given, new[] { "dryRun", "elementIds", "categories" }));
}
