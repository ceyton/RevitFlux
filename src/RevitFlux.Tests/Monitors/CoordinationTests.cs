using Newtonsoft.Json.Linq;
using RevitFlux.Core.Memory;
using RevitFlux.Core.Monitors;
using RevitFlux.Core.Visibility;
using Xunit;

namespace RevitFlux.Tests.Monitors;

public class IssueBookTests
{
    private static readonly DateTime T0 = new(2026, 12, 17, 9, 0, 0);

    private static Finding Door(string uid, string view = "L1 Plan") => new()
    {
        Kind = MonitorKinds.UndocumentedDoors, Cause = "no door tags in " + view, CauseText = $"'{view}' shows doors but tags none",
        Element = uid, ElementId = uid.GetHashCode(), Views = { view }, Sheets = { "A-101" }, Evidence = $"door {uid} has no tag", Repair = "tag_elements in " + view
    };

    [Fact]
    public void Findings_WithOneRootCause_AreOneIssue()
    {
        var issues = IssueBook.Group(new[] { Door("d1"), Door("d2"), Door("d3"), Door("d4", "L2 Plan") }, T0);
        Assert.Equal(2, issues.Count);
        var l1 = issues.Single(i => i.Views.Contains("L1 Plan"));
        Assert.Equal(new[] { "d1", "d2", "d3" }, l1.Elements);
        Assert.Equal(new[] { "A-101" }, l1.Sheets);
        Assert.Equal(IssueBook.IssueId(MonitorKinds.UndocumentedDoors, "no door tags in L1 Plan"), l1.Id);
        Assert.Contains("tag_elements", l1.Repair);
    }

    [Fact]
    public void Merge_Resolves_Defers_AndExpiresExceptions_WhenTheirAssumptionsChange()
    {
        var book = new IssueBook();
        var prints = new Dictionary<string, string?> { ["d1"] = "a", ["d2"] = "b" };
        string? Print(string uid) => prints.TryGetValue(uid, out var p) ? p : null;
        var kinds = new[] { MonitorKinds.UndocumentedDoors };

        var first = book.Merge(IssueBook.Group(new[] { Door("d1"), Door("d2") }, T0), kinds, T0, Print);
        var id = Assert.Single(first.New);

        // Excepted: holds while d1 and d2 are unchanged.
        book.Issues[id].State = IssueState.Excepted;
        book.Issues[id].Exception = new IssueException { Reason = "tagged on the enlarged plan", Assumptions = { ["d1"] = "a", ["d2"] = "b" } };
        var second = book.Merge(IssueBook.Group(new[] { Door("d1"), Door("d2") }, T0.AddDays(1)), kinds, T0.AddDays(1), Print);
        Assert.Empty(second.Reopened);
        Assert.Equal(IssueState.Excepted, book.Issues[id].State);

        prints["d2"] = "moved";
        var third = book.Merge(IssueBook.Group(new[] { Door("d1"), Door("d2") }, T0.AddDays(2)), kinds, T0.AddDays(2), Print);
        Assert.Equal(new[] { id }, third.Reopened);
        Assert.Equal(IssueState.Open, book.Issues[id].State);
        Assert.Contains("expired", book.Issues[id].Note);

        // Deferred: quiet until its date, then open again.
        book.Issues[id].State = IssueState.Deferred;
        book.Issues[id].DeferredUntil = T0.AddDays(5);
        book.Merge(IssueBook.Group(new[] { Door("d1") }, T0.AddDays(3)), kinds, T0.AddDays(3), Print);
        Assert.Equal(IssueState.Deferred, book.Issues[id].State);
        book.Merge(IssueBook.Group(new[] { Door("d1") }, T0.AddDays(6)), kinds, T0.AddDays(6), Print);
        Assert.Equal(IssueState.Open, book.Issues[id].State);

        // Fixed in the model: resolves itself; another kind's issues are left alone.
        var other = new Issue { Id = "x", Kind = MonitorKinds.SheetDrift, State = IssueState.Open, LastSeen = T0.AddDays(6) };
        book.Issues["x"] = other;
        var fixedRun = book.Merge(new List<Issue>(), kinds, T0.AddDays(7), Print);
        Assert.Equal(new[] { id }, fixedRun.Resolved);
        Assert.Equal(IssueState.Open, book.Issues["x"].State);

        // Comes back: open with a note.
        var back = book.Merge(IssueBook.Group(new[] { Door("d1") }, T0.AddDays(8)), kinds, T0.AddDays(8), Print);
        Assert.Equal(new[] { id }, back.Reopened);
        Assert.Contains("came back", book.Issues[id].Note);
    }

