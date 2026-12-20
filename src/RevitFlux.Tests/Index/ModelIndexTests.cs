using System.Diagnostics;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Index;
using RevitFlux.Core.Memory;
using Xunit;
using Xunit.Abstractions;

namespace RevitFlux.Tests.Index;

/// <summary>Milestone 3: the lazy model index, its incremental updates and evidence paths, on a
/// synthetic model (no Revit).</summary>
public class ModelIndexTests
{
    private readonly ITestOutputHelper _out;
    public ModelIndexTests(ITestOutputHelper output) => _out = output;

    private const long Doors = -2000023, Walls = -2000011, Tags = -2000220, Rooms = -2000160;

    /// <summary>A model as a dictionary; reads return copies, like Revit returns fresh wrappers.</summary>
    private sealed class FakeModel : IIndexReader
    {
        public Dictionary<long, IndexNode> Elements { get; } = new();
        public Func<long, double>? Cost { get; set; }
        public double ClockMs { get; set; }
        public HashSet<long> Throws { get; } = new();
        public int Reads { get; private set; }

        public IEnumerable<long> AllIds() => Elements.Keys.ToList();

        public IndexNode? Read(long id)
        {
            Reads++;
            ClockMs += Cost?.Invoke(id) ?? 0;
            if (Throws.Contains(id)) throw new InvalidOperationException("API failed");
            if (!Elements.TryGetValue(id, out var e)) return null;
            return new IndexNode { Id = e.Id, UniqueId = e.UniqueId, Kind = e.Kind, Category = e.Category, CategoryId = e.CategoryId, Name = e.Name, Out = e.Out.ToList() };
        }

        public IndexNode Add(long id, string kind, string? category, long? categoryId, string? name, params (long, Relation)[] refs)
        {
            var n = new IndexNode { Id = id, UniqueId = "uid-" + id, Kind = kind, Category = category, CategoryId = categoryId, Name = name, Out = refs.ToList() };
            Elements[id] = n;
            return n;
        }
    }

    /// <summary>
    /// Level 1; wall 20 bounds room 500; door 3003 (hosted by the wall, opens into the room) has
    /// tag 4001 drawn in plan 600 (template 650), placed on sheet 800 by viewport 700; door 3004
    /// with tag 4002 in the same plan; schedule 900 lists doors.
    /// </summary>
    private static FakeModel Building()
    {
        var m = new FakeModel();
        m.Add(1, "Level", "Levels", -2000240, "Level 1");
        m.Add(10, "FamilySymbol", "Doors type", Doors, "Single 900");
        m.Add(20, "Wall", "Walls", Walls, "Basic 200", (1, Relation.OnLevel));
        m.Add(500, "Room", "Rooms", Rooms, "Office", (1, Relation.OnLevel), (20, Relation.BoundedBy));
        m.Add(3003, "FamilyInstance", "Doors", Doors, "Single 900", (10, Relation.OfType), (1, Relation.OnLevel), (20, Relation.HostedBy), (500, Relation.OpensInto));
        m.Add(3004, "FamilyInstance", "Doors", Doors, "Single 900", (10, Relation.OfType), (1, Relation.OnLevel), (20, Relation.HostedBy));
        m.Add(650, "ViewPlan", "Views", -2000279, "Plan template");
        m.Add(600, "ViewPlan", "Views", -2000279, "Level 1 - Doors", (1, Relation.OnLevel), (650, Relation.UsesTemplate));
        m.Add(4001, "IndependentTag", "Door Tags", Tags, null, (3003, Relation.Tags), (600, Relation.DrawnIn));
        m.Add(4002, "IndependentTag", "Door Tags", Tags, null, (3004, Relation.Tags), (600, Relation.DrawnIn));
        m.Add(800, "ViewSheet", "Sheets", -2003100, "A101");
        m.Add(700, "Viewport", "Viewports", -2000510, null, (600, Relation.Shows), (800, Relation.DrawnIn));
        m.Add(900, "ViewSchedule", "Schedules", -2000573, "Door Schedule", (Doors, Relation.Schedules));
        return m;
    }

