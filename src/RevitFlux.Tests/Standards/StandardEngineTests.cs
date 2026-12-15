using System.Diagnostics;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Standards;
using Xunit;
using Xunit.Abstractions;

namespace RevitFlux.Tests.Standards;

public class StandardEngineTests
{
    private readonly ITestOutputHelper _out;

    public StandardEngineTests(ITestOutputHelper output) => _out = output;

    private static ModelItem Item(long id, string name, string? viewType = null, string? template = null, params (string, string?)[] ps)
    {
        var item = new ModelItem { Id = id, Name = name, ViewType = viewType, Template = template };
        foreach (var (k, v) in ps) item.Params[k] = v;
        return item;
    }

    private static ModelSnapshot Snapshot()
    {
        var s = new ModelSnapshot();
        s.Items["views"] = new List<ModelItem>
        {
            Item(1, "L01 - Plan", "FloorPlan", "Plan template"),
            Item(2, "L01 - Plan Copy 1", "FloorPlan"),
            Item(3, "Section 1 (2)", "Section"),
            Item(4, "L02 - Plan", "FloorPlan")
        };
        s.Items["sheets"] = new List<ModelItem>
        {
            Item(10, "Plans", ps: ("Sheet Number", "A-101")),
            Item(11, "Sections", ps: ("Sheet Number", "A101")),
            Item(12, "Details", ps: ("Sheet Number", ""))
        };
        s.Items["Doors"] = new List<ModelItem>
        {
            Item(20, "Door", ps: ("Fire Rating", "EI30")),
            Item(21, "Door", ps: ("Fire Rating", "EI45")),
            Item(22, "Door", ps: ("Fire Rating", null)),
            Item(23, "Door")
        };
        s.Measures["warnings"] = 120;
        s.MeasureIds["warnings"] = Enumerable.Range(1000, 80).Select(i => (long)i).ToList();
        s.Measures["cad_imports"] = 0;
        return s;
    }

    private static OfficeStandard Office() => new OfficeStandard
    {
        Name = "Office",
        Rules =
        {
            new StandardRule { Id = "copies", Check = RuleCheck.Naming, Target = "views", Forbid = @"(?i)\bcopy\b|\(\d+\)\s*$",
                Fix = new JObject { ["find"] = @"(?i)\s*-?\s*copy(\s*\d+)?|\s*\(\d+\)\s*$", ["replace"] = "" } },
            new StandardRule { Id = "sheet-no", Check = RuleCheck.Value, Target = "sheets", Parameter = "Sheet Number", Pattern = @"^[A-Z]-\d{3}$", Severity = "error" },
            new StandardRule { Id = "sheet-no-set", Check = RuleCheck.Required, Target = "sheets", Parameter = "Sheet Number", Fix = new JObject { ["value"] = "X-000" } },
            new StandardRule { Id = "fire", Check = RuleCheck.Value, Target = "Doors", Parameter = "Fire Rating", Allowed = new List<string> { "EI30", "EI60" } },
            new StandardRule { Id = "fire-set", Check = RuleCheck.Required, Target = "Doors", Parameter = "Fire Rating", Fix = new JObject { ["value"] = "None" } },
            new StandardRule { Id = "plan-template", Check = RuleCheck.Template, ViewType = "FloorPlan", Severity = "info", Fix = new JObject { ["template"] = "Plan template" } },
            new StandardRule { Id = "warnings", Check = RuleCheck.Max, Measure = "warnings", Max = 50 },
            new StandardRule { Id = "cad", Check = RuleCheck.Max, Measure = "cad_imports", Max = 0 }
        }
    };

    [Fact]
    public void Audit_FindsEachKindOfProblem()
    {
        var report = StandardEngine.Audit(Office(), Snapshot(), maxIds: 30);
        var f = report.Findings.ToDictionary(x => x.Rule);

        Assert.Equal(new long[] { 2, 3 }, f["copies"].Ids);
        Assert.True(f["copies"].Fixable);
        Assert.Equal(new long[] { 11 }, f["sheet-no"].Ids);          // empty numbers are left to required
        Assert.Equal(new long[] { 12 }, f["sheet-no-set"].Ids);
        Assert.Equal(new long[] { 21 }, f["fire"].Ids);              // EI45 not allowed
        Assert.Equal(new long[] { 22, 23 }, f["fire-set"].Ids);      // empty, and no parameter at all
        Assert.Equal(new long[] { 2, 4 }, f["plan-template"].Ids);   // the section is not a floor plan
        Assert.Equal(120, f["warnings"].Count);
        Assert.Equal(30, f["warnings"].Ids.Count);
        Assert.Equal(50, f["warnings"].IdsOmitted);                  // the rest is counted, never hidden
        Assert.Contains("cad", report.Passed);
        Assert.Equal("error", report.Findings[0].Severity);          // errors first
        Assert.InRange(report.Score, 0, 99);
        Assert.Equal(8, report.RulesChecked);
    }

