using System.Diagnostics;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Memory;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using Xunit;

namespace RevitFlux.Tests.Memory;

/// <summary>Milestone 3: the architect's rules (scope, exceptions, precedence, approval), what
/// changed since verified work, and the brief a fresh session starts from.</summary>
public class DecisionsAndBriefTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rf-m3b-" + Guid.NewGuid().ToString("N"));
    private const string Key = "Hotel-0a1b2c3d4e5f";

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static Decision Rule(int id, string value, DecisionScope? scope = null, List<string>? except = null,
        DecisionKind kind = DecisionKind.Rule, bool approved = false, int ageDays = 0) => new Decision
    {
        Id = id, Topic = "door tag type", Value = value, Kind = kind, Scope = scope ?? new DecisionScope(),
        Except = except, Approved = approved, At = DateTime.Now.AddDays(-ageDays),
        Confidence = kind is DecisionKind.Observed or DecisionKind.Inferred ? 0.8 : null,
        Status = kind is DecisionKind.Observed or DecisionKind.Inferred ? DecisionStatus.Proposed : DecisionStatus.Active
    };

    private static DecisionContext In(params string[] words) => new DecisionContext { Words = words.ToList(), Category = "Doors" };

    // ---- What applies where

    [Fact]
    public void SmallerTag_OnlyInTheWestWing_ExceptAccessibleRooms()
    {
        var decisions = new List<Decision>
        {
            Rule(1, "Door Tag Standard", ageDays: 30),
            Rule(2, "Door Tag Small", new DecisionScope { Areas = new() { "west wing" } }, new() { "accessible rooms" }),
        };
        Assert.Equal("Door Tag Small", DecisionBook.Applicable(decisions, "door tag type", In("West Wing", "Office 3.12"))[0].Value);
        Assert.Equal("Door Tag Standard", DecisionBook.Applicable(decisions, "Door Tag Type", In("West Wing", "Accessible WC 3.04"))[0].Value);
        Assert.Equal("Door Tag Standard", DecisionBook.Applicable(decisions, "door tag type", In("East Wing", "Office 3.40"))[0].Value);
    }

    [Fact]
    public void Override_BeatsRule_NarrowerBeatsBroader_NewerBreaksTies()
    {
        var door = "uid-door-7";
        var decisions = new List<Decision>
        {
            Rule(1, "A", ageDays: 1),
            Rule(2, "B", new DecisionScope { Levels = new() { "Level 3" } }, ageDays: 5),
            Rule(3, "C", new DecisionScope { Elements = new() { door } }, kind: DecisionKind.Override, ageDays: 9),
            Rule(4, "D", new DecisionScope { Levels = new() { "Level 3" } }, ageDays: 2),
        };
        var ctx = new DecisionContext { Level = "Level 3", Element = door };
        Assert.Equal(new[] { "C", "D", "B", "A" }, DecisionBook.Applicable(decisions, "door tag type", ctx).Select(d => d.Value));
    }

    [Fact]
    public void ManyObservations_NeverOutvoteTheArchitectsRule_AndOnlyApprovedRulesRunUnattended()
    {
        var decisions = Enumerable.Range(1, 5).Select(i => Rule(i, "Door Tag Large", kind: DecisionKind.Observed)).ToList();
        decisions.Add(Rule(9, "Door Tag Small"));
        var ctx = In("anywhere");
        Assert.Equal("Door Tag Small", DecisionBook.Applicable(decisions, "door tag type", ctx, withSuggestions: true)[0].Value);
        Assert.Empty(DecisionBook.Applicable(decisions, "door tag type", ctx, unattended: true));
        decisions.Last().Approved = true;
        Assert.Equal(9, DecisionBook.Applicable(decisions, "door tag type", ctx, unattended: true).Single().Id);
        // Observations alone are never rules.
        Assert.Empty(DecisionBook.Applicable(decisions.Take(5), "door tag type", ctx));
    }

    [Fact]
    public void Conflicts_AreSameTopicSameSpecificityOverlappingScope_NotIntendedExceptions()
    {
        var west = new DecisionScope { Areas = new() { "west wing" } };
        var decisions = new List<Decision> { Rule(1, "Small", west), Rule(2, "Large", west) };
        Assert.Single(DecisionBook.Conflicts(decisions));
        // Different levels: no overlap.
        Assert.Empty(DecisionBook.Conflicts(new[] { Rule(1, "Small", new DecisionScope { Levels = new() { "L3" } }), Rule(2, "Large", new DecisionScope { Levels = new() { "L4" } }) }));
        // An exception names the other rule's area: intended.
        var accessible = new DecisionScope { Areas = new() { "accessible rooms" } };
        Assert.Empty(DecisionBook.Conflicts(new[] { Rule(1, "Small", accessible), Rule(2, "Large", accessible, except: new() { "accessible rooms" }) }));
        // Same value: agreement.
        Assert.Empty(DecisionBook.Conflicts(new[] { Rule(1, "Small", west), Rule(2, "small ", west) }));
    }

    [Fact]
    public void ARenamedView_DoesNotLoseItsRule()
    {
        var d = Rule(1, "Small", new DecisionScope { Views = new() { "view-uid-12" } });
        Assert.True(d.Applies(new DecisionContext { View = "view-uid-12" })); // whatever the view is called now
        Assert.False(d.Applies(new DecisionContext { View = "view-uid-13" }));
    }

    // ---- decisions tool

    private CortexSession Session(Func<string, int, string?, bool?>? critical) =>
        new CortexSession(new SessionStore()) { DocumentToken = "doc-A", CriticalConfirmAction = critical };

    private static JObject Ok(CortexResult<object> r)
    {
        Assert.True(r.Success, r.Error?.Message);
        return JObject.FromObject(r.Data!);
    }

    private CortexResult<object> Run(ProjectMemory m, CortexSession s, JObject input) => DecisionActions.Execute(input, s, m, Key, "Hotel");

    [Fact]
    public void Add_RecordsButDoesNotApprove_ApproveAsksInRevit_EvenInAutoMode()
    {
        var memory = new ProjectMemory(_dir);
        string? asked = null;
        var s = Session((a, _, d) => { asked = d; return true; });
        s.AutoMode = true;
        var added = Ok(Run(memory, s, new JObject
        {
            ["action"] = "add", ["topic"] = "door tag type", ["value"] = "Door Tag Small",
            ["scope"] = new JObject { ["areas"] = new JArray("west wing") }, ["except"] = new JArray("accessible rooms"),
            ["reason"] = "the small tag fits the narrow corridors"
        }));
        var id = added["added"]!.Value<int>();
        Assert.Contains("not approved", added["next"]!.ToString());
        Assert.False(memory.Load(Key).Decisions.Single().Approved);
        Ok(Run(memory, s, new JObject { ["action"] = "approve", ["id"] = id }));
        Assert.Contains("Except: accessible rooms", asked);
        Assert.True(memory.Load(Key).Decisions.Single().Approved);
    }

    [Fact]
    public void Approve_DeclinedOrNoDialog_LeavesItUnapproved()
    {
        var memory = new ProjectMemory(_dir);
        Ok(Run(memory, Session(null), new JObject { ["action"] = "add", ["topic"] = "t", ["value"] = "v" }));
        Assert.False(Run(memory, Session(null), new JObject { ["action"] = "approve", ["id"] = 1 }).Success);
        Assert.Equal(CortexErrorCode.Cancelled, Run(memory, Session((_, _, _) => false), new JObject { ["action"] = "approve", ["id"] = 1 }).Error!.Code);
        Assert.False(memory.Load(Key).Decisions.Single().Approved);
    }

    [Fact]
    public void Approve_RefusedWhenTheRuleChangedWhileTheDialogWasOpen()
    {
        var memory = new ProjectMemory(_dir);
        Ok(Run(memory, Session(null), new JObject { ["action"] = "add", ["topic"] = "t", ["value"] = "v1" }));
        var s = Session((_, _, _) =>
        {
            memory.Update(Key, d => { d.Decisions[0].Value = "v2"; d.Decisions[0].Revision++; });
            return true;
        });
        Assert.Contains("changed while the dialog was open", Run(memory, s, new JObject { ["action"] = "approve", ["id"] = 1 }).Error!.Message);
        Assert.False(memory.Load(Key).Decisions[0].Approved);
    }

    [Fact]
    public void Edit_ClearsApproval_Supersede_KeepsTheRecord_Pin_Forget()
    {
        var memory = new ProjectMemory(_dir);
        var s = Session((_, _, _) => true);
        Ok(Run(memory, s, new JObject { ["action"] = "add", ["topic"] = "t", ["value"] = "v1" }));
        Ok(Run(memory, s, new JObject { ["action"] = "approve", ["id"] = 1 }));
        var edited = Ok(Run(memory, s, new JObject { ["action"] = "edit", ["id"] = 1, ["value"] = "v2" }));
        Assert.Contains("approving again", edited["next"]!.ToString());
        Assert.False(memory.Load(Key).Decisions[0].Approved);

        var replaced = Ok(Run(memory, s, new JObject { ["action"] = "add", ["topic"] = "t", ["value"] = "v3", ["supersedes"] = 1 }));
        Assert.Contains("1 \"v2\"", replaced["superseded"]!.ToString());
        var all = memory.Load(Key).Decisions;
        Assert.Equal(DecisionStatus.Superseded, all.Single(d => d.Id == 1).Status);
        Assert.Equal(2, all.Single(d => d.Id == 1).SupersededBy);
        Assert.Single((JArray)Ok(Run(memory, s, new JObject { ["action"] = "list" }))["decisions"]!);

        Ok(Run(memory, s, new JObject { ["action"] = "pin", ["id"] = 2 }));
        Assert.True(memory.Load(Key).Decisions.Single(d => d.Id == 2).Pinned);
        Ok(Run(memory, s, new JObject { ["action"] = "forget", ["id"] = 2 }));
        Assert.Equal(DecisionStatus.Active, memory.Load(Key).Decisions.Single().Status); // the superseded one is back
    }

    [Theory]
    [InlineData("{\"action\":\"add\",\"topic\":\"t\",\"value\":\"v\",\"kind\":\"observed\"}", "needs confidence")]
    [InlineData("{\"action\":\"add\",\"topic\":\"t\",\"value\":\"v\",\"kind\":\"override\"}", "names its elements")]
    [InlineData("{\"action\":\"add\",\"value\":\"v\"}", "topic is required")]
    [InlineData("{\"action\":\"approve\",\"id\":42}", "No decision 42")]
    [InlineData("{\"action\":\"vote\"}", "Unknown action")]
    public void BadInput_ChangesNothing(string json, string message)
    {
        var memory = new ProjectMemory(_dir);
        var r = Run(memory, Session((_, _, _) => true), JObject.Parse(json));
        Assert.False(r.Success);
        Assert.Contains(message, r.Error!.Message);
        Assert.Empty(memory.Load(Key).Decisions);
    }

    [Fact]
    public void Applicable_AndExport()
    {
        var memory = new ProjectMemory(_dir);
        var s = Session((_, _, _) => true);
        Ok(Run(memory, s, new JObject { ["action"] = "add", ["topic"] = "door tag type", ["value"] = "Small", ["scope"] = new JObject { ["areas"] = new JArray("west wing") }, ["except"] = new JArray("accessible rooms") }));
        var here = Ok(Run(memory, s, new JObject { ["action"] = "applicable", ["topic"] = "door tag type", ["context"] = new JObject { ["words"] = new JArray("West Wing", "Office") } }));
        Assert.Equal(1, here["follow"]!.Value<int>());
        var unattended = Ok(Run(memory, s, new JObject { ["action"] = "applicable", ["topic"] = "door tag type", ["unattended"] = true, ["context"] = new JObject { ["words"] = new JArray("West Wing") } }));
        Assert.Contains("No approved rule", unattended["note"]!.ToString());
        var exception = Ok(Run(memory, s, new JObject { ["action"] = "applicable", ["topic"] = "door tag type", ["context"] = new JObject { ["words"] = new JArray("West Wing", "Accessible WC") } }));
        Assert.Empty((JArray)exception["applies"]!);
    }

    // ---- Verified runs

    private static VerifiedRun DoorRun(int doors, string view = "view-uid-1") => new VerifiedRun
    {
        Id = "r", Task = "door-tags", Summary = $"Door tags in 'Level 3' ({doors})", At = DateTime.Now, View = view,
        Inputs = Enumerable.Range(1, doors).ToDictionary(i => "door-" + i, i => "fp" + i),
        Outputs = Enumerable.Range(1, doors).ToDictionary(i => "tag-" + i, i => "tp" + i),
    };

    [Fact]
    public void Compare_TellsChangedInputs_HandEditedOutputs_AndGoneOnes()
    {
        var run = DoorRun(4);
        var now = new Dictionary<string, string?>
        {
            ["door-1"] = "fp1", ["door-2"] = "MOVED", ["door-3"] = "fp3", ["door-4"] = null,
            ["tag-1"] = "tp1", ["tag-2"] = "tp2", ["tag-3"] = "HAND", ["tag-4"] = null,
        };
        var c = VerifiedRunLog.Compare(run, uid => now[uid]);
        Assert.Equal(new[] { "door-2" }, c.ChangedInputs);
        Assert.Equal(new[] { "door-4" }, c.MissingInputs);
        Assert.Equal(new[] { "tag-3" }, c.EditedOutputs);
        Assert.Equal(new[] { "tag-4" }, c.MissingOutputs);
        Assert.True(c.OutOfDate);
    }

    [Fact]
    public void Compare_OverItsBudget_NeverSaysUnchanged()
    {
        var c = VerifiedRunLog.Compare(DoorRun(10), uid => uid.StartsWith("door") ? "fp" + uid.Substring(5) : "tp" + uid.Substring(4), budget: 5);
        Assert.Equal(15, c.NotChecked);
        Assert.False(c.Unchanged);
    }

    [Fact]
    public void ARunOfTheSameTaskAndView_ReplacesTheEarlierBaseline()
    {
        var runs = new List<VerifiedRun>();
        VerifiedRunLog.Add(runs, DoorRun(2));
        VerifiedRunLog.Add(runs, DoorRun(3));
        VerifiedRunLog.Add(runs, DoorRun(1, "view-uid-2"));
        Assert.Equal(2, runs.Count);
        for (var i = 0; i < 40; i++) VerifiedRunLog.Add(runs, DoorRun(1, "v" + i));
        Assert.Equal(VerifiedRunLog.MaxRuns, runs.Count);
    }

    // ---- Brief

    internal static BriefInputs Big()
    {
        var data = new ProjectMemoryData { Schema = 2 };
        for (var i = 1; i <= 300; i++) data.Decisions.Add(Rule(i, "value " + i, new DecisionScope { Levels = new() { "L" + i } }));
        for (var i = 1; i <= 200; i++) data.Notes.Add(new ProjectNote { Id = i, Text = new string('n', 400) + i, At = DateTime.Now.AddMinutes(-i) });
        var b = new BriefInputs { Title = "Hotel", Memory = data, ViewName = "Level 3", ViewType = "FloorPlan", Scale = 50, Warnings = 120, IdOf = uid => uid.GetHashCode() & 0xffff };
        for (var i = 0; i < 30; i++)
        {
            var run = DoorRun(60, "v" + i);
            b.Runs.Add(VerifiedRunLog.Compare(run, uid => uid.EndsWith("7") ? "changed" : run.Inputs.TryGetValue(uid, out var f) ? f : run.Outputs[uid]));
        }
        for (var i = 0; i < 40; i++) b.WarningGroups.Add(("Highlighted walls overlap " + i, i));
        for (var i = 0; i < 25; i++) b.Links.Add(new BriefLink { Name = "Link " + i, UniqueId = "l" + i, Loaded = i % 2 == 0, Placement = "p" });
        for (var i = 0; i < 60; i++) b.Workflows.Add("Workflow " + i);
        return b;
    }

    [Fact]
    public void Brief_FitsIn4KiB_AndSaysWhatWasLeftOut()
    {
        var brief = ProjectBrief.Build(Big());
        Assert.True(ProjectBrief.Size(brief) <= ProjectBrief.MaxBytes, $"{ProjectBrief.Size(brief)} bytes");
        Assert.True(brief["decisions"]!["omitted"]!.Value<int>() > 0);
        Assert.Equal(200, brief["notes"]!["count"]!.Value<int>());
        Assert.True(brief["runsOmitted"]!.Value<int>() > 0);
        var run = brief["sinceLastRun"]![0]!;
        Assert.Equal("out of date", run["state"]!.ToString());
        Assert.NotEmpty((JArray)run["inputsChanged"]!["ids"]!);
    }

    /// <summary>
    /// The milestone's proof, on synthetic data: a scoped rule with an exception is recorded; the
    /// client restarts; a view is renamed, one doorway edited and a link moved. The rule comes
    /// back, exactly the edited door and the moved link are flagged with evidence, and a
    /// similarly named second project sees none of it.
    /// </summary>
    [Fact]
    public void Proof_RuleSurvivesRestart_DependentWorkFlagged_OtherProjectGetsNothing()
    {
        var registry = new ProjectIdentityRegistry(_dir);
        var hotel = registry.Resolve(new ModelFacts { DocumentToken = "doc-1", Title = "Hotel", Path = @"c:\jobs\Hotel.rvt", CreationGuid = "aaaa-1" });
        var memory = new ProjectMemory(_dir);
        var s = Session((_, _, _) => true);
        Ok(DecisionActions.Execute(new JObject
        {
            ["action"] = "add", ["topic"] = "door tag type", ["value"] = "Door Tag Small",
            ["scope"] = new JObject { ["areas"] = new JArray("west wing") }, ["except"] = new JArray("accessible rooms")
        }, s, memory, hotel.Key, "Hotel"));
        var run = DoorRun(5);
        memory.RecordRun(hotel.Key, "Hotel", run);
        memory.Update(hotel.Key, d => d.Links["link-uid"] = "placement-1");

        // A fresh client a week later: new instances, same files.
        var later = new ProjectMemory(_dir);
        var again = new ProjectIdentityRegistry(_dir).Resolve(new ModelFacts { DocumentToken = "doc-9", Title = "Hotel", Path = @"c:\jobs\Hotel.rvt", CreationGuid = "aaaa-1" });
        Assert.Equal(hotel.Key, again.Key);
        var data = later.Load(again.Key);
        var current = new Dictionary<string, string>(run.Inputs.Concat(run.Outputs).ToDictionary(p => p.Key, p => p.Value)) { ["door-3"] = "edited doorway" };
        var b = new BriefInputs
        {
            Title = "Hotel", Identity = again, Memory = data, ViewName = "Level 3 - renamed",
            Runs = data.Runs.Select(r => VerifiedRunLog.Compare(r, uid => current.TryGetValue(uid, out var f) ? f : null)).ToList(),
            Links = { new BriefLink { Name = "Structure.rvt", UniqueId = "link-uid", Loaded = true, Placement = "placement-2" } },
            IdOf = uid => uid == "door-3" ? 3003 : 0
        };
        var brief = ProjectBrief.Build(b);
        Assert.Equal("Door Tag Small", brief["decisions"]!["rules"]![0]!["value"]!.ToString());
        Assert.Equal("west wing", brief["decisions"]!["rules"]![0]!["where"]!.ToString());
        var changed = brief["sinceLastRun"]![0]!["inputsChanged"]!;
        Assert.Equal(1, changed["count"]!.Value<int>());
        Assert.Equal(3003, changed["ids"]![0]!.Value<long>());
        Assert.Null(brief["sinceLastRun"]![0]!["editedByHand"]);
        Assert.Equal("Structure.rvt", brief["links"]!["movedSinceLastLook"]![0]!.ToString());
        Assert.Contains("out of date", brief["next"]!.ToString());

        // Another project with the same name in another folder: none of it.
        var other = new ProjectIdentityRegistry(_dir).Resolve(new ModelFacts { DocumentToken = "doc-10", Title = "Hotel", Path = @"d:\other\Hotel.rvt", CreationGuid = "bbbb-2" });
        Assert.NotEqual(hotel.Key, other.Key);
        var empty = later.Load(other.Key);
        Assert.Empty(empty.Decisions);
        Assert.Empty(empty.Runs);
    }
}

/// <summary>Timed with no other test running: on a shared CI machine the others were what it measured.</summary>
[Collection(RevitFlux.Tests.Benchmarks.RunsAlone.Name)]
public class BriefSpeedTests
{
    [Fact]
    public void Brief_WarmBuild_IsFast()
    {
        var b = DecisionsAndBriefTests.Big();
        ProjectBrief.Build(b);
        var times = new List<double>();
        for (var i = 0; i < 40; i++)
        {
            var sw = Stopwatch.StartNew();
            ProjectBrief.Build(b);
            times.Add(sw.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        var p95 = times[(int)(times.Count * 0.95) - 1];
        Assert.True(p95 < 250, $"p95 {p95:0.0} ms");
    }
}
