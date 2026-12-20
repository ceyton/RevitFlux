using Newtonsoft.Json.Linq;
using RevitFlux.Core.Packages;
using RevitFlux.Core.Workflows;
using Xunit;

namespace RevitFlux.Tests.Packages;

/// <summary>
/// A bathroom 2400 × 1800 mm, 2400 high: door on the south wall near the west end, a WC in the
/// north-east corner, a basin on the north wall. Rooms are copies moved, turned and mirrored.
/// </summary>
internal static class BathroomFixture
{
    public static RoomInfo Room(string uid, string number, double angleDeg = 0, bool mirror = false, double dx = 0, double dy = 0)
    {
        P2 T(P2 p)
        {
            if (mirror) p = new P2(2400 - p.X, p.Y);
            p = p.Rotate(angleDeg * Math.PI / 180);
            return p + new P2(dx, dy);
        }
        return new RoomInfo
        {
            Id = number.GetHashCode(), UniqueId = uid, Number = number, Name = "Bathroom", Level = "L1", Height = 2400,
            Loops = { new List<P2> { T(new P2(0, 0)), T(new P2(2400, 0)), T(new P2(2400, 1800)), T(new P2(0, 1800)) } },
            Openings = { new RoomOpening { UniqueId = uid + "-door", At = T(new P2(500, 0)), Width = 800, Family = "Single", Fingerprint = "f1" } },
            Fixtures =
            {
                new RoomFixture { Category = "Plumbing Fixtures", Family = "WC", At = T(new P2(2100, 1500)) },
                new RoomFixture { Category = "Plumbing Fixtures", Family = "Basin", At = T(new P2(1200, 1650)) }
            },
            Adjacent = { "Corridor" }
        };
    }

    public static RoomInfo LShape(string uid, string number) => new RoomInfo
    {
        UniqueId = uid, Number = number, Name = "Bathroom", Level = "L1", Height = 2400,
        Loops = { new List<P2> { new(0, 0), new(3000, 0), new(3000, 1200), new(1500, 1200), new(1500, 2400), new(0, 2400) } },
        Openings = { new RoomOpening { UniqueId = uid + "-door", At = new P2(500, 0), Width = 800, Fingerprint = "f1" } }
    };

    /// <summary>A2 sheet: plan at 1:20 on top, four elevations at 1:25 in a row below, bottoms aligned.</summary>
    public static ReferenceSheet Sheet() => new ReferenceSheet
    {
        Number = "A-501", Name = "B.01 Bathroom - Layout", TitleBlockType = "A2 Landscape", UniqueId = "sheet-ref",
        Paper = new Rect2(0, 0, 594, 420),
        Viewports =
        {
            Vp("B.01 Bathroom - Plan", "FloorPlan", 20, new Rect2(30, 150, 180, 270), null, 300),
            Vp("B.01 Bathroom - Elevation S", "Section", 25, new Rect2(30, 20, 142, 132), new P2(0, -1), 200),
            Vp("B.01 Bathroom - Elevation E", "Section", 25, new Rect2(152, 20, 240, 132), new P2(1, 0), 200),
            Vp("B.01 Bathroom - Elevation N", "Section", 25, new Rect2(250, 20, 362, 132), new P2(0, 1), 200),
            Vp("B.01 Bathroom - Elevation W", "Section", 25, new Rect2(372, 20, 460, 132), new P2(-1, 0), 200),
            Vp("Key plan", "Legend", 100, new Rect2(480, 300, 570, 400), null, null)
        },
        Content = { new SheetContent { Kind = "text", Box = new Rect2(200, 200, 300, 220), Text = "Tiles to match sample 3 (client meeting)" } }
    };

    private static SheetViewport Vp(string name, string type, int scale, Rect2 box, P2? dir, double? margin) =>
        new SheetViewport { ViewName = name, ViewType = type, Scale = scale, Box = box, ViewDirection = dir, CropMargin = margin, Template = type == "Legend" ? null : "Bathroom " + scale };

    public static PackageRules Rules()
    {
        var example = Room("ref", "B.01");
        return SheetRuleLearner.Learn("Bathrooms", Sheet(), example);
    }

    public static PackageContext Context(params string[] sheetNumbers) => new PackageContext
    {
        Model = "path:C:\\fixture.rvt",
        SheetNumbers = new HashSet<string>(new[] { "A-501" }.Concat(sheetNumbers), StringComparer.OrdinalIgnoreCase),
        Templates = new HashSet<string>(new[] { "Bathroom 20", "Bathroom 25" }, StringComparer.OrdinalIgnoreCase),
        TitleBlocks = new HashSet<string>(new[] { "A2 Landscape" }, StringComparer.OrdinalIgnoreCase)
    };

