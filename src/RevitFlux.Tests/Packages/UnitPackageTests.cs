using RevitFlux.Core.Packages;
using RevitFlux.Core.Workflows;
using Xunit;

namespace RevitFlux.Tests.Packages;

/// <summary>A unit 6 m wide and 12 m deep whose front faces south, and copies of it turned, mirrored and resized.</summary>
public class UnitPackageTests
{
    private static UnitInfo Unit(string number, double turn = 0, bool mirror = false, double width = 6000, double depth = 12000, double dx = 0, double dy = 0) => new UnitInfo
    {
        Number = number, Name = "", Level = "L1", Mirrored = mirror, Front = -90 + turn, Set = "Middle",
        Outline = new[] { new P2(0, 0), new P2(width, 0), new P2(width, depth), new P2(0, depth) }
            .Select(p => p.Rotate(turn * Math.PI / 180) + new P2(dx, dy)).ToList()
    };

    private static UnitFrame Frame(UnitInfo u) => UnitFrame.Of(u, out _)!;

    private static ViewPlace Plan(double left = -500, double right = 6500, double bottom = -1000, double top = 12500) =>
        new ViewPlace { Axis = new P2(0, 1), Left = left, RightEdge = right, Bottom = bottom, Top = top };

    /// <summary>Looks at the left side wall from 2 m inside; its drawing reaches from the front to the back.</summary>
    private static ViewPlace LeftWall() => new ViewPlace
    {
        Upright = true, Axis = new P2(-1, 0), Left = -200, RightEdge = 12200, Bottom = -100, Top = 4000, Plane = -2000, Far = 300
    };

    private static void Near(P2 want, P2 got) => Assert.True((want - got).Length < 0.01, $"want {want}, got {got}");

    [Fact]
    public void Frame_YRunsFromTheFrontInward_AndAMirroredUnitHasItsLeftOnTheRight()
    {
        Near(new P2(0, 1), Frame(Unit("1")).Into);
        Near(new P2(1, 0), Frame(Unit("1")).Side);
        Near(new P2(-1, 0), Frame(Unit("1", mirror: true)).Side);
        // Front given roughly: the side that faces it decides.
        var rough = Unit("1"); rough.Front = -70;
        Near(new P2(0, 1), Frame(rough).Into);
        // The outline's direction does not matter.
        var back = Unit("1"); back.Outline.Reverse();
        Near(new P2(0, 1), Frame(back).Into);
        Assert.Equal(6000, Frame(Unit("1", 35)).Width, 3);
        Assert.Equal(12000, Frame(Unit("1", 35)).Depth, 3);
    }

    [Fact]
    public void Frame_WithoutAFront_SaysWhatIsMissing()
    {
        var unit = Unit("1"); unit.Front = null;
        Assert.Null(UnitFrame.Of(unit, out var why));
        Assert.Contains("front", why);
        unit.Outline.Clear();
        Assert.Null(UnitFrame.Of(unit, out why));
        Assert.Contains("outline", why);
    }

    [Fact]
    public void Plan_OnTheSampleItself_IsWhereItWas()
    {
        foreach (var sample in new[] { Unit("1"), Unit("1", mirror: true) })
        {
            var place = ViewRule.Learn(Plan(left: -300, right: 6900), Frame(sample)).On(Frame(sample), out _);
            Near(new P2(0, 1), place.Axis);
            Assert.Equal(new[] { -300, 6900, -1000, 12500.0 }, new[] { place.Left, place.RightEdge, place.Bottom, place.Top });
        }
    }

    [Fact]
    public void Plan_TurnsWithTheUnit_AndKeepsItsMarginsOnABiggerOne()
    {
        var rule = ViewRule.Learn(Plan(), Frame(Unit("1")));
        var place = rule.On(Frame(Unit("2", 35, dx: 40000, width: 8000)), out _);
        Near(new P2(0, 1).Rotate(35 * Math.PI / 180), place.Axis);
        Assert.Equal(9000, place.Wide, 3);
        Assert.Equal(13500, place.High, 3);
        // The crop's lower left corner is the sample's, turned and moved.
        Near(new P2(-500, -1000).Rotate(35 * Math.PI / 180) + new P2(40000, 0), place.Point(place.Left, place.Bottom));
    }

