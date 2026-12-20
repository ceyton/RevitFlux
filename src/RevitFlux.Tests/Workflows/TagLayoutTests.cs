using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Execution;
using RevitFlux.Core.Tasks;
using RevitFlux.Core.Tools;
using RevitFlux.Core.Packages;
using RevitFlux.Core.Workflows;
using Xunit;

namespace RevitFlux.Tests.Workflows;

public class TagLayoutTests
{
    private static TagShape Tag(long id, double x, double y, params P2[] leader)
    {
        var tag = new TagShape { Id = id, Head = Rect2.Around(x, y, 400, 200) };
        if (leader.Length > 0) tag.Leaders.Add(new[] { new P2(x, y) }.Concat(leader).ToList());
        return tag;
    }

    [Fact]
    public void Straighten_MovesTheHeadOrTheElbow_NeverTheEnd()
    {
        var head = new P2(0, 300);
        var end = new P2(1000, 0);
        Assert.Equal((new P2(0, 0), new P2(500, 0)), TagLayout.Straighten("Horizontal", head, end));
        Assert.Equal((new P2(1000, 300), new P2(1000, 150)), TagLayout.Straighten("vertical", head, end));
        Assert.Equal((head, new P2(1000, 300)), TagLayout.Straighten("elbow", head, end));
        Assert.Null(TagLayout.Straighten("diagonal", head, end));
    }

    [Fact]
    public void Overlaps_FindsEachKind()
    {
        var tags = new List<TagShape>
        {
            Tag(1, 0, 0), Tag(2, 300, 0),                                            // heads
            Tag(3, 0, 1000, new P2(2000, 1000)), Tag(4, 1000, 1000),                 // 3's leader runs through 4
            Tag(5, 5000, 0, new P2(6000, 1000)), Tag(6, 6000, 0, new P2(5000, 1000)) // leaders cross
        };
        var doors = new List<Occupant> { new(9, "door", Rect2.Around(0, 0, 100, 100)) };

        var found = TagLayout.Overlaps(tags, doors).Select(o => $"{o.Kind} {o.Tag} {o.Other}").OrderBy(s => s);
        Assert.Equal(new[] { "head-door 1 9", "head-head 1 2", "leader-head 3 4", "leader-leader 5 6" }, found);

        Assert.Equal(new long[] { 1 }, TagLayout.Overlaps(tags, doors, new long[] { 2 }).Select(o => o.Tag));
    }

    [Fact]
    public void Overlaps_IgnoresTouchingAndSharedEnds()
    {
        var tags = new List<TagShape>
        {
            Tag(1, 0, 0), Tag(2, 400, 0),                                                // edges touch
            Tag(3, 0, 2000, new P2(1000, 3000)), Tag(4, 2000, 2000, new P2(1000, 3000)), // one end for both
            new() { Id = 5 }                                                             // not measured
        };
        Assert.Empty(TagLayout.Overlaps(tags, new List<Occupant>()));
        Assert.False(TagLayout.Touches(new Rect2(0, 0, 10, 10), new P2(-5, 10), new P2(15, 10)));
    }

    [Fact]
    public void EditTags_ReadsByDefault_AndDependsOnTheActiveView()
    {
        Assert.Equal(CallMode.Read, PreviewPolicy.Resolve("edit_tags", new JObject(), readOnlyTool: false).Mode);
        Assert.Equal(CallMode.Apply, PreviewPolicy.Resolve("edit_tags", JObject.Parse("{action:'set'}"), readOnlyTool: false).Mode);
        Assert.True(ActionContract.DependenciesOf("edit_tags", JObject.Parse("{action:'set'}")).HasFlag(ScopeDependency.View));
    }

    [Fact]
    public void TagElements_WorksThroughLinks_AndReportsBlankTags()
    {
        var src = File.ReadAllText(Path.GetFullPath(Path.Combine("..", "..", "..", "..", "RevitFlux.Tools", "Annotations", "TagElementsTool.cs")));
        Assert.Contains("CreateLinkReference(link)", src);
        Assert.Contains("new LinkElementId(link!.Id, element.Id)", src);
        Assert.Contains("toHost.OfPoint(point)", src);
        Assert.Contains("blankNote", src);
    }
}