    /// <summary>The acceptance fixture: 8 typical, 2 mirrored, 1 irregular, 1 protected.</summary>
    public static List<RoomInfo> Twelve() => new()
    {
        Room("r01", "B.02", 0, false, 5000, 0),
        Room("r02", "B.03", 90, false, 10000, 0),
        Room("r03", "B.04", 180, false, 15000, 0),
        Room("r04", "B.05", 270, false, 20000, 0),
        Room("r05", "B.06", 0, false, 0, 8000),
        Room("r06", "B.07", 180, false, 5000, 8000),
        Room("r07", "B.08", 90, false, 10000, 8000),
        Room("r08", "B.09", 0, false, 15000, 8000),
        Room("m01", "B.10", 0, true, 20000, 8000),
        Room("m02", "B.11", 180, true, 25000, 8000),
        LShape("x01", "B.12"),
        Room("p01", "B.13", 0, false, 30000, 0)
    };
}

public class RoomShapeTests
{
    [Fact]
    public void Rectangle_TurnedAnyWay_HasTheSameLocalShape_AndFourWalls()
    {
        foreach (var angle in new[] { 0.0, 30, 90, 135, 270 })
        {
            var s = RoomShape.Of(BathroomFixture.Room("a", "1", angle, false, 1000, -500));
            Assert.Equal(ShapeKind.Rectangle, s.Kind);
            Assert.Equal(2400 * 1800, s.Area, 0);
            Assert.Equal(4, s.Walls.Count);
            Assert.Equal(new[] { 1800.0, 2400.0 }, new[] { s.Width, s.Depth }.OrderBy(x => x).Select(x => Math.Round(x)));
            Assert.True(s.Contains(s.Interior!.Value));
            // Every elevation looks out of the room, through the wall it faces.
            foreach (var w in s.Walls)
            {
                var mid = (w.Start + w.End) * 0.5;
                Assert.False(s.Contains(mid + w.ViewDirection * 50));
                Assert.True(s.Contains(mid - w.ViewDirection * 50));
            }
        }
    }

    [Fact]
    public void LShape_Holes_Unenclosed_Slanted_AreNamed()
    {
        var l = RoomShape.Of(BathroomFixture.LShape("l", "1"));
        Assert.Equal(ShapeKind.LShape, l.Kind);
        Assert.Equal(6, l.Walls.Count);
        Assert.True(l.Contains(l.Interior!.Value));

        var withHole = new RoomInfo { Loops = { new() { new(0, 0), new(4000, 0), new(4000, 4000), new(0, 4000) }, new() { new(1800, 1800), new(2200, 1800), new(2200, 2200), new(1800, 2200) } } };
        var h = RoomShape.Of(withHole);
        Assert.Equal(ShapeKind.MultiLoop, h.Kind);
        Assert.Equal(4000 * 4000 - 400 * 400, h.Area, 0);
        Assert.True(h.Contains(h.Interior!.Value));
        Assert.Contains(h.Notes, n => n.Contains("hole"));

        Assert.Equal(ShapeKind.Unenclosed, RoomShape.Of(new RoomInfo()).Kind);

        var slanted = RoomShape.Of(new RoomInfo { Loops = { new() { new(0, 0), new(3000, 0), new(2500, 2000), new(0, 2000) } } });
        Assert.Equal(ShapeKind.Irregular, slanted.Kind);
        Assert.Contains(slanted.Walls, w => w.Side.EndsWith("°"));
    }

    [Fact]
    public void Simplify_DropsCollinearAndDuplicatePoints()
    {
        var loop = new List<P2> { new(0, 0), new(1000, 0), new(1000, 0.5), new(2000, 0), new(2000, 1000), new(0, 1000), new(0, 0) };
        Assert.Equal(4, RoomShape.Simplify(loop).Count);
    }
}