    [Fact]
    public void Plan_OnAMirroredUnit_HasTheMarginsSwapped()
    {
        var place = ViewRule.Learn(Plan(left: -200, right: 6900), Frame(Unit("1"))).On(Frame(Unit("2", mirror: true)), out _);
        Assert.Equal(-900, place.Left, 3);
        Assert.Equal(6200, place.RightEdge, 3);
        Near(new P2(0, 1), place.Axis);
    }

    [Fact]
    public void Plan_LeftSquareToTheProjectOnATurnedSample_StaysSquare()
    {
        var sample = Unit("1", 35);
        var seen = Plan(-9000, 9000, -2000, 15000);
        var place = ViewRule.Learn(seen, Frame(sample)).On(Frame(Unit("2", 50, dx: 30000)), out _);
        Near(new P2(0, 1), place.Axis);
        var unit = Frame(Unit("2", 50, dx: 30000));
        Assert.True(place.Left < unit.Reach(place.Right).Lo && place.RightEdge > unit.Reach(place.Right).Hi);
    }

    [Fact]
    public void Section_OfTheLeftWall_LooksAtTheRightWallOfAMirroredUnit()
    {
        var rule = ViewRule.Learn(LeftWall(), Frame(Unit("1")));
        var same = rule.On(Frame(Unit("1")), out _);
        Near(new P2(-1, 0), same.Axis);
        Assert.Equal(new[] { -200, 12200, -100, 4000, -2000, 300.0 }, new[] { same.Left, same.RightEdge, same.Bottom, same.Top, same.Plane, same.Far!.Value }.Select(v => Math.Round(v, 3)));

        var mirrored = rule.On(Frame(Unit("2", mirror: true)), out _);
        Near(new P2(1, 0), mirrored.Axis);
        Near(new P2(0, -1), mirrored.Right);
        // 2 m from the wall at x = 6000, seen to 300 behind it.
        Assert.Equal(4000, mirrored.Plane, 3);
        Assert.Equal(6300, mirrored.Far!.Value, 3);
        Assert.Equal(-12200, mirrored.Left, 3);
        Assert.Equal(200, mirrored.RightEdge, 3);
        Assert.Equal(new[] { -100, 4000.0 }, new[] { mirrored.Bottom, mirrored.Top });
    }

    [Fact]
    public void Shape_FollowsTheNewOutline()
    {
        var seen = Plan(-500, 6500, -500, 12500);
        seen.Shape = new List<P2> { new(-500, -500), new(6500, -500), new(6500, 12500), new(-500, 12500) };
        var rule = ViewRule.Learn(seen, Frame(Unit("1")));
        Assert.Equal(500, rule.Follow);
        var other = Unit("2");
        other.Outline = new List<P2> { new(0, 0), new(6000, 0), new(6000, 6000), new(3000, 6000), new(3000, 12000), new(0, 12000) };
        var place = rule.On(Frame(other), out var note);
        Assert.Null(note);
        Assert.Equal(6, place.Shape!.Count);
        Assert.Contains(place.Shape, p => (p - new P2(3500, 6500)).Length < 0.01);
        Assert.Equal(12500, place.Top, 3);
    }

    [Fact]
    public void Shape_ThatWouldCrossItself_FallsBackToARectangleAndSaysSo()
    {
        var seen = Plan(-500, 6500, -500, 12500);
        seen.Shape = new List<P2>();
        var rule = ViewRule.Learn(seen, Frame(Unit("1")));
        var slot = Unit("2");
        // A 600 mm wide slot closes when both its sides move 500 mm.
        slot.Outline = new List<P2> { new(0, 0), new(6000, 0), new(6000, 12000), new(3300, 12000), new(3300, 6000), new(2700, 6000), new(2700, 12000), new(0, 12000) };
        var place = rule.On(Frame(slot), out var note);
        Assert.Null(place.Shape);
        Assert.Contains("rectangle", note);
        Assert.Equal(7000, place.Wide, 3);
    }

