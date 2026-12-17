using RevitFlux.Core.Facades;
using RevitFlux.Core.Packages;
using Xunit;

namespace RevitFlux.Tests.Facades;

/// <summary>A 24 m × 12 m façade facing south, grids A-D at 6 m bays, an entrance 9000-10800 mm, windows.</summary>
internal static class FacadeFixture
{
    public static FacadeInfo Facade(double gridC = 13200) => new()
    {
        UniqueId = "wall-1", Name = "South", Origin = new P2(1000, 2000), Direction = new P2(1, 0), Outward = new P2(0, -1),
        Length = 24000, Height = 12000, BaseZ = 0, Bearing = 180, Fingerprint = "f-wall",
        Grids =
        {
            new FacadeGrid { Name = "A", U = 1200 }, new FacadeGrid { Name = "B", U = 7200 },
            new FacadeGrid { Name = "C", U = gridC }, new FacadeGrid { Name = "D", U = 19200, Link = "Structure.rvt" }
        },
        Openings =
        {
            new FacadeOpening { Kind = "door", Name = "Entrance", U0 = 9000, U1 = 10800, V0 = 0, V1 = 2400 },
            new FacadeOpening { Kind = "window", Name = "W1", U0 = 2000, U1 = 3500, V0 = 900, V1 = 2400 }
        }
    };

    public static FinSettings Settings() => new() { Spacing = 1200, Depth = 300, Width = 50, Corner = 600 };
}

public class FinGeneratorTests
{
    [Fact]
    public void ThreeOptions_AreDeterministic_KeepEntrancesAndCornersClear_AndAreCompared()
    {
        var facade = FacadeFixture.Facade();
        var a = FinGenerator.Study(facade, FinGenerator.DefaultVariants(FacadeFixture.Settings()));
        var b = FinGenerator.Study(facade, FinGenerator.DefaultVariants(FacadeFixture.Settings()));
        Assert.Equal(new[] { "even", "bays", "module" }, a.Select(o => o.Name));
        Assert.Equal(a.Select(o => o.Digest), b.Select(o => o.Digest));
        foreach (var o in a)
        {
            Assert.False(o.Infeasible);
            Assert.True(o.Metrics.Count > 10);
            Assert.All(o.Fins, f => Assert.False(f.U + 25 > 9000 - 300 && f.U - 25 < 10800 + 300, $"{o.Name} {f.Key} at {f.U} is in the entrance zone"));
            Assert.All(o.Fins, f => Assert.InRange(f.U, 600, 23400));
            Assert.True(o.Metrics.ClearanceConflicts > 0);
            Assert.Contains(o.Unresolved, u => u.Contains("gap"));
            Assert.Equal(Math.Round(o.Fins.Sum(f => 0.3 * 0.05 * 12), 3), o.Metrics.VolumeM3);
        }
        // On the bays layout, every grid outside the entrance has its own fin.
        var bays = a.Single(o => o.Name == "bays");
        foreach (var g in new[] { "A", "B", "C", "D" })
            Assert.Contains(bays.Fins, f => f.Key == "@" + g && f.U == facade.Grids.Single(x => x.Name == g).U);
        var module = a.Single(o => o.Name == "module").Fins;
        Assert.Single(module.Zip(module.Skip(1), (x, y) => Math.Round(y.U - x.U)).Where(g => g < 1300).Distinct());

        var json = FinReport.Compare(a);
        Assert.Equal(3, ((Newtonsoft.Json.Linq.JArray)json["options"]!).Count);
        Assert.Contains("daylight", json["notAssessed"]!.ToString());
        var svg = FinReport.Svg(facade, a);
        Assert.StartsWith("<svg", svg);
        Assert.Contains("bays:", svg);
    }

    [Fact]
    public void Infeasible_Options_SayWhy()
    {
        var facade = FacadeFixture.Facade();
        var s = FacadeFixture.Settings(); s.Corner = 12500;
        var o = FinGenerator.Generate(facade, s);
        Assert.True(o.Infeasible);
        Assert.Contains("corner", o.Unresolved[0]);
        s = FacadeFixture.Settings(); s.Spacing = 80;
        Assert.Contains("two fin widths", FinGenerator.Generate(facade, s).Unresolved[0]);
        s = FacadeFixture.Settings(); s.Strategy = "spiral";
        Assert.Contains("unknown strategy", FinGenerator.Generate(facade, s).Unresolved[0]);
        s = FacadeFixture.Settings(); s.Clearance = 30000;
        Assert.Contains("clear zone", FinGenerator.Generate(facade, s).Unresolved[0]);
    }

