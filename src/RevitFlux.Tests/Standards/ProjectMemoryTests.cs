using RevitFlux.Core.Memory;
using Xunit;

namespace RevitFlux.Tests.Standards;

public class ProjectMemoryTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "rf-mem-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    [Fact]
    public void Key_IsStableFileSafeAndDiffersPerModel()
    {
        var a = ProjectMemory.Key("central:1234", "Tower: A/B");
        Assert.Equal(a, ProjectMemory.Key("central:1234", "Tower: A/B"));
        Assert.NotEqual(a, ProjectMemory.Key("central:9999", "Tower: A/B"));
        Assert.StartsWith("TowerAB-", a);
        Assert.Equal(-1, a.IndexOfAny(Path.GetInvalidFileNameChars()));
    }

    [Fact]
    public void Notes_AddFindRemove_SameTextIsNotDuplicated()
    {
        var memory = new ProjectMemory(_folder);
        var n1 = memory.Add("k", "Model", "Sheet numbers are A-### per discipline", new[] { "Sheets" });
        var n2 = memory.Add("k", "Model", "Fire doors carry EI30 or EI60");
        var again = memory.Add("k", "Model", "fire doors carry ei30 or ei60");
        Assert.Equal(n2.Id, again.Id);
        Assert.Equal(2, memory.Load("k").Notes.Count);
        Assert.Equal(n1.Id, Assert.Single(memory.Find("k", "sheets")).Id);   // tag match
        Assert.Equal(n2.Id, Assert.Single(memory.Find("k", "fire EI60")).Id);
        Assert.Empty(memory.Find("other", null));                            // other model: nothing
        Assert.True(memory.Remove("k", n1.Id));
        Assert.False(memory.Remove("k", n1.Id));
        Assert.Throws<ArgumentException>(() => memory.Add("k", "Model", "  "));
        Assert.Throws<ArgumentException>(() => memory.Add("k", "Model", new string('x', ProjectMemory.MaxNoteLength + 1)));
    }

    [Fact]
    public void Audits_KeepTheLast50()
    {
        var memory = new ProjectMemory(_folder);
        for (var i = 0; i < 60; i++)
            memory.RecordAudit("k", "Model", new AuditRecord { At = DateTime.Now, Standard = "s", Score = i, Findings = 1 });
        var audits = memory.Load("k").Audits;
        Assert.Equal(ProjectMemory.MaxAudits, audits.Count);
        Assert.Equal(10, audits[0].Score);
        Assert.Equal(59, audits[^1].Score);
    }

    [Fact]
    public void Load_ABrokenFileGivesAnEmptyMemory()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "k.json"), "{ not json");
        Assert.Empty(new ProjectMemory(_folder).Load("k").Notes);
    }

    [Fact]
    public void SessionKeys_StayInMemoryAndAreGoneWithTheSession()
    {
        var key = ProjectMemory.SessionPrefix + ProjectMemory.Key("unsaved:Project1", "Project1");
        var memory = new ProjectMemory(_folder);
        memory.Add(key, "Project1", "only for now");
        memory.RecordAudit(key, "Project1", new AuditRecord { Standard = "s", Score = 90 });
        Assert.Single(memory.Find(key, null));
        Assert.Single(memory.Load(key).Audits);
        Assert.False(Directory.Exists(_folder) && Directory.GetFiles(_folder).Length > 0);
        Assert.Empty(new ProjectMemory(_folder).Load(key).Notes);
    }
}