    private static ModelIndex Built(FakeModel m)
    {
        var index = new ModelIndex();
        var r = IndexRefresher.Run(index, m, TimeSpan.FromSeconds(10));
        Assert.True(r.Started);
        Assert.True(index.Complete, IndexQueries.Status(index).ToString());
        return index;
    }

    // ---- Evidence paths

    [Fact]
    public void Why_DoorToSheet_IsAVerifiedChain()
    {
        var index = Built(Building());
        var path = IndexQueries.Why(index, 3003, 800)!;
        Assert.Equal(Evidence.Verified, path.Evidence);
        var text = path.Steps.Select(s => s.Text(index)).ToList();
        Assert.Equal(new[]
        {
            "Door Tags [4001] tags Doors 'Single 900' [3003]",
            "Door Tags [4001] is drawn in Views 'Level 1 - Doors' [600]",
            "Viewports [700] shows Views 'Level 1 - Doors' [600]",
            "Viewports [700] is drawn in Sheets 'A101' [800]",
        }, text);
    }

    [Fact]
    public void Why_DoorToSchedule_IsOnlyPossible_AndToItsRoomIsGeometric()
    {
        var index = Built(Building());
        Assert.Equal(Evidence.Possible, IndexQueries.Why(index, 3003, 900)!.Evidence);
        Assert.Equal(Evidence.Geometric, IndexQueries.Why(index, 3003, 500)!.Evidence);
        Assert.Null(IndexQueries.Why(index, 3003, 3004)); // a door does not change its neighbour
    }

    [Fact]
    public void Impact_DoesNotSpreadThroughSharedTypeLevelOrCategory()
    {
        var index = Built(Building());
        var reached = IndexQueries.Impact(index, new long[] { 3003 }, out var complete);
        Assert.True(complete);
        Assert.Contains(4001L, reached.Keys);
        Assert.Contains(800L, reached.Keys);
        Assert.Contains(900L, reached.Keys);
        Assert.DoesNotContain(4002L, reached.Keys);
        Assert.DoesNotContain(3004L, reached.Keys);
        Assert.DoesNotContain(20L, reached.Keys); // the door does not change its host
        var listed = IndexQueries.Affected(index, reached).Select(p => p.Key).ToList();
        Assert.Contains(900L, listed);
        Assert.DoesNotContain(3003L, listed);
        Assert.DoesNotContain(listed, id => index.Node(id)!.Kind == "Category");
        Assert.Contains(reached.Keys, id => index.Node(id)!.Kind == "Category");
        var verifiedOnly = IndexQueries.Impact(index, new long[] { 3003 }, out _, weakest: Evidence.Verified);
        Assert.DoesNotContain(900L, verifiedOnly.Keys);
        Assert.DoesNotContain(500L, verifiedOnly.Keys);
    }

    [Fact]
    public void Impact_OfAWall_ReachesItsDoors_TheirTags_AndTheRoomItBounds()
    {
        var index = Built(Building());
        var reached = IndexQueries.Impact(index, new long[] { 20 }, out _);
        Assert.True(new long[] { 3003, 3004, 4001, 4002, 500, 800 }.All(reached.ContainsKey));
        Assert.Equal(Evidence.Verified, reached[500].Evidence); // the wall bounds the room
    }

    [Fact]
    public void Impact_SaysWhenItStoppedEarly()
    {
        var index = Built(Building());
        IndexQueries.Impact(index, new long[] { 3003 }, out var complete, maxDepth: 1);
        Assert.False(complete);
        IndexQueries.Impact(index, new long[] { 20 }, out var capped, maxNodes: 3);
        Assert.False(capped);
    }

    // ---- Incremental updates