    [Theory]
    [InlineData("U-12 Floor plan", "{unit} Floor plan")]
    [InlineData("A-U-12-03", "A-{unit}-03")]
    [InlineData("Plan U-120", "Plan U-120")]
    [InlineData("Cafe One front", "{name} front")]
    public void Names_ReplaceWholeNumbersOnly(string text, string pattern) =>
        Assert.Equal(pattern, UnitNames.Pattern(text, new UnitInfo { Number = "U-12", Name = "Cafe One" }));

    [Fact]
    public void Guess_SortsPlansByWhatTheyShow()
    {
        var frame = Frame(Unit("1"));
        string Kind(string what, ViewPlace? place, bool carries = false) => UnitSet.Guess(what, carries, place, frame).Kind;
        Assert.Equal(UnitKinds.Moved, Kind("plan", Plan()));
        Assert.Equal(UnitKinds.Context, Kind("plan", Plan(-50000, 50000, -50000, 50000)));
        Assert.Equal(UnitKinds.Context, Kind("plan", null));
        Assert.Equal(UnitKinds.Manual, Kind("plan", Plan(1000, 3000, 1000, 3000)));
        Assert.Equal(UnitKinds.Filtered, Kind("schedule", null, true));
        Assert.Equal(UnitKinds.Shared, Kind("schedule", null));
        Assert.Equal(UnitKinds.Manual, Kind("other", null));
        Assert.All(new[] { "plan", "section", "elevation", "schedule", "legend", "drafting", "text", "symbol", "lines", "other" },
            w => Assert.Contains(UnitSet.Guess(w, false, null, frame).Kind, UnitKinds.For(w)));
    }

    // ---------- plan ----------

    private static UnitSet Set()
    {
        var sample = Unit("1");
        var frame = Frame(sample);
        return new UnitSet
        {
            Name = "Middle", Model = "m", Sample = sample,
            Sheets =
            {
                new UnitSheet
                {
                    Uid = "s1", Number = "A-1-01", Name = "Unit 1 plan", NumberPattern = "A-{unit}-01", NamePattern = "Unit {unit} plan", Paper = new Rect2(0, 0, 420, 297),
                    Items =
                    {
                        new UnitItem { Key = "1.1", Kind = UnitKinds.Moved, What = "plan", Name = "1 Plan", NamePattern = "{unit} Plan", ViewUid = "v1", Scale = 100, Box = Rect2.Around(100, 150, 70, 135), Rule = ViewRule.Learn(Plan(), frame), Drawn = new SortedDictionary<string, int> { ["Door Tags"] = 3 } },
                        new UnitItem { Key = "1.2", Kind = UnitKinds.Shared, What = "legend", Name = "Legend", ViewUid = "v2", Box = new Rect2(150, 100, 200, 200) },
                        new UnitItem { Key = "1.3", Kind = UnitKinds.Manual, What = "lines", Name = "4 lines", Why = "drawn by hand on the sheet" }
                    }
                },
                new UnitSheet
                {
                    Uid = "s2", Number = "A-1-02", Name = "Unit 1 sections", NumberPattern = "A-{unit}-02", NamePattern = "Unit {unit} sections", Paper = new Rect2(0, 0, 420, 297),
                    Items =
                    {
                        new UnitItem { Key = "2.1", Kind = UnitKinds.Moved, What = "section", Name = "1 Section", NamePattern = "{unit} Section", ViewUid = "v3", Scale = 100, Box = Rect2.Around(150, 150, 124, 41), Rule = ViewRule.Learn(LeftWall(), frame) },
                        new UnitItem { Key = "2.2", Kind = UnitKinds.Filtered, What = "schedule", Name = "1 Doors", NamePattern = "{unit} Doors", ViewUid = "v4", Box = new Rect2(300, 100, 400, 200) }
                    }
                }
            }
        };
    }

    private static UnitContext Context() => new UnitContext { Model = "m", Levels = { "L1" }, SheetNumbers = { "A-1-01", "A-1-02" } };

    [Fact]
    public void Plan_TurnedAndMirroredUnits_AreReady_WithSheetsAndViewsNamed()
    {
        foreach (var unit in new[] { Unit("2", 35), Unit("3", mirror: true) })
        {
            var plan = UnitPlanner.Plan(Set(), unit, null, Context());
            Assert.Equal(UnitStatus.Ready, plan.Status);
            Assert.Equal($"A-{unit.Number}-01", plan.Sheets[0].Number);
            Assert.Equal(new[] { $"{unit.Number} Plan", "" }, plan.Sheets[0].Items.Select(i => i.Name));
            Assert.Equal($"{unit.Number} Doors", plan.Sheets[1].Items[1].Name);
        }
    }