public class SideNameTests
{
    [Fact]
    public void TurnedRoom_ViewsAreNamedAfterTheWallsTheyShow()
    {
        var rules = BathroomFixture.Rules();
        foreach (var role in rules.Roles.Where(r => r.Role.StartsWith("elevation")))
            Assert.EndsWith("Elevation {S}", role.NamePattern);
        rules.Approved["same"] = "ref";
        var plan = PackagePlanner.Plan(rules, new[] { BathroomFixture.Room("r02", "B.03", 90, false, 10000, 0) }, BathroomFixture.Context());
        var views = plan.Items.Single().Views.Where(v => v.Wall >= 0).ToList();
        Assert.Equal(4, views.Select(v => v.Name).Distinct().Count());
        foreach (var v in views)
            Assert.Equal($"B.03 Bathroom - Elevation {SheetRuleLearner.SideOf(v.ViewDirection)[0]}", v.Name);
        // The example's south elevation shows the door wall, which is the east wall of this room.
        var door = rules.Roles.Single(r => r.Side == "S").Role;
        Assert.Equal("B.03 Bathroom - Elevation E", views.Single(v => v.Role == door).Name);
    }

    [Theory]
    [InlineData("{Number} - North", 0, 1, "{Number} - {Side}")]
    [InlineData("{Number} NORTH wall", 0, 1, "{Number} {Side} wall")]
    [InlineData("{Number} - Elevation N", 0, 1, "{Number} - Elevation {S}")]
    [InlineData("{Number} - South", 0, 1, "{Number} - South")]
    [InlineData("{Number} {Name} Wall 1", -1, 0, "{Number} {Name} Wall 1")]
    public void SidePattern_OnlyReplacesTheSideTheViewLooksAt(string name, double x, double y, string expected) =>
        Assert.Equal(expected, SheetRuleLearner.SidePattern(name, new P2(x, y)));
}

public class RoomMatchTests
{
    private static RoomComparison Compare(RoomInfo candidate)
    {
        var example = BathroomFixture.Room("ref", "B.01");
        return RoomMatch.Compare(example, RoomShape.Of(example), candidate, RoomShape.Of(candidate));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    [InlineData(30)]
    public void TurnedCopies_AreTheSameRoom_AndEachElevationFindsItsWall(double angle)
    {
        var room = BathroomFixture.Room("c", "2", angle, false, 7000, 3000);
        var c = Compare(room);
        Assert.Equal(MatchKind.Same, c.Kind);
        Assert.False(c.Map!.Mirrored);
        var example = RoomShape.Of(BathroomFixture.Room("ref", "B.01"));
        var shape = RoomShape.Of(room);
        foreach (var ew in example.Walls)
        {
            var w = shape.Walls[c.Walls[ew.Index]];
            var expected = ew.ViewDirection.Rotate(angle * Math.PI / 180);
            Assert.True(w.ViewDirection.X * expected.X + w.ViewDirection.Y * expected.Y > 0.999, $"wall {ew.Side} at {angle}°");
        }
    }

    [Fact]
    public void MirroredCopy_IsTheMirroredVariant_NotTheSame()
    {
        var c = Compare(BathroomFixture.Room("m", "3", 0, true));
        Assert.Equal(MatchKind.Mirrored, c.Kind);
        Assert.True(c.Map!.Mirrored);
        Assert.Empty(c.Differences);
    }

    [Fact]
    public void Differences_AreNamed()
    {
        var moved = BathroomFixture.Room("d", "4");
        moved.Openings[0].At = new P2(1500, 0);
        var c = Compare(moved);
        Assert.Equal(MatchKind.Different, c.Kind);
        Assert.Contains(c.Differences, d => d.Contains("door"));

        Assert.Contains("shape", Compare(BathroomFixture.LShape("l", "5")).Differences.Single());
        var big = BathroomFixture.Room("b", "6");
        big.Loops[0] = new List<P2> { new(0, 0), new(3000, 0), new(3000, 1800), new(0, 1800) };
        Assert.Contains(Compare(big).Differences, d => d.StartsWith("size"));
        var wc = BathroomFixture.Room("w", "7");
        wc.Fixtures.RemoveAt(0);
        Assert.Contains(Compare(wc).Differences, d => d.Contains("fixture"));
    }
}

public class SheetRuleTests
{
    [Fact]
    public void Learns_LayoutScaleNamesNumbers_WithEvidence_AndNeverCopiesNotes()
    {
        var r = BathroomFixture.Rules();
        Assert.Equal(new[] { "plan", "elevation:0", "elevation:1", "elevation:2", "elevation:3" }, r.Roles.Select(x => x.Role));
        Assert.Equal(new[] { "S", "E", "N", "W" }, r.Roles.Skip(1).Select(x => x.Side));
        Assert.Equal(new[] { 0, 1, 1, 1, 1 }, r.Roles.Select(x => x.Row));
        Assert.Equal("bottom", r.RowAlign);
        Assert.Equal("high", r.Rules.Single(x => x.Key == "rowAlign").Confidence);
        Assert.Equal(10, r.ColumnGap);
        Assert.Equal(18, r.RowGap);
        Assert.True(r.AnchorBottom);
        Assert.False(r.AnchorRight);
        Assert.Equal("{Number} {Name} - Plan", r.Roles[0].NamePattern);
        Assert.Equal("Bathroom 25", r.Roles[1].Template);
        Assert.Equal("{Seq}", r.SheetNumber);
        Assert.Equal("A-", r.SeqPrefix);
        Assert.Equal(3, r.SeqDigits);
        Assert.Equal("{Number} {Name} - Layout", r.SheetName);
        Assert.Contains(r.NotRepeated, n => n.Contains("text note") && n.Contains("never copied"));
        Assert.Contains(r.NotRepeated, n => n.StartsWith("Key plan"));
        Assert.DoesNotContain(r.NotRepeated, n => n.Contains("Tiles to match"));
        Assert.Equal("low", r.Rules.Single(x => x.Key == "noGo").Confidence);
        Assert.All(r.Rules, x => Assert.False(string.IsNullOrEmpty(x.Evidence)));
    }