    [Fact]
    public void MovingOneGrid_ChangesOnlyTheBaysBesideIt()
    {
        var settings = FacadeFixture.Settings(); settings.Strategy = "bays";
        var before = FinGenerator.Generate(FacadeFixture.Facade(), settings);
        var after = FinGenerator.Generate(FacadeFixture.Facade(gridC: 13800), settings);
        var changed = after.Fins.Where(f => before.Fins.FirstOrDefault(b => b.Key == f.Key) is not { } b || !b.SameShape(f)).Select(f => f.Bay)
            .Concat(before.Fins.Where(b => after.Fins.All(f => f.Key != b.Key)).Select(b => b.Bay)).Distinct().OrderBy(x => x).ToList();
        Assert.Equal(new[] { "B|C", "C|D" }, changed);
        // Every fin of an unrelated bay keeps its key and place.
        foreach (var f in before.Fins.Where(f => f.Bay is "start|A" or "A|B" or "D|end"))
            Assert.True(after.Fins.Single(x => x.Key == f.Key).SameShape(f));
    }

    [Fact]
    public void LockedBay_And_Overrides_Survive_AnotherSpacing()
    {
        var facade = FacadeFixture.Facade();
        var settings = FacadeFixture.Settings(); settings.Strategy = "bays";
        var first = FinGenerator.Generate(facade, settings);
        var overrides = new FinOverrides { LockedBays = { "A|B" }, Fins = { ["C|D#2"] = new FinOverride { Depth = 600 }, ["C|D#3"] = new FinOverride { Omit = true } } };
        settings.Spacing = 900;
        var second = FinGenerator.Generate(facade, settings, overrides, first.Fins);
        Assert.Equal(first.Fins.Where(f => f.Bay == "A|B").Select(f => (f.Key, f.U)), second.Fins.Where(f => f.Bay == "A|B").Select(f => (f.Key, f.U)));
        Assert.All(second.Fins.Where(f => f.Bay == "A|B"), f => Assert.Equal("locked", f.Source));
        Assert.Equal(600, second.Fins.Single(f => f.Key == "C|D#2").Depth);
        Assert.DoesNotContain(second.Fins, f => f.Key == "C|D#3");
        Assert.True(second.Fins.Count(f => f.Bay == "B|C") > first.Fins.Count(f => f.Bay == "B|C"));
        Assert.Contains("locked", second.Bays.Single(b => b.Key == "A|B").Flags);

        var gone = FinGenerator.Generate(facade, settings, new FinOverrides { LockedBays = { "X|Y" } }, first.Fins);
        Assert.Contains(gone.Unresolved, u => u.Contains("X|Y") && u.Contains("no longer exists"));
    }
}

public class FinReconcilerTests
{
    private static FacadeStudy Built(FinOption option, FacadeInfo facade) => new()
    {
        FacadeUid = facade.UniqueId, FacadeFingerprint = facade.Fingerprint, Option = option.Name,
        Fins = option.Fins.ToDictionary(f => f.Key, f => new FinRecord { Fin = f, ElementUid = "el-" + f.Key, Fingerprint = "fp-" + f.Key })
    };

    private static string? Same(string uid) => "fp-" + uid.Substring(3);

    [Fact]
    public void UnchangedRerun_WritesNothing_GridMove_TouchesTwoBays()
    {
        var facade = FacadeFixture.Facade();
        var settings = FacadeFixture.Settings(); settings.Strategy = "bays";
        var option = FinGenerator.Generate(facade, settings);
        var study = Built(option, facade);
        var rerun = FinReconciler.Plan(FinGenerator.Generate(facade, settings), study, Same, facade);
        Assert.Equal(0, rerun.Writes);
        Assert.All(rerun.Steps, s => Assert.Equal(FinAction.Keep, s.Action));

        var moved = FacadeFixture.Facade(gridC: 13800);
        var plan = FinReconciler.Plan(FinGenerator.Generate(moved, settings), study, Same, moved);
        Assert.True(plan.Writes > 0);
        Assert.Equal(new[] { "B|C", "C|D" }, plan.AffectedBays);
        // Fins that only moved are updated in place: same element, no delete and create.
        Assert.Contains(plan.Steps, s => s.Action == FinAction.Update && s.Key == "@C");
    }