    [Fact]
    public void Plan_ALargerUnit_NeedsALook_WhenItReachesItsNeighbourOrLeavesTheSheet()
    {
        var plan = UnitPlanner.Plan(Set(), Unit("2", width: 9600), null, Context());
        Assert.Equal(UnitStatus.Look, plan.Status);
        Assert.Contains(plan.Why, w => w.Contains("overlap") && w.Contains("Legend"));
        Assert.Contains(plan.Notes, n => n.Contains("9.6 m wide"));
        Assert.Contains(UnitPlanner.Plan(Set(), Unit("2", depth: 32000), null, Context()).Why, w => w.Contains("larger than the sheet"));
    }

    [Fact]
    public void Plan_BlocksWhatExists_AndWhatIsMissing()
    {
        string Why(Action<UnitContext>? c = null, Action<UnitInfo>? u = null, Action<UnitSet>? s = null)
        {
            var context = Context(); var unit = Unit("2"); var set = Set();
            c?.Invoke(context); u?.Invoke(unit); s?.Invoke(set);
            var plan = UnitPlanner.Plan(set, unit, null, context);
            Assert.Equal(UnitStatus.Blocked, plan.Status);
            return string.Join(";", plan.Why);
        }
        Assert.Contains("taken", Why(c => c.SheetNumbers.Add("a-2-01")));
        Assert.Contains("exists", Why(c => c.ViewNames.Add("2 Section")));
        Assert.Contains("gone", Why(c => c.Exists = id => id != "v2"));
        Assert.Contains("link", Why(c => c.Unread["2"] = "its link is not loaded"));
        Assert.Contains("front", Why(u: u => u.Front = null));
        Assert.Contains("level", Why(u: u => u.Level = "L9"));
        Assert.Contains("numberPattern", Why(s: s => s.Sheets[0].NumberPattern = "A-01"));
        Assert.Contains("two views", Why(s: s => s.Sheets[1].Items[1].NamePattern = "{unit} Plan"));
    }

    [Fact]
    public void Plan_AUnitWithoutAName_NeedsALook_WhenTheSampleUsesOne()
    {
        var set = Set();
        set.Sheets[0].NamePattern = "{name} {unit}";
        Assert.Contains("no name", UnitPlanner.Plan(set, Unit("2"), null, Context()).Why.Single());
        var named = Unit("2"); named.Name = "Cafe";
        Assert.Equal(UnitStatus.Ready, UnitPlanner.Plan(set, named, null, Context()).Status);
    }

    [Fact]
    public void Plan_TheSampleItself_IsNotMadeAndNotBlocked() =>
        Assert.Equal(UnitStatus.Sample, UnitPlanner.Plan(Set(), Unit("1"), null, Context()).Status);

    [Fact]
    public void Plan_OneScheduleOnTwoSheets_IsOneSchedule()
    {
        var set = Set();
        set.Sheets[0].Items.Add(new UnitItem { Key = "1.4", Kind = UnitKinds.Filtered, What = "schedule", Name = "1 Doors", NamePattern = "{unit} Doors", ViewUid = "v4", Box = new Rect2(300, 10, 400, 90) });
        Assert.Equal(UnitStatus.Ready, UnitPlanner.Plan(set, Unit("2"), null, Context()).Status);
    }

    private static UnitRecord Record(UnitInfo unit) => new UnitRecord
    {
        Unit = unit.Number, Set = "Middle", UnitState = unit.State(),
        Sheets = { ["s1"] = new MadeSheet { Uid = "n1", Number = "A-2-01", LeftAs = "a" }, ["s2"] = new MadeSheet { Uid = "n2", Number = "A-2-02", LeftAs = "b" } }
    };

