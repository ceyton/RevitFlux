using Newtonsoft.Json;
using RevitFlux.Core.Memory;
using RevitFlux.Core.Security;
using RevitFlux.Core.Standards;
using RevitFlux.Core.Storage;
using Xunit;

namespace RevitFlux.Tests.Memory;

/// <summary>Milestone 3: storage that survives crashes, damage and two Revits; identities that
/// keep a model's memory and never give it to a copy.</summary>
public class StorageAndIdentityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rf-m3-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private sealed class Box { public int N { get; set; } public string? Text { get; set; } }

    // ---- AtomicFile

    [Fact]
    public void Write_KeepsThePreviousVersionAsBackup()
    {
        var f = Path.Combine(_dir, "a.json");
        AtomicFile.Write(f, new Box { N = 1 });
        AtomicFile.Write(f, new Box { N = 2 });
        Assert.Equal(2, AtomicFile.Read<Box>(f)!.N);
        Assert.Equal(1, JsonConvert.DeserializeObject<Box>(File.ReadAllText(f + ".bak"))!.N);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void DamagedFile_IsSetAside_AndTheBackupUsed_NeverSilentlyEmptied()
    {
        var f = Path.Combine(_dir, "a.json");
        AtomicFile.Write(f, new Box { N = 1 });
        AtomicFile.Write(f, new Box { N = 2 });
        File.WriteAllText(f, "{ \"N\": 3, torn");
        var read = AtomicFile.Read<Box>(f, out var problem);
        Assert.Equal(1, read!.N); // the previous good version
        Assert.Contains("damaged", problem);
        Assert.Single(Directory.GetFiles(_dir, "a.json.corrupt-*")); // kept for inspection
        Assert.Contains("torn", File.ReadAllText(Directory.GetFiles(_dir, "a.json.corrupt-*")[0]));
    }

    [Fact]
    public void MissingFile_WithABackup_IsRestored()
    {
        var f = Path.Combine(_dir, "a.json");
        AtomicFile.Write(f, new Box { N = 1 });
        AtomicFile.Write(f, new Box { N = 2 });
        File.Delete(f); // a crash between the two renames
        Assert.Equal(1, AtomicFile.Read<Box>(f, out var problem)!.N);
        Assert.Contains("backup", problem);
    }

    [Fact]
    public void Update_FromManyThreads_LosesNothing()
    {
        var f = Path.Combine(_dir, "count.json");
        Parallel.For(0, 40, _ => AtomicFile.Update<Box>(f, b => { b ??= new Box(); b.N++; return b; }));
        Assert.Equal(40, AtomicFile.Read<Box>(f)!.N);
    }

    [Fact]
    public void Stores_HonourRevitFluxHome()
    {
        Assert.Equal(Path.Combine(CortexSettings.HomeFolder, "projects"), ProjectMemory.DefaultFolder);
        Assert.Equal(Path.Combine(CortexSettings.HomeFolder, "projects"), ProjectMemory.Default().Folder);
        Assert.Equal(Path.Combine(CortexSettings.HomeFolder, "standards"), StandardStore.Default().Folder);
    }

    // ---- ProjectMemory migration and files

    private sealed class SchemaOneReader
    {
        [JsonProperty("notes")] public List<ProjectNote> Notes { get; set; } = new();
        [JsonProperty("audits")] public List<AuditRecord> Audits { get; set; } = new();
    }

    [Fact]
    public void SchemaOneFile_Migrates_KeepsACopy_AndOlderReadersStillReadIt()
    {
        Directory.CreateDirectory(_dir);
        var key = ProjectMemory.Key("path:c:\\jobs\\a.rvt", "a");
        var file = Path.Combine(_dir, key + ".json");
        File.WriteAllText(file, "{\"title\":\"a\",\"nextId\":2,\"notes\":[{\"id\":1,\"text\":\"Grid A is the datum\",\"at\":\"2026-11-01T10:00:00\"}],\"audits\":[{\"at\":\"2026-11-02T10:00:00\",\"standard\":\"s\",\"score\":80,\"findings\":3}]}");
        var memory = new ProjectMemory(_dir);
        memory.Add(key, "a", "Sheets start at A100");
        var data = memory.Load(key);
        Assert.Equal(ProjectMemoryData.CurrentSchema, data.Schema);
        Assert.Equal(2, data.Notes.Count);
        Assert.Single(data.Audits);
        Assert.True(File.Exists(file + ".v1")); // the original, for a rollback
        Assert.Contains("Grid A", File.ReadAllText(file + ".v1"));
        var old = JsonConvert.DeserializeObject<SchemaOneReader>(File.ReadAllText(file))!;
        Assert.Equal(2, old.Notes.Count);
    }

    [Fact]
    public void AModelsMemory_IsFoundByIdentity_WhateverItsTitle()
    {
        var memory = new ProjectMemory(_dir);
        memory.Add(ProjectMemory.Key("central:7f3c", "Tower_jdoe"), "Tower_jdoe", "Use the office title block");
        // Another local file of the same central model, another name.
        Assert.Single(memory.Load(ProjectMemory.Key("central:7f3c", "Tower_asmith")).Notes);
    }

    [Fact]
    public void FilesOfOneModelUnderOldTitles_AreMergedOnce()
    {
        Directory.CreateDirectory(_dir);
        var a = ProjectMemory.Key("central:g1", "Tower_jdoe");
        var b = ProjectMemory.Key("central:g1", "Tower_asmith");
        var memory = new ProjectMemory(_dir);
        memory.Add(a, "Tower_jdoe", "note one");
        File.Copy(Path.Combine(_dir, a + ".json"), Path.Combine(_dir, b + ".json"));
        var other = JsonConvert.DeserializeObject<ProjectMemoryData>(File.ReadAllText(Path.Combine(_dir, b + ".json")))!;
        other.Notes[0].Text = "note two";
        File.WriteAllText(Path.Combine(_dir, b + ".json"), JsonConvert.SerializeObject(other));
        var notes = memory.Load(a).Notes.Select(n => n.Text).OrderBy(t => t).ToList();
        Assert.Equal(new[] { "note one", "note two" }, notes);
        Assert.Single(Directory.GetFiles(_dir, "*.json.merged"));
    }

    [Fact]
    public void DamagedMemory_IsNotOverwrittenWithAnEmptyOne()
    {
        var memory = new ProjectMemory(_dir);
        var key = ProjectMemory.Key("path:c:\\a.rvt", "a");
        memory.Add(key, "a", "first");
        memory.Add(key, "a", "second");
        File.WriteAllText(Path.Combine(_dir, key + ".json"), "{ broken");
        var data = memory.Load(key, out var problem);
        Assert.NotNull(problem);
        Assert.Single(data.Notes); // the version before "second"
        memory.Add(key, "a", "third");
        Assert.Equal(2, memory.Load(key).Notes.Count);
        Assert.Single(Directory.GetFiles(_dir, "*.corrupt-*"));
    }

    [Fact]
    public void SessionMemory_DropsOnClose_AndMovesOnFirstSave()
    {
        var memory = new ProjectMemory(_dir);
        memory.Add("~doc-1", "Project1", "closed soon");
        memory.DropSession("~doc-1");
        Assert.Empty(memory.Load("~doc-1").Notes);

        memory.Add("~doc-2", "Project2", "kept after saving");
        var key = ProjectMemory.Key("path:c:\\jobs\\new.rvt", "new");
        memory.MoveSession("~doc-2", key, "new");
        Assert.Single(memory.Load(key).Notes);
        Assert.False(memory.Exists("~doc-2"));
    }

    [Fact]
    public void FirstSave_FinsPackagesAndIssues_FollowTheModel_AndNothingIsOverwritten()
    {
        string In(string n) => Path.Combine(_dir, n);
        var fins = new RevitFlux.Core.Facades.FacadeStore(In("facades"));
        var packages = new RevitFlux.Core.Packages.PackageStore(In("packages"));
        var issues = new RevitFlux.Core.Monitors.IssueStore(In("monitors"));
        fins.Update("~doc-7", "wall-1", s => s.Version = 3);
        fins.Update("~doc-7", "wall-2", s => s.Version = 4);
        fins.Update("~doc-8", "wall-1", s => s.Version = 9);
        packages.UpdateLedger("~doc-7", l => l.Protected["room"] = "issued");
        issues.Update("~doc-7", _ => { });

        FirstSave.Follow("doc-7", "~doc-7", _dir); // still unsaved: nothing moves
        Assert.Equal(3, fins.Load("~doc-7", "wall-1").Version);

        FirstSave.Follow("doc-7", "tower-1", _dir);
        Assert.Equal(3, fins.Load("tower-1", "wall-1").Version);
        Assert.Equal("tower-1", fins.Load("tower-1", "wall-2").Model);
        Assert.Equal(0, fins.Load("~doc-7", "wall-1").Version);
        Assert.Equal(9, fins.Load("~doc-8", "wall-1").Version);
        Assert.Equal("issued", packages.Ledger("tower-1").Protected["room"]);
        Assert.Single(Directory.GetFiles(In("monitors"), "book-*.json"));

        // A record already kept for the saved model wins.
        fins.Update("tower-2", "wall-1", s => s.Version = 1);
        FirstSave.Follow("doc-8", "tower-2", _dir);
        Assert.Equal(1, fins.Load("tower-2", "wall-1").Version);
    }

    [Fact]
    public void Adopt_BringsNotesAndRules_ButNotTheirApproval()
    {
        var memory = new ProjectMemory(_dir);
        var from = ProjectMemory.Key("path:c:\\a.rvt", "a");
        var to = ProjectMemory.Key("path:c:\\a copy.rvt", "a copy");
        memory.Add(from, "a", "Grid A is the datum");
        memory.Update(from, d => d.Decisions.Add(new Decision { Id = d.NextDecision++, Topic = "door tag", Value = "small", Approved = true, At = DateTime.Now }));
        Assert.Equal(2, memory.Adopt(from, to, "a"));
        var d = memory.Load(to).Decisions.Single();
        Assert.False(d.Approved);
        Assert.Contains("adopted from \"a\"", d.Reason);
    }

    // ---- Identity

    private ProjectIdentityRegistry Registry() => new ProjectIdentityRegistry(_dir);

    [Fact]
    public void TwoUnsavedModels_WithTheSameTitle_NeverShare()
    {
        var a = Registry().Resolve(new ModelFacts { DocumentToken = "doc-1-aa", Title = "Project1" });
        var b = Registry().Resolve(new ModelFacts { DocumentToken = "doc-2-bb", Title = "Project1" });
        Assert.NotEqual(a.Key, b.Key);
        Assert.True(a.IsSession && b.IsSession);
        Assert.False(File.Exists(Path.Combine(_dir, "identities.json")));
    }

    [Fact]
    public void LocalFilesOfOneCentral_ShareOneKey_AndTheTitleFollows()
    {
        var a = Registry().Resolve(new ModelFacts { DocumentToken = "d1", Title = "Tower_jdoe", Path = @"c:\local\Tower_jdoe.rvt", IsWorkshared = true, CentralGuid = "7F3C0000-0000-0000-0000-000000000001", CreationGuid = "c1" });
        var b = Registry().Resolve(new ModelFacts { DocumentToken = "d2", Title = "Tower_asmith", Path = @"c:\local\Tower_asmith.rvt", IsWorkshared = true, CentralGuid = "7f3c0000-0000-0000-0000-000000000001", CreationGuid = "c1" });
        Assert.Equal(a.Key, b.Key);
        Assert.Equal(IdentityStatus.Known, b.Status);
        Assert.Equal("Tower_asmith", Registry().Find(a.Key)!.Title);
    }

    [Fact]
    public void SaveAsCopy_StartsEmpty_AndSaysWhatItCopies()
    {
        var original = Registry().Resolve(new ModelFacts { DocumentToken = "d1", Title = "Hotel", Path = @"c:\jobs\Hotel.rvt", CreationGuid = "11111111-aaaa" });
        var copy = Registry().Resolve(new ModelFacts { DocumentToken = "d2", Title = "Hotel option B", Path = @"c:\jobs\Hotel option B.rvt", CreationGuid = "11111111-AAAA" });
        Assert.Equal(IdentityStatus.Copy, copy.Status);
        Assert.Equal(original.Key, copy.CopyOfKey);
        Assert.NotEqual(original.Key, copy.Key);
        Assert.Contains("copy of \"Hotel\"", copy.Note);
        // Seen again: known, still not the original.
        var again = Registry().Resolve(new ModelFacts { DocumentToken = "d3", Title = "Hotel option B", Path = @"c:\jobs\Hotel option B.rvt", CreationGuid = "11111111-aaaa" });
        Assert.Equal(copy.Key, again.Key);
        Assert.Equal(IdentityStatus.Known, again.Status);
    }

    [Fact]
    public void AnotherModelAtAKnownPath_DoesNotGetItsMemory()
    {
        var first = Registry().Resolve(new ModelFacts { DocumentToken = "d1", Title = "Office", Path = @"c:\jobs\Office.rvt", CreationGuid = "aaaaaaaa-1111" });
        var other = Registry().Resolve(new ModelFacts { DocumentToken = "d2", Title = "Office", Path = @"c:\jobs\Office.rvt", CreationGuid = "bbbbbbbb-2222" });
        Assert.Equal(IdentityStatus.PathReused, other.Status);
        Assert.NotEqual(first.Key, other.Key);
        // The original, opened again, is still itself.
        Assert.Equal(first.Key, Registry().Resolve(new ModelFacts { DocumentToken = "d3", Title = "Office", Path = @"c:\jobs\Office.rvt", CreationGuid = "aaaaaaaa-1111" }).Key);
    }

    [Fact]
    public void FirstSave_MovesTheSessionMemory()
    {
        var r = Registry().Resolve(new ModelFacts { DocumentToken = "doc-5-xx", Title = "Villa", Path = @"c:\jobs\Villa.rvt", CreationGuid = "cccc" },
            key => key == "~doc-5-xx");
        Assert.Equal(IdentityStatus.FirstSave, r.Status);
        Assert.Equal("~doc-5-xx", r.FromSessionKey);
    }

    [Fact]
    public void Cloud_BeforeCentral_BeforePath_AndDetachedIsNotTheCentral()
    {
        Assert.Equal(IdentityKind.Cloud, ProjectIdentityRegistry.IdentityOf(new ModelFacts { CloudProjectGuid = "P", CloudModelGuid = "M", IsWorkshared = true, CentralGuid = "g", Path = "x" }).Kind);
        Assert.Equal(IdentityKind.Central, ProjectIdentityRegistry.IdentityOf(new ModelFacts { IsWorkshared = true, CentralGuid = "g", Path = "x" }).Kind);
        Assert.Equal(IdentityKind.Unsaved, ProjectIdentityRegistry.IdentityOf(new ModelFacts { IsWorkshared = true, IsDetached = true, CentralGuid = "g", DocumentToken = "t" }).Kind);
        Assert.Equal(IdentityKind.Path, ProjectIdentityRegistry.IdentityOf(new ModelFacts { IsWorkshared = true, IsDetached = true, CentralGuid = "g", Path = @"c:\d.rvt" }).Kind);
    }

    [Fact]
    public void ExistingMemory_KeepsItsKey_AfterTheUpgrade()
    {
        // Before milestone 3: identity "path:" + lower-case path, and "central:" + GUID.
        var path = @"C:\Jobs\Hotel.rvt";
        var before = ProjectMemory.Key("path:" + path.ToLowerInvariant(), "Hotel");
        var now = Registry().Resolve(new ModelFacts { DocumentToken = "d", Title = "Hotel", Path = path });
        Assert.Equal(before, now.Key);
    }

    [Fact]
    public void Revit2023_WithoutCreationGuid_StillKnowsItsModelByPath()
    {
        var a = Registry().Resolve(new ModelFacts { DocumentToken = "d1", Title = "A", Path = @"c:\a.rvt" });
        var b = Registry().Resolve(new ModelFacts { DocumentToken = "d2", Title = "A", Path = @"c:\a.rvt" });
        Assert.Equal(a.Key, b.Key);
        Assert.Equal(IdentityStatus.Known, b.Status);
    }
}