    [Fact]
    public void Store_RoundTrips_PerModel()
    {
        var folder = Path.Combine(Path.GetTempPath(), "rf-mon-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new IssueStore(folder);
            store.Update("m1", b => b.Monitors.Add(new MonitorDef { Kind = MonitorKinds.BrokenTags, Scope = new MonitorScope { Levels = new() { "L1" } } }));
            Assert.Single(store.Load("m1").Monitors);
            Assert.Empty(store.Load("m2").Monitors);
            Assert.True(store.Load("m1").Monitors[0].Scope.HasLevel("l1"));
            Assert.False(store.Load("m1").Monitors[0].Scope.HasLevel("L2"));
            Assert.Equal("levels L1", store.Load("m1").Monitors[0].Scope.ToString());
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }
}

public class VisibilityTraceTests
{
    [Fact]
    public void SharedTemplate_IsNotTheFirstFix_WhenTheViewOrElementCanBeChanged()
    {
        var facts = new List<VisibilityFact>
        {
            new() { Check = "category", Hides = true, Holder = Holder.Template, Template = "Plan 1:100", TemplateUsers = 24, Target = "Doors", Detail = "category 'Doors' is off" },
            new() { Check = "element", Hides = true, Holder = Holder.Element, Detail = "hidden in this view" },
            new() { Check = "workset", Hides = false, Detail = "workset visible" }
        };
        var fix = VisibilityTrace.Narrowest(facts, out var others)!;
        Assert.Equal("unhide_element", fix.Action);
        var template = Assert.Single(others);
        Assert.Equal("template", template.Reach);
        Assert.Equal(24, template.Views);
        Assert.Contains("24 views", template.Text);
        Assert.False(template.Automatic);
    }

    [Fact]
    public void ViewSetting_IsFixedInTheView_TemplateOfOneView_InTheTemplate()
    {
        var own = VisibilityTrace.FixFor(new VisibilityFact { Check = "filter", Hides = true, Holder = Holder.View, Target = "Demolished" });
        Assert.Equal("filter_off", own.Action);
        Assert.True(own.Automatic);
        var single = VisibilityTrace.FixFor(new VisibilityFact { Check = "filter", Hides = true, Holder = Holder.Template, Template = "Only mine", TemplateUsers = 1, Target = "Demolished" });
        Assert.Equal("template", single.Reach);
        Assert.Null(single.Warning);
        Assert.Contains("this view only", single.Text);
    }

    [Fact]
    public void FixVisibility_PreviewsByDefault_AndAppliesOnlyWhenAsked()
    {
        var preview = RevitFlux.Core.Tools.PreviewPolicy.Normalize("fix_visibility", new JObject { ["elementId"] = 1 }, readOnlyTool: false);
        Assert.Equal(RevitFlux.Core.Tools.CallMode.Preview, preview.Mode);
        var apply = RevitFlux.Core.Tools.PreviewPolicy.Normalize("fix_visibility", new JObject { ["elementId"] = 1, ["dryRun"] = false }, readOnlyTool: false);
        Assert.Equal(RevitFlux.Core.Tools.CallMode.Apply, apply.Mode);
    }

    [Fact]
    public void Describe_SaysWhatIsKnown_AndWhatIsNot()
    {
        var visibleButCovered = VisibilityTrace.Describe(new List<VisibilityFact>
        {
            new() { Check = "category", Hides = false }, new() { Check = "crop", Hides = false, Certainty = Certainty.Likely }
        }, inView: false);
        Assert.Null(visibleButCovered["causes"]);
        Assert.Contains("covered", visibleButCovered["uncertain"]!.ToString());
        Assert.Equal("category, crop", visibleButCovered["checked"]!.ToString());

        var hostHidden = VisibilityTrace.Describe(new List<VisibilityFact>
        {
            new() { Check = "host", Hides = true, Holder = Holder.Other, Target = "123", Detail = "wall 123 is hidden in this view" }
        }, inView: false);
        Assert.Equal("other", hostHidden["causes"]![0]!["heldBy"]!.ToString());
        Assert.Contains("host", hostHidden["fix"]!["do"]!.ToString());
        Assert.Null(hostHidden["fix"]!["action"]);
    }
}

public class CorrectionLearnerTests
{
    private static CorrectionCase Case(int id, string chosen, string level, string? word = null, string suggested = "Door Tag") => new()
    {
        Id = id, Topic = "door tag type", Level = level, Category = "Doors", Words = word == null ? null : new List<string> { word },
        Suggested = suggested, Chosen = chosen
    };