    [Fact]
    public void Audit_OnlyChosenRules_AndNeedsReadOnlyWhatTheyUse()
    {
        var only = new[] { "fire" };
        var needs = StandardEngine.Needs(Office(), only);
        Assert.Equal(new[] { "Doors" }, needs.Targets.Keys.ToArray());
        Assert.Equal(new[] { "Fire Rating" }, needs.Targets["Doors"].ToArray());
        Assert.Empty(needs.Measures);
        var report = StandardEngine.Audit(Office(), Snapshot(), only);
        Assert.Equal(1, report.RulesChecked);
        Assert.Single(report.Findings);
    }

    [Fact]
    public void Audit_CleanModelScores100_AndMissingMeasureIsSkippedNotPassed()
    {
        var standard = new OfficeStandard { Name = "x", Rules = { new StandardRule { Id = "g", Check = RuleCheck.Max, Measure = "groups", Max = 3 } } };
        var report = StandardEngine.Audit(standard, new ModelSnapshot());
        Assert.Empty(report.Passed);
        Assert.Single(report.Skipped);
        Assert.Equal(100, report.Score);
        Assert.Equal("A", report.Grade);
    }

    [Fact]
    public void PlanFixes_RenamesStayUnique_AndValuesAndTemplatesArePlanned()
    {
        var snapshot = Snapshot();
        // "L01 - Plan Copy 1" would become "L01 - Plan", which exists: it gets " 2".
        var notes = new List<string>();
        var actions = StandardEngine.PlanFixes(Office(), snapshot, null, notes);
        var renames = actions.Where(a => a.Kind == "rename").ToDictionary(a => a.Id, a => a.After);
        Assert.Equal("L01 - Plan 2", renames[2]);
        Assert.Equal("Section 1", renames[3]);
        Assert.Contains(actions, a => a.Kind == "set" && a.Id == 12 && a.After == "X-000");
        Assert.Contains(actions, a => a.Kind == "set" && a.Id == 22 && a.After == "None");
        Assert.DoesNotContain(actions, a => a.Id == 23);             // no parameter to fill: said in a note
        Assert.Contains(notes, n => n.Contains("fire-set") && n.Contains("no 'Fire Rating'"));
        Assert.Equal(2, actions.Count(a => a.Kind == "template"));
    }

    [Fact]
    public void PlanFixes_ANameTheFixCannotRepairIsReported()
    {
        var standard = new OfficeStandard
        {
            Name = "x",
            Rules = { new StandardRule { Id = "lv", Check = RuleCheck.Naming, Target = "levels", Pattern = @"^L\d{2}$", Fix = new JObject { ["prefix"] = "L" } } }
        };
        var s = new ModelSnapshot();
        s.Items["levels"] = new List<ModelItem> { Item(1, "01"), Item(2, "Roof"), Item(3, "L02") };
        var notes = new List<string>();
        var actions = StandardEngine.PlanFixes(standard, s, null, notes);
        Assert.Equal("L01", Assert.Single(actions).After);
        Assert.Contains(notes, n => n.StartsWith("lv: 1 name"));
    }

    [Fact]
    public void Validate_CatchesBrokenRules()
    {
        var standard = new OfficeStandard
        {
            Name = "",
            Rules =
            {
                new StandardRule { Id = "a", Check = "spelling" },
                new StandardRule { Id = "a", Check = RuleCheck.Naming, Target = "views", Pattern = "([" },
                new StandardRule { Id = "m", Check = RuleCheck.Max, Measure = "everything" },
                new StandardRule { Id = "v", Check = RuleCheck.Value, Target = "Doors", Parameter = "Mark" },
                new StandardRule { Id = "s", Check = RuleCheck.Max, Measure = "groups", Max = 1, Severity = "fatal" }
            }
        };
        var problems = StandardEngine.Validate(standard);
        Assert.Contains(problems, p => p.Contains("needs a name"));
        Assert.Contains(problems, p => p.Contains("check must be one of"));
        Assert.Contains(problems, p => p.Contains("Two rules have the id 'a'"));
        Assert.Contains(problems, p => p.Contains("bad regex"));
        Assert.Contains(problems, p => p.Contains("measure must be one of"));
        Assert.Contains(problems, p => p.Contains("value needs pattern or allowed"));
        Assert.Contains(problems, p => p.Contains("severity"));
        Assert.Empty(StandardEngine.Validate(OfficeStandard.Default()));
    }

    [Fact]
    public void Audit_ACatastrophicRegexIsSkippedInsteadOfHanging()
    {
        var standard = new OfficeStandard { Name = "x", Rules = { new StandardRule { Id = "slow", Check = RuleCheck.Naming, Target = "views", Pattern = @"^(a+)+$" } } };
        var s = new ModelSnapshot();
        s.Items["views"] = new List<ModelItem> { Item(1, new string('a', 40) + "!") };
        var clock = Stopwatch.StartNew();
        var report = StandardEngine.Audit(standard, s);
        Assert.True(clock.ElapsedMilliseconds < 5000, $"{clock.ElapsedMilliseconds} ms");
        Assert.Contains(report.Skipped, x => x.Contains("too long"));
    }