    [Fact]
    public void Rules_RoundTripAsJson()
    {
        var r = BathroomFixture.Rules();
        var back = Newtonsoft.Json.JsonConvert.DeserializeObject<PackageRules>(Newtonsoft.Json.JsonConvert.SerializeObject(r))!;
        Assert.Equal(r.Safe.ToString(), back.Safe.ToString());
        Assert.Equal(r.Roles.Count, back.Roles.Count);
        Assert.Equal(r.Example.Loops[0].Count, back.Example.Loops[0].Count);
    }
}

public class PackagePlannerTests
{
    private static PackagePlan Plan(PackageRules rules, PackageContext? context = null, IReadOnlyDictionary<string, string>? choices = null)
    {
        var ctx = context ?? BathroomFixture.Context();
        ctx.Protected["p01"] = "its package A-499 is issued (revision 2)";
        return PackagePlanner.Plan(rules, BathroomFixture.Twelve(), ctx, choices);
    }

    [Fact]
    public void Acceptance_TwelveExplained_TenPackagesAfterBothVariants_TwoUntouched()
    {
        var rules = BathroomFixture.Rules();
        var before = Plan(rules);
        Assert.Equal(12, before.Items.Count);
        Assert.All(before.Items, i => Assert.NotEmpty(i.Reasons));
        Assert.Equal(8, before.Items.Count(i => i.Status == PackageStatus.AwaitingApproval && i.Variant == "same"));
        Assert.Equal(2, before.Items.Count(i => i.Status == PackageStatus.AwaitingApproval && i.Variant == "mirrored"));
        Assert.Equal(PackageStatus.Exception, before.Items.Single(i => i.Room.UniqueId == "x01").Status);
        Assert.Equal(PackageStatus.Protected, before.Items.Single(i => i.Room.UniqueId == "p01").Status);

        rules.Approved["same"] = "r01";
        rules.Approved["mirrored"] = "m01";
        var after = Plan(rules);
        var packages = after.Items.Where(i => i.Status == PackageStatus.Package).ToList();
        Assert.Equal(10, packages.Count);
        Assert.Equal(2, after.Items.Count(i => i.Status is PackageStatus.Exception or PackageStatus.Protected));
        // One sheet per room, numbered after the reference, five views each, inside the safe area.
        Assert.Equal(Enumerable.Range(502, 10).Select(n => "A-" + n), packages.SelectMany(p => p.SheetNumbers));
        foreach (var p in packages)
        {
            Assert.Equal(5, p.Views.Count);
            Assert.All(p.Views, v => Assert.True(v.Box.Inside(rules.Safe), $"{p.Room.Number} {v.Role} {v.Box}"));
            Assert.DoesNotContain(true, p.Views.SelectMany((a, i) => p.Views.Skip(i + 1).Select(b => a.Box.Overlaps(b.Box))));
            Assert.Equal($"{p.Room.Number} Bathroom - Plan", p.Views[0].Name);
            Assert.Equal($"{p.Room.Number} Bathroom - Layout", p.SheetNames.Single());
            Assert.NotEmpty(p.Digest);
        }
        // Elevations of a mirrored room look at its walls, not the example's directions.
        var m02 = packages.Single(p => p.Room.UniqueId == "m02");
        var south = m02.Views.Single(v => v.Role == "elevation:0");
        Assert.True(south.ViewDirection.Y > 0.999); // the room is turned 180°: its "south" wall faces +y
        var json = after.Summary();
        Assert.Equal(10, json["counts"]!["package"]!.Value<int>());
        Assert.NotNull(json["checkOnTheSheet"]);
    }

