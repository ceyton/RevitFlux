using System;
using Newtonsoft.Json.Linq;
using RevitFlux.Tools.Utilities;
using Xunit;

namespace RevitFlux.Tests.Tools;

public class CreationReplyTests
{
    private static JArray Specs(params string[] kinds)
    {
        var specs = new JArray();
        foreach (var k in kinds) specs.Add(new JObject { ["kind"] = k });
        return specs;
    }

    private static void Create(JObject spec, System.Collections.Generic.List<long> ids, System.Collections.Generic.List<string> notes)
    {
        switch (spec["kind"]!.ToString())
        {
            case "good": ids.Add(100 + ids.Count); break;
            case "refused": notes.Add("no such category"); break;
            case "rolledBack": ids.Add(999); throw new InvalidOperationException("Revit rolled back the transaction");
        }
    }

    [Fact]
    public void NothingMade_IsAFailure_WithTheReasons()
    {
        var result = CreationReply.Run(Specs("refused", "rolledBack"), Create);
        Assert.False(result.Success);
        Assert.Contains("no such category", result.Error!.Message);
        Assert.Contains("rolled back", result.Error.Message);
        Assert.False(CreationReply.Run(new JArray(), Create).Success);
    }

    [Fact]
    public void SomeMade_IsPartial_AndARolledBackElementIsNotListed()
    {
        var reply = JObject.FromObject(CreationReply.Run(Specs("good", "rolledBack", "refused", "good"), Create).Data!);
        Assert.Equal(new long[] { 100, 101 }, reply["createdElementIds"]!.ToObject<long[]>());
        Assert.False(reply["success"]!.Value<bool>());
        Assert.Equal("partial", reply["outcome"]);
        Assert.Equal(2, reply["failedCount"]);
    }

    [Fact]
    public void AllMade_SaysOnlyTheIds()
    {
        var reply = (JObject)CreationReply.Run(Specs("good"), Create).Data!;
        Assert.Equal("createdElementIds", Assert.Single(reply.Properties()).Name);
    }
}