    [Theory]
    [InlineData(new[] { "A-101", "A-102", "A-201", "A-305", "Cover" }, @"^A-\d{3}$", 0.8)]
    [InlineData(new[] { "Level 01", "Level 02", "Level 03", "Level 10" }, @"^Level \d{2}$", 1.0)]
    [InlineData(new[] { "01 - Ground Floor", "02 - First Floor", "03 - Roof" }, @"^\d{2} - \p{L}[\p{L}' ]*$", 1.0)]
    [InlineData(new[] { "AR_FP_L01", "AR_FP_L02", "AR_RCP_L01" }, @"^AR_\p{Lu}+_L\d{2}$", 1.0)]
    public void LearnPattern_FindsTheShapeMostNamesShare(string[] names, string expected, double share)
    {
        var learned = StandardEngine.LearnPattern(names)!.Value;
        Assert.Equal(expected, learned.pattern);
        Assert.Equal(share, learned.share, 3);
        foreach (var n in names.Except(learned.outliers)) Assert.Matches(learned.pattern, n);
    }

    [Fact]
    public void LearnPattern_NoShapeForMostNames_GivesNothing()
    {
        Assert.Null(StandardEngine.LearnPattern(new[] { "A-101", "Plan", "x_1", "Section 3 b" }));
        Assert.Null(StandardEngine.LearnPattern(new[] { "A-101", "A-102" }));
    }

    [Fact]
    public void Store_SavesListsLoadsAndDeletes_BuiltInAlwaysThere()
    {
        var store = new StandardStore(Path.Combine(Path.GetTempPath(), "rf-std-" + Guid.NewGuid().ToString("N")));
        Assert.Equal(new[] { "RevitFlux basics" }, store.List());
        Assert.Equal("RevitFlux basics", store.Load(null)!.Name);
        store.Save(Office());
        Assert.Contains("Office", store.List());
        var back = store.Load("office")!;
        Assert.Equal(Office().Rules.Count, back.Rules.Count);
        Assert.Equal("Plan template", back.Rules.Single(r => r.Id == "plan-template").Fix!["template"]!.ToString());
        Assert.Throws<ArgumentException>(() => store.Save(new OfficeStandard { Name = "bad", Rules = { new StandardRule { Id = "x", Check = "nope" } } }));
        Assert.True(store.Delete("Office"));
        Assert.Null(store.Load("Office"));
        Directory.Delete(store.Folder, true);
    }

    /// <summary>Benchmark: the default standard plus naming and value rules on 200,000 elements.</summary>
    [Fact]
    public void Benchmark_LargeModel()
    {
        var s = new ModelSnapshot();
        var rnd = new Random(7);
        s.Items["views"] = Enumerable.Range(0, 20_000).Select(i => Item(i, i % 50 == 0 ? $"Plan {i} Copy 1" : $"L{i % 40:00} - Plan {i}", "FloorPlan")).ToList();
        s.Items["Doors"] = Enumerable.Range(0, 180_000).Select(i => Item(100_000 + i, "Door", ps: ("Fire Rating", rnd.Next(10) == 0 ? "EI45" : "EI30"))).ToList();
        foreach (var m in StandardEngine.KnownMeasures) { s.Measures[m] = 3; s.MeasureIds[m] = new List<long> { 1, 2, 3 }; }
        var standard = OfficeStandard.Default();
        standard.Rules.Add(new StandardRule { Id = "fire", Check = RuleCheck.Value, Target = "Doors", Parameter = "Fire Rating", Allowed = new List<string> { "EI30", "EI60" } });
        standard.Rules.Add(new StandardRule { Id = "plan-names", Check = RuleCheck.Naming, Target = "views", Pattern = @"^L\d{2} - Plan \d+$" });
        StandardEngine.Audit(standard, s); // warm up
        var clock = Stopwatch.StartNew();
        var report = StandardEngine.Audit(standard, s);
        var audit = clock.ElapsedMilliseconds;
        clock.Restart();
        var actions = StandardEngine.PlanFixes(standard, s, null, new List<string>());
        var plan = clock.ElapsedMilliseconds;
        _out.WriteLine($"audit {audit} ms, plan {plan} ms for 200,000 elements, {report.Findings.Count} findings, {actions.Count} fixes");
        Assert.Equal(400, report.Findings.Single(f => f.Rule == "view-copies").Count);
        Assert.Equal(400, actions.Count);
        Assert.True(audit < 3000, $"audit took {audit} ms");
        Assert.True(plan < 3000, $"plan took {plan} ms");
    }
}