    [Fact]
    public void Deletion_UsesTheOldIndex_DependentsAreReadAgain_TheDeletedOneKeepsItsName()
    {
        var m = Building();
        var index = Built(m);
        m.Elements.Remove(3003);
        m.Elements[4001].Out.RemoveAll(e => e.Item2 == Relation.Tags); // Revit leaves an orphan tag
        var affected = index.Changed(Array.Empty<long>(), Array.Empty<long>(), new long[] { 3003 });
        Assert.Contains(4001L, affected);
        Assert.Null(index.Node(3003));
        Assert.Equal("Doors 'Single 900' [3003] (deleted)", index.LabelOf(3003));
        Assert.Equal(1, index.DirtyCount);
        Assert.False(index.Complete);
        IndexRefresher.Run(index, m, TimeSpan.FromSeconds(1));
        Assert.True(index.Complete);
        Assert.DoesNotContain(index.Node(4001)!.Out, e => e.Rel == Relation.Tags);
    }

    [Fact]
    public void Modified_IsReadAgain_AndItsEdgesReplaced()
    {
        var m = Building();
        var index = Built(m);
        m.Elements[4002].Out = new List<(long, Relation)> { (3003, Relation.Tags), (600, Relation.DrawnIn) }; // retagged
        index.Changed(Array.Empty<long>(), new long[] { 4002 }, Array.Empty<long>());
        IndexRefresher.Run(index, m, TimeSpan.FromSeconds(1));
        Assert.Contains(4002L, IndexQueries.Impact(index, new long[] { 3003 }, out _).Keys);
        Assert.DoesNotContain(4002L, IndexQueries.Impact(index, new long[] { 3004 }, out _).Keys);
    }

    [Fact]
    public void AResultReadBeforeALaterChange_IsDropped()
    {
        var m = Building();
        var index = Built(m);
        index.Changed(Array.Empty<long>(), new long[] { 600 }, Array.Empty<long>());
        Assert.True(index.TryTake(out var id, out var seq));
        var early = m.Read(id);
        index.Changed(Array.Empty<long>(), new long[] { 600 }, Array.Empty<long>()); // changed again meanwhile
        Assert.False(index.Apply(id, early, seq));
        Assert.Equal(1, index.DroppedLateResults);
        Assert.Equal(1, index.DirtyCount);
        IndexRefresher.Run(index, m, TimeSpan.FromSeconds(1));
        Assert.True(index.Complete);
    }

    [Fact]
    public void UndoAndRedo_AreJustChanges_TheIndexFollows()
    {
        var m = Building();
        var index = Built(m);
        var door = m.Elements[3004];
        m.Elements.Remove(3004);
        index.Changed(Array.Empty<long>(), Array.Empty<long>(), new long[] { 3004 });
        m.Elements[3004] = door; // undo brings the same id back
        index.Changed(new long[] { 3004 }, Array.Empty<long>(), Array.Empty<long>());
        IndexRefresher.Run(index, m, TimeSpan.FromSeconds(1));
        Assert.NotNull(index.Node(3004));
        Assert.Null(index.Gone(3004));
        Assert.Contains(4002L, IndexQueries.Impact(index, new long[] { 3004 }, out _).Keys);
    }