    [Fact]
    public void HandEdits_AreKept_DeletedFins_NotRemade_UnlessAsked()
    {
        var facade = FacadeFixture.Facade();
        var settings = FacadeFixture.Settings(); settings.Strategy = "even";
        var option = FinGenerator.Generate(facade, settings);
        var study = Built(option, facade);
        string? Current(string uid) => uid == "el-e#1" ? "fp-edited" : uid == "el-e#2" ? null : Same(uid);
        var plan = FinReconciler.Plan(option, study, Current, facade);
        Assert.Equal(FinAction.HandEdited, plan.Steps.Single(s => s.Key == "e#1").Action);
        Assert.Equal(FinAction.Missing, plan.Steps.Single(s => s.Key == "e#2").Action);
        Assert.Equal(0, plan.Writes);
        var forced = FinReconciler.Plan(option, study, Current, facade, replaceEdited: true, restore: true);
        Assert.Equal(FinAction.Update, forced.Steps.Single(s => s.Key == "e#1").Action);
        Assert.Equal(FinAction.Create, forced.Steps.Single(s => s.Key == "e#2").Action);

        // Another option replaces this one: the old fins are deleted, a hand-edited one is kept.
        settings.Strategy = "module";
        var other = FinReconciler.Plan(FinGenerator.Generate(facade, settings), study, Current, facade);
        Assert.Contains(other.Steps, s => s.Action == FinAction.Delete);
        Assert.Equal(FinAction.HandEdited, other.Steps.Single(s => s.Key == "e#1").Action);
        Assert.DoesNotContain(other.Steps, s => s.Key == "e#2");
    }

    [Fact]
    public void MovedFacade_UpdatesEveryFin()
    {
        var facade = FacadeFixture.Facade();
        var option = FinGenerator.Generate(facade, FacadeFixture.Settings());
        var study = Built(option, facade);
        facade.Fingerprint = "f-moved";
        var plan = FinReconciler.Plan(FinGenerator.Generate(facade, FacadeFixture.Settings()), study, Same, facade);
        Assert.All(plan.Steps, s => Assert.Equal(FinAction.Update, s.Action));
    }

    [Fact]
    public void Store_RoundTrips_PerModelAndFacade()
    {
        var folder = Path.Combine(Path.GetTempPath(), "rf-fac-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FacadeStore(folder);
            store.Update("m", "wall-1", s => { s.Option = "bays"; s.Overrides.LockedBays.Add("A|B"); s.Version++; });
            Assert.Equal("bays", store.Load("m", "wall-1").Option);
            Assert.Equal(new[] { "A|B" }, store.Load("m", "wall-1").Overrides.LockedBays);
            Assert.Null(store.Load("m", "wall-2").Option);
            Assert.Null(store.Load("other", "wall-1").Option);
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    [Fact]
    public void Orientation_FromBearing()
    {
        Assert.Equal("S", FacadeFixture.Facade().Orientation);
        Assert.Equal("unknown", new FacadeInfo().Orientation);
    }
}

public class FacadePolicyTests
{
    [Theory]
    [InlineData("study", false)]
    [InlineData("resolve", false)]
    [InlineData("lock", false)]
    [InlineData("apply", true)]
    public void OnlyApplyWrites_AndPreviewsByDefault(string action, bool writes)
    {
        var decision = RevitFlux.Core.Tools.PreviewPolicy.Normalize("facade_fins", new Newtonsoft.Json.Linq.JObject { ["action"] = action }, readOnlyTool: false);
        Assert.Null(decision.Error);
        Assert.Equal(writes ? RevitFlux.Core.Tools.CallMode.Preview : RevitFlux.Core.Tools.CallMode.Read, decision.Mode);
    }
}