    [Fact]
    public void SecondPlan_ChangesNothing_AndAChangedUnitUpdatesOnlyUneditedSheets()
    {
        var record = Record(Unit("2"));
        var context = Context();
        context.SheetNumbers.Add("A-2-01"); context.ViewNames.Add("2 Plan");
        Assert.Equal(UnitStatus.Made, UnitPlanner.Plan(Set(), Unit("2"), record, context).Status);

        context.StateOf = m => m.Uid == "n1" ? "touched" : m.LeftAs;
        var plan = UnitPlanner.Plan(Set(), Unit("2", width: 6500), record, context);
        Assert.Equal(UnitStatus.Changed, plan.Status);
        Assert.Equal(new[] { true, false }, plan.Sheets.Select(s => s.Edited));
        Assert.Contains(UnitPlanner.CheckList(plan), l => l.Sheet == "A-2-01" && l.Why.Contains("edited by hand"));

        var moved = Unit("2"); moved.Level = "L2"; context.Levels.Add("L2");
        Assert.Equal(UnitStatus.Blocked, UnitPlanner.Plan(Set(), moved, record, context).Status);
    }

    [Fact]
    public void Plan_AfterAnUndo_MakesTheUnitAgain()
    {
        var context = Context(); context.StateOf = _ => null;
        Assert.Equal(UnitStatus.Ready, UnitPlanner.Plan(Set(), Unit("2"), Record(Unit("2")), context).Status);
    }

    [Fact]
    public void CheckList_NamesWhatIsNotMade()
    {
        var lines = UnitPlanner.CheckList(UnitPlanner.Plan(Set(), Unit("2"), null, Context()));
        Assert.Contains(lines, l => l.Todo == "person" && l.What == "4 lines");
        Assert.Contains(lines, l => l.What == "2 Plan" && l.Why.Contains("3 Door Tags"));
        Assert.Equal(2, lines.Count);
    }

    [Fact]
    public void Store_KeepsASetAndItsApproval_AndFollowsAFirstSave()
    {
        var folder = Path.Combine(Path.GetTempPath(), "rf-units-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new UnitStore(folder);
            store.Save(Set());
            var set = store.Load("Middle")!;
            Assert.Equal(6000, set.Sample.Outline[2].X);
            Assert.False(set.IsApproved);
            set.Approved = set.Digest();
            store.Save(set);
            set = store.Load("Middle")!;
            Assert.True(set.IsApproved);
            Assert.Equal(new Rect2(0, 0, 420, 297).ToString(), set.Sheets[0].Paper.ToString());
            Near(new P2(0, 1), set.Sheets[0].Items[0].Rule!.Axis);
            set.Sheets[0].Items[1].Kind = UnitKinds.Manual;
            Assert.False(set.IsApproved);

            store.Update("m", b => b.Units["2"] = Unit("2", 35));
            Assert.Equal(Unit("2", 35).State(), store.Book("m").Units["2"].State());
            store.MoveModel("m", "saved");
            Assert.Equal("saved", store.Load("Middle")!.Model);
            Assert.Single(store.Book("saved").Units);
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    [Fact]
    public void Digest_ChangesWithTheUnit()
    {
        string Digest(UnitInfo u) => UnitPlanner.Digest(new[] { UnitPlanner.Plan(Set(), u, null, Context()) }, Set(), "m");
        Assert.Equal(Digest(Unit("2")), Digest(Unit("2")));
        Assert.NotEqual(Digest(Unit("2")), Digest(Unit("2", width: 6100)));
    }

    [Fact]
    public void Map_ShowsNumbersFrontsAndWhatIsMissing()
    {
        var none = Unit("B&3", dx: 9000); none.Front = null;
        var svg = UnitMap.Svg(new[] { Unit("2", mirror: true), none });
        System.Xml.Linq.XDocument.Parse(svg);
        Assert.Contains("mirrored", svg);
        Assert.Contains("no front", svg);
        Assert.Contains("B&amp;3", svg);
        System.Xml.Linq.XDocument.Parse(UnitMap.Svg(new List<UnitInfo>()));
    }

    [Fact]
    public void Policy_OnlyApplyWrites_AndPreviewsByDefault()
    {
        Assert.True(RevitFlux.Core.Tools.PreviewPolicy.CanPreview("unit_package", "apply"));
        Assert.Equal("plan", RevitFlux.Core.Tools.PreviewPolicy.ActionOf("unit_package", new Newtonsoft.Json.Linq.JObject()));
    }
}