    [Fact]
    public void Slices_StopAtTheirBudget_ChangedFirst_AndCountOverruns()
    {
        var m = new FakeModel { Cost = _ => 10 };
        for (var i = 1; i <= 20; i++) m.Add(i, "Wall", "Walls", Walls, "w" + i);
        var index = new ModelIndex();
        var r = IndexRefresher.Run(index, m, TimeSpan.FromMilliseconds(25), () => m.ClockMs);
        Assert.Equal(3, r.Read);
        Assert.Equal(17, r.Remaining);
        Assert.False(index.Complete);
        Assert.Equal("17 to read", IndexQueries.Status(index)["building"]!.ToString());
        Assert.False(IndexQueries.Status(index)["complete"]!.Value<bool>());

        // A change arriving mid-build is read before the rest of the queue.
        index.Changed(Array.Empty<long>(), new long[] { 20 }, Array.Empty<long>());
        m.Elements[20].Name = "renamed";
        IndexRefresher.Run(index, m, TimeSpan.FromMilliseconds(5), () => m.ClockMs);
        Assert.Equal("renamed", index.Node(20)!.Name);

        m.Cost = _ => 80; // one slow element
        var slow = IndexRefresher.Run(index, m, TimeSpan.FromMilliseconds(25), () => m.ClockMs);
        Assert.True(slow.Overran);
        Assert.Equal(1, index.Overruns);

        m.Cost = _ => 0;
        while (IndexRefresher.Run(index, m, TimeSpan.FromMilliseconds(25), () => m.ClockMs).Remaining > 0) { }
        Assert.True(index.Complete);
        Assert.Equal(20, index.Nodes.Count(n => n.Kind != "Category"));
    }

    [Fact]
    public void AFailingRead_IsCounted_NeverLoops()
    {
        var m = Building();
        m.Throws.Add(4001);
        var index = Built(m);
        Assert.Equal(1, index.ReadFailures);
        Assert.Null(index.Node(4001));
        Assert.Equal(1, IndexQueries.Status(index)["readFailures"]!.Value<int>());
    }

    [Fact]
    public void Sync_Invalidates_AndTheRebuildDropsWhatTheModelNoLongerHas()
    {
        var m = Building();
        var index = Built(m);
        m.Elements.Remove(4002); // removed by someone else, no event with its id
        m.Add(4100, "IndependentTag", "Door Tags", Tags, null, (3004, Relation.Tags), (600, Relation.DrawnIn));
        index.Invalidate("synchronized with central");
        Assert.False(index.Complete);
        Assert.Equal("synchronized with central", IndexQueries.Status(index)["rebuild"]!.ToString());
        IndexRefresher.Run(index, m, TimeSpan.FromSeconds(1));
        Assert.True(index.Complete);
        Assert.Null(index.Node(4002));
        Assert.NotNull(index.Node(4100));
        Assert.NotNull(index.Node(Doors)); // category nodes stay
    }

    [Fact]
    public void Registry_IsLazy_PerModel_AndDroppedOnClose()
    {
        var registry = new ModelIndexRegistry();
        var m = Building();
        registry.Changed("doc-1", new long[] { 1 }, Array.Empty<long>(), Array.Empty<long>()); // nothing built: ignored
        Assert.Null(registry.Find("doc-1"));
        var index = registry.Ensure("doc-1", m, TimeSpan.FromSeconds(1));
        Assert.True(index.Complete);
        Assert.False(registry.RefreshIdle("doc-1"));
        registry.Changed("doc-1", Array.Empty<long>(), new long[] { 600 }, Array.Empty<long>());
        Assert.False(index.Complete);
        registry.RefreshIdle("doc-1");
        Assert.True(index.Complete);
        Assert.Null(registry.Find("doc-2")); // another model with the same content has its own
        registry.Closed("doc-1");
        Assert.Null(registry.Find("doc-1"));
        Assert.False(registry.RefreshIdle("doc-1"));
    }

    [Fact]
    public void ChangeEvents_FindTheModelsToken_WithoutIssuingOne()
    {
        var table = new RevitFlux.Core.Tasks.DocumentTokenTable();
        var doc = new object();
        Assert.Null(table.Find(doc)); // a family document RevitFlux never saw: no token, no index
        var token = table.TokenOf(doc);
        Assert.Equal(token, table.Find(doc));
        Assert.Equal(1, table.Count);
        table.Closed(doc);
        Assert.Null(table.Find(doc));
    }

    // ---- Brief: dependent work