    [Fact]
    public void ProposesTheNarrowestSharedScope_AndValidatesAgainstPriorCases()
    {
        var cases = new List<CorrectionCase>
        {
            Case(1, "Door Tag Small", "L3", "Office"), Case(2, "Door Tag Small", "L3", "Office"), Case(3, "Door Tag Small", "L3", "Office"),
            Case(4, "Door Tag", "L2", "Office", suggested: "Door Tag")
        };
        var p = CorrectionLearner.Propose("Door Tag Type", cases, new List<LearnedRuleVersion>());
        Assert.NotNull(p.Rule);
        Assert.Empty(p.Failures);
        Assert.Equal("Door Tag Small", p.Rule!.Value);
        Assert.Equal(new[] { "L3" }, p.Rule.Scope.Levels);
        Assert.Equal(new[] { "Doors" }, p.Rule.Scope.Categories);
        Assert.Equal(new[] { 1, 2, 3 }, p.Rule.Positive);
        Assert.Equal(new[] { 4 }, p.Rule.Negative);
        Assert.Equal(1, p.Rule.Version);
        var d = CorrectionLearner.AsDecision(p.Rule);
        Assert.False(d.Approved);
        Assert.Equal("learned", d.Origin);
        Assert.Contains("v1", d.Reason);

        var next = CorrectionLearner.Propose("door tag type", cases, new List<LearnedRuleVersion> { p.Rule });
        Assert.Equal(2, next.Rule!.Version);
    }

    [Fact]
    public void ARuleThatGetsAPriorCaseWrong_IsReported_AndOneCorrection_IsNotARule()
    {
        // Same level and word, but the architect chose differently once: the scope cannot separate them.
        var cases = new List<CorrectionCase> { Case(1, "Door Tag Small", "L3"), Case(2, "Door Tag Small", "L3"), Case(3, "Door Tag Large", "L3") };
        var p = CorrectionLearner.Propose("door tag type", cases, new List<LearnedRuleVersion>());
        Assert.Contains(p.Failures, f => f.StartsWith("case 3"));

        var one = CorrectionLearner.Propose("door tag type", new List<CorrectionCase> { Case(1, "Door Tag Small", "L3") }, new List<LearnedRuleVersion>());
        Assert.Null(one.Rule);
        Assert.Contains("at least 2", one.Notes[0]);
        Assert.Contains("no corrections", CorrectionLearner.Propose("ceiling", cases, new List<LearnedRuleVersion>()).Notes[0]);
    }
}

public class CorrectionActionsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rf-learn-" + Guid.NewGuid().ToString("N"));
    private const string Key = "Hotel-0a1b2c3d4e5f";
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    private static RevitFlux.Core.Session.CortexSession Session(bool yes) =>
        new(new RevitFlux.Core.Session.SessionStore()) { DocumentToken = "doc-A", CriticalConfirmAction = (_, _, _) => yes };

    private static Newtonsoft.Json.Linq.JObject Ok(RevitFlux.Core.Results.CortexResult<object> r)
    {
        Assert.True(r.Success, r.Error?.Message);
        return Newtonsoft.Json.Linq.JObject.FromObject(r.Data!);
    }

    private static Newtonsoft.Json.Linq.JObject Rec(string level, string chosen) => new()
    {
        ["action"] = "record", ["topic"] = "door tag type", ["suggested"] = "Door Tag", ["chosen"] = chosen,
        ["context"] = new Newtonsoft.Json.Linq.JObject { ["level"] = level, ["category"] = "Doors", ["element"] = "door-" + level + chosen.Length }
    };