    [Fact]
    public void SamePlanTwice_SameDigests()
    {
        var rules = BathroomFixture.Rules();
        rules.Approved["same"] = "r01";
        Assert.Equal(Plan(rules).Items.Select(i => i.Digest), Plan(rules).Items.Select(i => i.Digest));
    }

    [Fact]
    public void Missing_Template_TitleBlock_Plan_Block_WithTheGap()
    {
        var rules = BathroomFixture.Rules();
        rules.Approved["same"] = "r01";
        var ctx = BathroomFixture.Context();
        ctx.Templates.Remove("Bathroom 25");
        var plan = Plan(rules, ctx);
        Assert.All(plan.Items.Where(i => i.Status == PackageStatus.Blocked), i => Assert.Contains(i.Reasons, r => r.Contains("Bathroom 25")));
        Assert.Equal(11, plan.Items.Count(i => i.Status == PackageStatus.Blocked));
    }

    [Fact]
    public void TakenNumbers_AreSkipped_ExistingPackage_NotDuplicated_DoorChange_ReviewsItsWall()
    {
        var rules = BathroomFixture.Rules();
        rules.Approved["same"] = "r01";
        var ctx = BathroomFixture.Context("A-502");
        var room = BathroomFixture.Twelve().Single(r => r.UniqueId == "r01");
        var shape = RoomShape.Of(room);
        ctx.Records["r01"] = new PackageRecord
        {
            RoomUid = "r01", SheetNumber = "A-502", Boundary = PackagePlanner.BoundaryDigest(room),
            Openings = { ["r01-door"] = "f1" },
            Views = { ["plan"] = "v1", ["elevation:0"] = "v2", ["elevation:1"] = "v3", ["elevation:2"] = "v4", ["elevation:3"] = "v5" },
            Walls = { ["elevation:0"] = 0, ["elevation:1"] = 1, ["elevation:2"] = 2, ["elevation:3"] = 3 }
        };
        var plan = Plan(rules, ctx);
        Assert.Equal(PackageStatus.Unchanged, plan.Items.Single(i => i.Room.UniqueId == "r01").Status);
        Assert.Equal("A-503", plan.Items.First(i => i.Status == PackageStatus.Package).SheetNumbers[0]);

        // The door moved along the south wall: plan, the south elevation and the sheet.
        var moved = BathroomFixture.Twelve();
        moved.Single(r => r.UniqueId == "r01").Openings[0].Fingerprint = "f2";
        var review = PackagePlanner.Plan(rules, moved, ctx).Items.Single(i => i.Room.UniqueId == "r01");
        Assert.Equal(PackageStatus.Review, review.Status);
        var southWall = shape.Walls.Single(w => w.Side == "S").Index;
        Assert.Equal(new[] { "elevation:" + southWall, "plan", "sheet A-502" }, review.Affected.OrderBy(a => a));

        // Its sheet was deleted: made again.
        ctx.RecordAlive = _ => false;
        Assert.NotEqual(PackageStatus.Unchanged, Plan(rules, ctx).Items.Single(i => i.Room.UniqueId == "r01").Status);
    }

    [Fact]
    public void TooLarge_OffersAScaleOrASplit_AndTheChoicePlansIt()
    {
        var rules = BathroomFixture.Rules();
        rules.Approved["same"] = "r01";
        var twin = BathroomFixture.Room("t", "C.02");
        twin.Height = 8000; // a triple-height room: elevations no longer fit at 1:25
        var plan = PackagePlanner.Plan(rules, new[] { twin }, BathroomFixture.Context());
        var item = plan.Items.Single();
        Assert.Equal(PackageStatus.NeedsChoice, item.Status);
        Assert.NotEmpty(item.Options);
        var chosen = PackagePlanner.Plan(rules, new[] { twin }, BathroomFixture.Context(), new Dictionary<string, string> { ["t"] = item.Options[0] }).Items.Single();
        Assert.Equal(PackageStatus.Package, chosen.Status);
        Assert.All(chosen.Views, v => Assert.True(v.Box.Inside(rules.Safe)));
        // A template that sets the scale would undo the choice: the plan says what happens to the link.
        Assert.StartsWith("scale:", item.Options[0]);
        Assert.Contains(chosen.Notes, n => n.Contains("not linked"));
        Assert.DoesNotContain(item.Notes, n => n.Contains("not linked"));
        if (item.Options.Contains("split"))
        {
            var split = PackagePlanner.Plan(rules, new[] { twin }, BathroomFixture.Context(), new Dictionary<string, string> { ["t"] = "split" }).Items.Single();
            Assert.Equal(2, split.SheetNumbers.Count);
        }
    }