    private static VerifiedRun DoorRun(params long[] doors) => new VerifiedRun
    {
        Id = "door-tags-1", Task = "door-tags", Summary = "Door tags in 'Level 1 - Doors'", At = DateTime.Now,
        Inputs = doors.ToDictionary(d => "uid-" + d, d => "fp" + d),
        Outputs = doors.ToDictionary(d => "uid-" + (d == 3003 ? 4001 : 4002), d => "tp" + d)
    };

    [Fact]
    public void DependentWork_FlagsExactlyTheChangedDoorsTag_WithItsEvidence()
    {
        var index = Built(Building());
        var run = DoorRun(3003, 3004);
        var changes = VerifiedRunLog.Compare(run, uid => uid == "uid-3003" ? "moved" : run.Inputs.TryGetValue(uid, out var f) ? f : run.Outputs[uid]);
        var work = ProjectBrief.DependentWork(index, changes, out var complete);
        Assert.True(complete);
        var item = Assert.Single(work);
        Assert.Equal(4001, item["id"]!.Value<long>());
        Assert.Equal("verified", item["evidence"]!.ToString());
        Assert.Equal("Door Tags [4001] tags Doors 'Single 900' [3003]", item["path"]![0]!.ToString());

        var brief = ProjectBrief.Build(new BriefInputs
        {
            Title = "Hotel", Runs = { changes }, Affected = { [run.Id] = work },
            Index = new JObject { ["elements"] = index.Count, ["complete"] = true }
        });
        Assert.Equal(4001, brief["sinceLastRun"]![0]!["dependentWork"]!["items"]![0]!["id"]!.Value<long>());
    }

    // ---- Scale

    /// <summary>200,000 elements: 40,000 doors with a tag each, walls, rooms, 400 plans on 400 sheets.</summary>
    internal static ModelIndex Synthetic200k(out double buildMs)
    {
        var index = new ModelIndex();
        var sw = Stopwatch.StartNew();
        index.Upsert(new IndexNode { Id = 1, UniqueId = "uid-1", Kind = "Level", Name = "Level 1" });
        index.Upsert(new IndexNode { Id = 2, UniqueId = "uid-2", Kind = "FamilySymbol", Category = "Doors type", Name = "Single 900" });
        const int views = 400, walls = 40000, rooms = 39197;
        for (var v = 0; v < views; v++)
        {
            long view = 100_000 + v, sheet = 110_000 + v, vp = 120_000 + v;
            index.Upsert(new IndexNode { Id = view, UniqueId = "uid-" + view, Kind = "ViewPlan", Category = "Views", Name = "Plan " + v, Out = { (1, Relation.OnLevel) } });
            index.Upsert(new IndexNode { Id = sheet, UniqueId = "uid-" + sheet, Kind = "ViewSheet", Category = "Sheets", Name = "A" + v });
            index.Upsert(new IndexNode { Id = vp, UniqueId = "uid-" + vp, Kind = "Viewport", Category = "Viewports", Out = { (view, Relation.Shows), (sheet, Relation.DrawnIn) } });
        }
        index.Upsert(new IndexNode { Id = 130_000, UniqueId = "uid-sched", Kind = "ViewSchedule", Category = "Schedules", Name = "Doors", Out = { (Doors, Relation.Schedules) } });
        for (var w = 0; w < walls; w++)
            index.Upsert(new IndexNode { Id = 200_000 + w, UniqueId = "uid-" + (200_000 + w), Kind = "Wall", Category = "Walls", CategoryId = Walls, Out = { (1, Relation.OnLevel) } });
        for (var r = 0; r < rooms; r++)
            index.Upsert(new IndexNode { Id = 300_000 + r, UniqueId = "uid-" + (300_000 + r), Kind = "Room", Category = "Rooms", CategoryId = Rooms, Out = { (1, Relation.OnLevel), (200_000 + r, Relation.BoundedBy) } });
        for (var d = 0; d < 40000; d++)
        {
            long door = 400_000 + d, tag = 500_000 + d;
            index.Upsert(new IndexNode { Id = door, UniqueId = "uid-" + door, Kind = "FamilyInstance", Category = "Doors", CategoryId = Doors, Name = "Single 900", Out = { (2, Relation.OfType), (1, Relation.OnLevel), (200_000 + d, Relation.HostedBy), (300_000 + d % rooms, Relation.OpensInto) } });
            index.Upsert(new IndexNode { Id = tag, UniqueId = "uid-" + tag, Kind = "IndependentTag", Category = "Door Tags", CategoryId = Tags, Out = { (door, Relation.Tags), (100_000 + d % views, Relation.DrawnIn) } });
        }
        // Fill to 200,000 with furniture in rooms.
        var furniture = 200_000 - index.Count + 4; // category nodes are not elements
        for (var f = 0; f < furniture; f++)
            index.Upsert(new IndexNode { Id = 600_000 + f, UniqueId = "uid-" + (600_000 + f), Kind = "FamilyInstance", Category = "Furniture", CategoryId = -2000080, Out = { (1, Relation.OnLevel), (300_000 + f % rooms, Relation.InRoom) } });
        buildMs = sw.Elapsed.TotalMilliseconds;
        return index;
    }