    [Fact]
    public void NothingIsRecorded_WithoutConsent_ThenLearnPromoteExplainReverse()
    {
        var memory = new ProjectMemory(_dir);
        var yes = Session(true);
        Assert.False(CorrectionActions.Execute(Rec("L3", "Door Tag Small"), yes, memory, Key).Success);
        Assert.Null(memory.Load(Key).Corrections);
        Assert.False(CorrectionActions.Execute(new() { ["action"] = "consent" }, Session(false), memory, Key).Success);
        Ok(CorrectionActions.Execute(new() { ["action"] = "consent" }, yes, memory, Key));

        Ok(CorrectionActions.Execute(Rec("L3", "Door Tag Small"), yes, memory, Key));
        Ok(CorrectionActions.Execute(Rec("L3", "Door Tag Small"), yes, memory, Key));
        Ok(CorrectionActions.Execute(Rec("L2", "Door Tag"), yes, memory, Key));
        var proposal = Ok(CorrectionActions.Execute(new() { ["action"] = "propose", ["topic"] = "door tag type" }, yes, memory, Key));
        Assert.Equal("level L3, Doors", proposal["where"]!.ToString());
        Assert.Null(proposal["failures"]);

        Assert.False(CorrectionActions.Execute(new() { ["action"] = "promote", ["topic"] = "door tag type" }, Session(false), memory, Key).Success);
        var promoted = Ok(CorrectionActions.Execute(new() { ["action"] = "promote", ["topic"] = "door tag type" }, yes, memory, Key));
        var id = promoted["decision"]!.Value<int>();
        var decision = memory.Load(Key).Decisions.Single(d => d.Id == id);
        Assert.False(decision.Approved);
        Assert.Equal("learned", decision.Origin);

        var why = Ok(CorrectionActions.Execute(new() { ["action"] = "why", ["topic"] = "door tag type", ["context"] = new Newtonsoft.Json.Linq.JObject { ["level"] = "L3", ["category"] = "Doors" } }, yes, memory, Key));
        Assert.Equal("Door Tag Small", why["suggests"]!.ToString());
        Assert.Equal(2, ((Newtonsoft.Json.Linq.JArray)why["learnedFrom"]!).Count);
        Assert.Single((Newtonsoft.Json.Linq.JArray)why["notWhere"]!);

        // A second promotion supersedes the first; reversing it brings the first back.
        Ok(CorrectionActions.Execute(Rec("L3", "Door Tag Small"), yes, memory, Key));
        var second = Ok(CorrectionActions.Execute(new() { ["action"] = "promote", ["topic"] = "door tag type" }, yes, memory, Key))["decision"]!.Value<int>();
        Assert.Equal(DecisionStatus.Superseded, memory.Load(Key).Decisions.Single(d => d.Id == id).Status);
        Ok(CorrectionActions.Execute(new() { ["action"] = "reverse", ["id"] = second }, yes, memory, Key));
        Assert.Equal(DecisionStatus.Active, memory.Load(Key).Decisions.Single(d => d.Id == id).Status);
        Assert.Equal(DecisionStatus.Superseded, memory.Load(Key).Decisions.Single(d => d.Id == second).Status);

        Ok(CorrectionActions.Execute(new() { ["action"] = "revoke" }, yes, memory, Key));
        Assert.Null(memory.Load(Key).Corrections);
        Assert.False(CorrectionActions.Execute(Rec("L3", "Door Tag Small"), yes, memory, Key).Success);
    }

    [Fact]
    public void ARuleThatWouldGetAPriorCaseWrong_IsNotPromoted()
    {
        var memory = new ProjectMemory(_dir);
        var yes = Session(true);
        Ok(CorrectionActions.Execute(new() { ["action"] = "consent" }, yes, memory, Key));
        Ok(CorrectionActions.Execute(Rec("L3", "Door Tag Small"), yes, memory, Key));
        Ok(CorrectionActions.Execute(Rec("L3", "Door Tag Small"), yes, memory, Key));
        Ok(CorrectionActions.Execute(Rec("L3", "Door Tag Large"), yes, memory, Key));
        var r = CorrectionActions.Execute(new() { ["action"] = "promote", ["topic"] = "door tag type" }, yes, memory, Key);
        Assert.False(r.Success);
        Assert.Contains("prior case", r.Error!.Message);
        Assert.Empty(memory.Load(Key).Decisions);
    }
}