    [Fact]
    public void TheReferenceRoom_IsNotPackagedAgain()
    {
        var rules = BathroomFixture.Rules();
        var plan = PackagePlanner.Plan(rules, new[] { BathroomFixture.Room("ref", "B.01") }, BathroomFixture.Context());
        Assert.Equal(PackageStatus.Reference, plan.Items.Single().Status);
    }

    [Fact]
    public void Unenclosed_IsBlocked_NoParentPlan_IsBlocked()
    {
        var rules = BathroomFixture.Rules();
        rules.Approved["same"] = "r01";
        var open = new RoomInfo { UniqueId = "u", Number = "Z.1", Name = "Bathroom" };
        var noPlan = BathroomFixture.Room("n", "Z.2");
        noPlan.HasParentPlan = false;
        var plan = PackagePlanner.Plan(rules, new[] { open, noPlan }, BathroomFixture.Context());
        Assert.All(plan.Items, i => Assert.Equal(PackageStatus.Blocked, i.Status));
        Assert.Contains(plan.Items[0].Reasons, r => r.Contains("not enclosed"));
        Assert.Contains(plan.Items[1].Reasons, r => r.Contains("floor plan"));
    }

    [Fact]
    public void NaturalOrder_SortsNumbersAsNumbers() =>
        Assert.Equal(new[] { "B.2", "B.10", "C.1" }, new[] { "B.10", "C.1", "B.2" }.OrderBy(x => x, NaturalOrder.Instance));
}

public class PackageStoreTests
{
    [Fact]
    public void Rules_And_Ledger_RoundTrip_PerModel()
    {
        var folder = Path.Combine(Path.GetTempPath(), "rf-pkg-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PackageStore(folder);
            var rules = BathroomFixture.Rules();
            rules.Rules[0].Locked = true;
            store.SaveRules(rules);
            Assert.Equal(new[] { "Bathrooms" }, store.List());
            var back = store.LoadRules("Bathrooms")!;
            Assert.True(back.IsLocked(rules.Rules[0].Key));
            Assert.Equal(5, back.Roles.Count);

            store.UpdateLedger("path:a.rvt", l => l.Protected["p01"] = "issued");
            store.UpdateLedger("path:a.rvt", l => l.Records["r01"] = new PackageRecord { RoomUid = "r01", SheetNumber = "A-502" });
            Assert.Equal("issued", store.Ledger("path:a.rvt").Protected["p01"]);
            Assert.Single(store.Ledger("path:a.rvt").Records);
            Assert.Empty(store.Ledger("path:b.rvt").Records);

            Assert.False(PackageStore.ValidName("../evil"));
            Assert.Null(store.LoadRules("../evil"));
            Assert.Throws<ArgumentException>(() => store.SaveRules(new PackageRules { Name = "a/b" }));
            Assert.True(store.DeleteRules("Bathrooms"));
            Assert.Empty(store.List());
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData("plan", false)]
    [InlineData("learn", false)]
    [InlineData("approve", false)]
    [InlineData("apply", true)]
    public void PreviewPolicy_OnlyApplyWrites_AndApplyPreviewsByDefault(string action, bool writes)
    {
        var args = new Newtonsoft.Json.Linq.JObject { ["action"] = action };
        var decision = RevitFlux.Core.Tools.PreviewPolicy.Normalize("drawing_package", args, readOnlyTool: false);
        Assert.Null(decision.Error);
        Assert.Equal(writes ? RevitFlux.Core.Tools.CallMode.Preview : RevitFlux.Core.Tools.CallMode.Read, decision.Mode);
        Assert.Equal("plan", RevitFlux.Core.Tools.PreviewPolicy.ActionOf("drawing_package", new Newtonsoft.Json.Linq.JObject()));
    }
}
