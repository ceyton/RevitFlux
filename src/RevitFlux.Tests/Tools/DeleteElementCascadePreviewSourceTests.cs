using System.IO;
using Xunit;

namespace RevitFlux.Tests.Tools;

/// <summary>
/// Source-text assertions for the delete_element cascade preview. The old dryRun
/// branch listed only the explicitly requested ids: previewing a Level deletion
/// reported "1 element" while the real delete cascaded to ~90-100 dependent views
/// (audit 2026-06-11). The preview must probe the real cascade with the
/// full cascade, including what the commit's regeneration deletes.
/// </summary>
public class DeleteElementCascadePreviewSourceTests
{
    private static string ReadTool()
    {
        return File.ReadAllText(Path.GetFullPath(Path.Combine(
            "..", "..", "..", "..", "RevitFlux.Tools", "Elements", "DeleteElementTool.cs")));
    }

    [Fact]
    public void Probe_CommitsInsideARolledBackGroup_AndCountsDocumentChanged()
    {
        // Rolling back before Commit missed what regeneration deletes on commit (dimensions,
        // tags): the canopy project saw a dry run of N and a real delete of N+8.
        var src = ReadTool();
        Assert.Contains("new TransactionGroup(", src);
        Assert.Contains("GetDeletedElementIds()", src);
        Assert.Contains("group.RollBack()", src);
        Assert.Contains("tx.Commit()", src);
        var probeIdx = src.IndexOf("keep: false", System.StringComparison.Ordinal);
        var dryRunIdx = src.IndexOf("if (dryRun)", System.StringComparison.Ordinal);
        var realIdx = src.IndexOf("keep: true", System.StringComparison.Ordinal);
        Assert.True(probeIdx >= 0 && probeIdx < dryRunIdx && dryRunIdx < realIdx,
            "the cascade probe runs before the dryRun return and before the real delete");
    }

    [Fact]
    public void Result_ListsDependentsAndSaysWhenTheListIsCut()
    {
        var src = ReadTool();
        Assert.Contains("dependentCount", src);
        Assert.Contains("totalWouldDelete", src);
        Assert.Contains("dependentsListed", src);
        Assert.Contains("unexpected", src);
    }
}