    [Fact]
    public void WarmBrief_On200kElements_P95Under250ms_Under4KiB_WithEvidence()
    {
        var index = Synthetic200k(out var buildMs);
        var elements = index.Nodes.Count(n => n.Kind != "Category");
        Assert.InRange(elements, 199_990, 200_010);

        // A verified door-tag run on 2,000 doors; 12 doors moved since.
        var doors = Enumerable.Range(0, 2000).Select(i => 400_000L + i).ToList();
        var run = new VerifiedRun
        {
            Id = "door-tags-x", Task = "door-tags", Summary = "Door tags on level 1", At = DateTime.Now,
            Inputs = doors.ToDictionary(d => "uid-" + d, d => "fp"), Outputs = doors.ToDictionary(d => "uid-" + (d + 100_000), d => "tp")
        };
        var moved = doors.Take(12).Select(d => "uid-" + d).ToHashSet();
        var memory = new ProjectMemoryData { Schema = 2 };
        for (var i = 0; i < 300; i++) memory.Decisions.Add(new Decision { Id = i, Topic = "t" + i, Value = "v" + i, Status = DecisionStatus.Active, At = DateTime.Now });
        memory.Runs.Add(run);

        JObject Brief()
        {
            var changes = VerifiedRunLog.Compare(run, uid => moved.Contains(uid) ? "moved" : uid.StartsWith("uid-4") ? "fp" : "tp");
            return ProjectBrief.Build(new BriefInputs
            {
                Title = "Tower", Memory = memory, Runs = { changes }, IdOf = uid => index.IdOf(uid),
                Affected = { [run.Id] = ProjectBrief.DependentWork(index, changes, out _) },
                Index = new JObject { ["elements"] = elements, ["complete"] = true }
            });
        }

        var first = Brief();
        var times = new List<double>();
        for (var i = 0; i < 30; i++)
        {
            var sw = Stopwatch.StartNew();
            Brief();
            times.Add(sw.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        var p50 = times[times.Count / 2];
        var p95 = times[(int)Math.Ceiling(times.Count * 0.95) - 1];
        _out.WriteLine($"index build {buildMs:0} ms; warm brief p50 {p50:0.0} ms, p95 {p95:0.0} ms; {ProjectBrief.Size(first)} bytes");
        Assert.True(p95 < 250, $"p95 {p95:0.0} ms");
        Assert.True(ProjectBrief.Size(first) <= ProjectBrief.MaxBytes);
        var work = first["sinceLastRun"]![0]!["dependentWork"]!;
        Assert.Equal(12, work["count"]!.Value<int>());
        Assert.Equal("verified", work["items"]![0]!["evidence"]!.ToString());
    }
}
