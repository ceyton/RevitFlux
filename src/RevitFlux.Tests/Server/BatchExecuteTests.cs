using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using RevitFlux.Server.Connection;
using RevitFlux.Server.Tools;
using Xunit;

namespace RevitFlux.Tests.Server;

public class BatchExecuteTests
{
    [Fact]
    public async Task CollectedCalls_AreRecorded_NotSent()
    {
        // A dead port: if the call were sent, it would come back as RevitNotConnected.
        var revit = new RevitConnectionManager(port: 1);
        var collected = new List<JObject>();
        RevitConnectionManager.Collect.Value = collected;
        try
        {
            var reply = await revit.ExecuteAsync("delete_element", new JObject { ["elementIds"] = new JArray(5) });
            Assert.True(reply["batched"]!.Value<bool>());
        }
        finally
        {
            RevitConnectionManager.Collect.Value = null;
        }
        var call = Assert.Single(collected);
        Assert.Equal("delete_element", call["method"]!.Value<string>());
        Assert.Equal(5, call["params"]!["elementIds"]![0]!.Value<int>());
    }

    [Fact]
    public async Task WithoutCollect_TheCallIsSent()
    {
        var reply = await new RevitConnectionManager(port: 1).ExecuteAsync("get_project_info", new JObject(), 2);
        Assert.Equal("RevitNotConnected", reply["error"]!["code"]!.Value<string>());
    }

    private static Tool Tool(Type type, string name)
    {
        var method = type.GetMethod(name, BindingFlags.Public | BindingFlags.Static)!;
        var services = new ServiceCollection().AddSingleton(new RevitConnectionManager()).BuildServiceProvider();
        return McpServerTool.Create(method, options: new McpServerToolCreateOptions { Services = services }).ProtocolTool;
    }

    private static Dictionary<string, JsonElement> Args(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    [Fact]
    public void PointLists_AreChecked_AsNestedArrays()
    {
        var tool = Tool(typeof(MepTools), nameof(MepTools.CreateMepCurves));
        Assert.Null(ArgumentCheck.Problems(tool, Args("""{"kind":"duct","points":[[0,0,3000],[5000,0,3000]]}""")));
        Assert.NotNull(ArgumentCheck.Problems(tool, Args("""{"kind":"duct","points":[0,0,3000]}""")));
        Assert.Contains("missing", ArgumentCheck.Problems(tool, Args("""{"kind":"duct"}""")));
    }

    [Fact]
    public void BatchTool_TakesCallsAndAtomic()
    {
        var tool = Tool(typeof(BatchTools), nameof(BatchTools.BatchExecute));
        Assert.Null(ArgumentCheck.Problems(tool, Args("""{"calls":[{"tool":"get_project_info"}],"atomic":true}""")));
        Assert.Contains("unknown 'atomik'", ArgumentCheck.Problems(tool, Args("""{"calls":[],"atomik":true}""")));
    }
}
