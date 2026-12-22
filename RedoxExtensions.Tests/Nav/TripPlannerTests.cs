using System;
using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using RedoxExtensions.Nav;
using RedoxExtensions.Nav.Trips;

using RynthNav.Routing;

namespace RedoxExtensions.Tests.Nav;

/// <summary>The search of Plan-TripPlanner §4 and the rules of §3.3, over a made-up walker: no files.</summary>
[TestFixture]
public class TripPlannerTests
{
    /// <summary>Flat ground; dungeon landblocks by number; walks are the straight line unless made longer or impossible.</summary>
    private sealed class FakeWalker : ITripWalker
    {
        public readonly HashSet<ushort> Dungeons = new();
        public Func<TripPos, TripPos, double?> Length = (a, b) => a.At!.Value.FlatDistanceTo(b.At!.Value);
        public Func<TripPos, TripPos, bool> SameLand = (_, _) => true;
        public int Planned;

        public ushort Area(TripPos p) => Cells.IsIndoor(p.Cell) && Dungeons.Contains(Cells.Landblock(p.Cell)) ? Cells.Landblock(p.Cell) : (ushort)0;

        public double? Bound(TripPos from, TripPos to) => SameLand(from, to) ? from.At!.Value.FlatDistanceTo(to.At!.Value) : null;

        public TripWalk Walk(TripPos from, TripPos to, bool intoPortal)
        {
            Planned++;
            return Length(from, to) is { } m ? new TripWalk(m) : new TripWalk(null, Why: "NoPath: a wall");
        }
    }

    private static TripPos At(double x, double y) => TripPos.Of(new WorldPoint(30000 + x, 30000 + y, 0));

    private static TripPos InDungeon(ushort lb, double x, double y) =>
        TripPos.Of(new CellPos(((uint)lb << 16) | 0x100, x, y, 0));

    private static TravelLink Portal(string id, TripPos from, TripPos to, string layer = "ilt") =>
        new(id, LinkKind.Portal, id, from, to) { Layer = layer };

    private static TravelLink Gem(string id, TripPos to) => new(id, LinkKind.Gem, id, null, to) { Item = id, Layer = "ilt" };

    private static TripPlanner Planner(ITripWalker walker, params TravelLink[] links) => new(walker, links);

    private static TripAnswer Plan(ITripWalker walker, TripPos? from, TripPos to, params TravelLink[] links) =>
        Planner(walker, links).Plan(from, new TripGoal.Point(to));

    private static string Via(TripRoute r) => r.Signature;

    [Test]
    public void TakesAPortalWhenItSavesMoreThanItCosts()
    {
        var near = Portal("near", At(10, 0), At(5000, 0));
        var answer = Plan(new FakeWalker(), At(0, 0), At(5010, 0), near);
        Assert.That(Via(answer.Best!), Is.EqualTo("near"));
        Assert.That(answer.Best!.WalkMeters, Is.EqualTo(20).Within(1e-6));
        Assert.That(answer.Best.Seconds, Is.EqualTo(2 + 12.5).Within(1e-6));
        Assert.That(answer.Best.Steps.Select(s => s.Link?.Id), Is.EqualTo(new[] { "near", null }));

        var pointless = Portal("pointless", At(1, 0), At(20, 0));
        Assert.That(Via(Plan(new FakeWalker(), At(0, 0), At(50, 0), pointless).Best!), Is.Empty);
    }

    [Test]
    public void ARealWalkLongerThanTheStraightLineChangesTheRoute()
    {
        var walker = new FakeWalker();
        var a = At(10, 0);
        walker.Length = (p, q) => q == a ? 9000 : p.At!.Value.FlatDistanceTo(q.At!.Value);
        var answer = Plan(walker, At(0, 0), At(5000, 0), Portal("a", a, At(4990, 0)), Portal("b", At(-30, 0), At(4980, 0)));
        Assert.That(Via(answer.Best!), Is.EqualTo("b"));
        Assert.That(answer.Best!.Estimated, Is.False);
    }

    [Test]
    public void AWalkWithNoWayIsNotUsedAndIsReported()
    {
        var walker = new FakeWalker { Length = (_, _) => null };
        var answer = Plan(walker, At(0, 0), At(50, 0));
        Assert.That(answer.Best, Is.Null);
        Assert.That(answer.Reason, Does.Contain("NoPath: a wall"));
    }

    [Test]
    public void DungeonsAreWalkedOnlyInside()
    {
        var walker = new FakeWalker();
        walker.Dungeons.Add(0x0101);
        walker.Dungeons.Add(0x0102);
        var goal = InDungeon(0x0101, 50, 50);
        Assert.That(Plan(walker, At(0, 0), goal).Reason, Does.Contain("leads into dungeon 0101"));

        var into = Portal("into", At(10, 0), InDungeon(0x0101, 10, 10));
        var other = Portal("other", At(1, 0), InDungeon(0x0102, 10, 10));
        var answer = Plan(walker, At(0, 0), goal, into, other);
        Assert.That(Via(answer.Best!), Is.EqualTo("into"));

        var stuck = Plan(walker, InDungeon(0x0102, 0, 0), At(0, 0));
        Assert.That(stuck.Reason, Does.Contain("leads out of dungeon 0102"));
    }

    [Test]
    public void AnywhereInADungeonEndsAtTheLanding()
    {
        var walker = new FakeWalker();
        walker.Dungeons.Add(0x0101);
        var into = Portal("into", At(10, 0), InDungeon(0x0101, 10, 10));
        var answer = Planner(walker, into).Plan(At(0, 0), new TripGoal.Dungeon(0x0101));
        Assert.That(answer.Best!.Steps.Select(s => s.Link?.Id), Is.EqualTo(new[] { "into" }));
        Assert.That(Planner(walker).Plan(InDungeon(0x0101, 0, 0), new TripGoal.Dungeon(0x0101)).Best!.Steps, Is.Empty);
    }

    [Test]
    public void APortalGoalIsReachedByTakingIt()
    {
        var far = Portal("far", At(500, 0), At(10, 0));
        var answer = Planner(new FakeWalker(), far).Plan(At(0, 0), new TripGoal.Through(new HashSet<string> { "far" }, "far"));
        Assert.That(answer.Best!.Steps.Single().Link!.Id, Is.EqualTo("far"));
        Assert.That(answer.Best.WalkMeters, Is.EqualTo(500).Within(1e-6));
    }

    [Test]
    public void LinksUsableAnywhereLeaveFromTheStartOnly()
    {
        var walker = new FakeWalker();
        var answer = Plan(walker, null, At(5010, 0), Gem("gem", At(5000, 0)));
        Assert.That(Via(answer.Best!), Is.EqualTo("gem"));
        Assert.That(Plan(walker, null, At(5010, 0)).Reason, Does.Contain("'anywhere' needs a gem or recall"));
        // A gem can't follow a walk: from a portal's landing it is not offered again.
        var two = Plan(walker, At(0, 0), At(9000, 0), Portal("p", At(1, 0), At(100, 0)), Gem("gem", At(8990, 0)));
        Assert.That(two.Best!.Steps.First().Link!.Id, Is.EqualTo("gem"));
    }

    [Test]
    public void AUsedUpGemIsTakenOnlyWhenItSavesRealTime()
    {
        var walker = new FakeWalker();
        var gem = Gem("gem", At(5000, 0));
        // 500 m of walking is 50 s; the gem is costed at 12.5 + 120.
        Assert.That(Via(Plan(walker, At(4500, 0), At(5000, 0), gem).Best!), Is.Empty);
        Assert.That(Via(Plan(walker, At(0, 0), At(5000, 0), gem).Best!), Is.EqualTo("gem"));
        var kept = new TripPlanner(walker, new[] { gem }, usedUp: _ => false);
        Assert.That(Via(kept.Plan(At(4500, 0), new TripGoal.Point(At(5000, 0))).Best!), Is.EqualTo("gem"));
    }

    [Test]
    public void AnEqualPortalSeenOnTheServerBeatsARetailOne()
    {
        var retail = Portal("retail", At(10, 0), At(5000, 0), "base");
        var proven = Portal("proven", At(-10, 0), At(5000, 0));
        var answer = Plan(new FakeWalker(), At(0, 0), At(5000, 0), retail, proven);
        Assert.That(Via(answer.Best!), Is.EqualTo("proven"));
        // The preference is not time: a retail portal takes as long.
        Assert.That(Plan(new FakeWalker(), At(0, 0), At(5000, 0), retail).Best!.Seconds, Is.EqualTo(1 + 12.5).Within(1e-6));
    }

    [Test]
    public void KnownWalksArentPlanned()
    {
        var walker = new FakeWalker { Length = (_, _) => throw new AssertionException("planned a known walk") };
        walker.Dungeons.Add(0x0007);
        var arrival = InDungeon(0x0007, 60, -70);
        var exit = InDungeon(0x0007, 4, -60);
        var planner = new TripPlanner(walker, new[] { Gem("gem", arrival), Portal("exit", exit, At(0, 0)) },
            known: new[] { new KnownWalk(arrival, exit, 57.8) });
        var answer = planner.Plan(null, new TripGoal.Through(new HashSet<string> { "exit" }, "exit"));
        Assert.That(answer.Best!.WalkMeters, Is.EqualTo(57.8));
    }

    [Test]
    public void OtherWaysHaveOtherLinksAndIncludeWalking()
    {
        var answer = Plan(new FakeWalker(), At(0, 0), At(5000, 0),
            Portal("best", At(10, 0), At(5000, 0)), Portal("second", At(100, 0), At(5000, 0)), Portal("third", At(200, 0), At(5000, 0)));
        Assert.That(Via(answer.Best!), Is.EqualTo("best"));
        Assert.That(answer.Options.Select(Via), Is.EqualTo(new[] { "second", "" }));

        var one = new TripPlanner(new FakeWalker(), new[] { Portal("p", At(10, 0), At(5000, 0)) }, options: new TripPlannerOptions { Ways = 1 });
        Assert.That(one.Plan(At(0, 0), new TripGoal.Point(At(5000, 0))).Options, Is.Empty);
    }

    [Test]
    public void ExcludedNamesOnlyRefusedLinksThatWouldBeFaster()
    {
        var fast = Portal("fast", At(10, 0), At(5000, 0));
        var useless = Portal("useless", At(10, 0), At(-5000, 0));
        var planner = new TripPlanner(new FakeWalker(), new[] { fast, useless }, _ => "needs level 80");
        var answer = planner.Plan(At(0, 0), new TripGoal.Point(At(5000, 0)));
        Assert.That(answer.Excluded.Select(e => (e.Link.Id, e.Reason)), Is.EqualTo(new[] { ("fast", "needs level 80") }));
        Assert.That(Via(answer.Best!), Is.Empty);
    }

    [Test]
    public void OutOfBudgetKeepsAFullyPricedRouteOrSaysEstimated()
    {
        var walker = new FakeWalker();
        var planner = new TripPlanner(walker, new[] { Portal("p", At(10, 0), At(5000, 0)) },
            options: new TripPlannerOptions { MaxRealWalks = 0, Ways = 1 });
        var answer = planner.Plan(At(0, 0), new TripGoal.Point(At(5000, 0)));
        // Walking all the way is priced even with no budget left, so it is the fully priced route.
        Assert.That(Via(answer.Best!), Is.Empty);
        Assert.That(answer.Warnings, Has.Some.Contains("budget"));
    }

    [Test]
    public void ALandingEveryWalkFailsFromIsGivenUpOn()
    {
        var walker = new FakeWalker();
        walker.Dungeons.Add(0x0101);
        var hub = InDungeon(0x0101, 0, 0);
        walker.Length = (a, b) => a == hub ? null : a.At!.Value.FlatDistanceTo(b.At!.Value);
        var links = new List<TravelLink> { Portal("in", At(1, 0), hub) };
        links.AddRange(Enumerable.Range(1, 20).Select(i => Portal("out" + i, InDungeon(0x0101, i * 3, 0), At(5000, i))));
        var answer = new TripPlanner(walker, links).Plan(At(0, 0), new TripGoal.Point(At(5000, 0)));
        Assert.That(answer.Warnings, Has.Some.Contains("weren't tried"));
        Assert.That(walker.Planned, Is.LessThan(12));
    }

    /// <summary>Upstream's planner on outdoor-only links: our plan must never cost more than its plan.</summary>
    [Test]
    public void NeverDearerThanPortalRoute()
    {
        var random = new Random(7);
        var times = new TripTimes();
        for (var world = 0; world < 100; world++)
        {
            TripPos Spot() => At(random.Next(0, 6000), random.Next(0, 6000));
            var links = Enumerable.Range(0, random.Next(1, 25)).Select(i => Portal("p" + i, Spot(), Spot())).ToArray();
            var (start, goal) = (Spot(), Spot());
            var ours = Plan(new FakeWalker(), start, goal, links).Best!;

            PortalLink Upstream(TravelLink l)
            {
                var s = l.From!.Value.At!.Value.ToNav();
                var d = l.Land.At!.Value.ToNav();
                return new PortalLink(s.Ns, s.Ew, d.Ns, d.Ew, l.Name);
            }

            var a = start.At!.Value.ToNav();
            var b = goal.At!.Value.ToNav();
            // Upstream counts in metres run at its own speed, so its route is re-costed our way: 10 m/s, 12.5 s a portal.
            var theirs = PortalRoute.Plan(links.Select(Upstream).ToList(), null, null, a.Ns, a.Ew, b.Ns, b.Ew, out var units, out _, times: times);
            var position = start.At!.Value;
            double cost = 0;
            foreach (var step in theirs)
            {
                var to = WorldPoint.FromNav(step.Ew, step.Ns);
                cost += position.FlatDistanceTo(to) / 10;
                position = to;
                if (!step.UsePortal)
                    continue;
                cost += 12.5;
                position = WorldPoint.FromNav(step.LandEw, step.LandNs);
            }

            Assert.That(ours.Cost, Is.LessThanOrEqualTo(cost + 0.01), $"world {world}");
            Assert.That(units, Is.LessThan(double.PositiveInfinity));
        }
    }

    [Test]
    public void SameAsBruteForceOnSmallWorlds()
    {
        var random = new Random(11);
        for (var world = 0; world < 200; world++)
        {
            TripPos Spot() => At(random.Next(0, 3000), random.Next(0, 3000));
            var links = Enumerable.Range(0, 5).Select(i => Portal("p" + i, Spot(), Spot(), random.Next(2) == 0 ? "base" : "ilt")).ToArray();
            var (start, goal) = (Spot(), Spot());
            // Real walks are longer than the straight line by an amount that depends on the pair.
            var walker = new FakeWalker();
            walker.Length = (a, b) => a.At!.Value.FlatDistanceTo(b.At!.Value)
                                      * (1 + ((int)(a.At!.Value.X * 7 + b.At!.Value.Y * 13) % 10) / 10.0);

            double Best(TripPos from, List<TravelLink> used)
            {
                var best = walker.Length(from, goal)!.Value / 10;
                foreach (var l in links.Where(l => !used.Contains(l)))
                {
                    used.Add(l);
                    best = Math.Min(best, walker.Length(from, l.From!.Value)!.Value / 10 + 12.5 + (l.Retail ? 15 : 0) + Best(l.Land, used));
                    used.Remove(l);
                }

                return best;
            }

            var expected = Best(start, new List<TravelLink>());
            Assert.That(Plan(walker, start, goal, links).Best!.Cost, Is.EqualTo(expected).Within(0.01), $"world {world}");
        }
    }

    // ── §3.3 ──

    private static readonly HashSet<ushort> Town = new() { 0x0007 };

    private static IEnumerable<TestCaseData> Refusals()
    {
        var portal = Portal("portal:x", At(0, 0), At(1, 1)) with { Name = "Some Portal" };
        TestCaseData Case(string name, TravelLink link, TripRules rules, string? reason) =>
            new TestCaseData(link, rules, reason).SetName("Refusal: " + name);
        var level50 = new TripRules { Profile = new TripProfile { Known = true, Level = 50 } };
        yield return Case("usable", portal, new TripRules(), null);
        yield return Case("closed", portal with { Closed = true }, new TripRules(), "closed");
        yield return Case("destroyed", portal with { Name = "Destroyed Portal to Arwic" }, new TripRules(), "destroyed");
        yield return Case("quest", portal with { Quest = true }, new TripRules(), "needs a quest (--allow-quest if you have it)");
        yield return Case("quest allowed", portal with { Quest = true }, new TripRules { AllowQuest = true }, null);
        yield return Case("too low", portal with { MinLevel = 80 }, level50, "needs level 80");
        yield return Case("too high", portal with { MaxLevel = 20 }, level50, "level 20 or lower");
        yield return Case("level unknown", portal with { MinLevel = 80 }, new TripRules(), "needs level 80 (your level isn't known yet)");
        yield return Case("olthoi", portal with { NoOlthoi = true }, new TripRules { Profile = new TripProfile { Olthoi = true } }, "no Olthoi");
        yield return Case("avoid by name", portal, new TripRules { Avoid = new[] { "some portal" } }, "--avoid");
        yield return Case("avoid by id", portal, new TripRules { Avoid = new[] { "portal:x" } }, "--avoid");
        yield return Case("no portals", portal, new TripRules { NoPortals = true }, "--no-portals");
        yield return Case("no townnet", portal with { From = InDungeon(0x0007, 1, 1) }, new TripRules { NoTownNet = true }, "--no-townnet");
        yield return Case("no gems", Gem("g", At(0, 0)), new TripRules { NoGems = true }, "--no-gems");
        yield return Case("gem, no profile", Gem("g", At(0, 0)), new TripRules(), "no profile: which gems you carry isn't known");
        yield return Case("gem not carried", Gem("g", At(0, 0)), level50, "you aren't carrying it");
        yield return Case("gem carried", Gem("The Gem", At(0, 0)),
            new TripRules { Profile = new TripProfile { Known = true, Gems = new[] { new CarriedGem("the gem", 1, null) } } }, null);
        var recall = new TravelLink("recall:5", LinkKind.Recall, "A Recall", null, At(0, 0)) { SpellId = 5 };
        yield return Case("no recalls", recall, new TripRules { NoRecalls = true }, "--no-recalls");
        yield return Case("spell unknown", recall, level50, "you don't know spell 5");
        yield return Case("spell known", recall, new TripRules { Profile = new TripProfile { Known = true, Spells = new HashSet<int> { 5 } } }, null);
        yield return Case("no npcs", portal with { Kind = LinkKind.Npc }, new TripRules { NoNpcs = true }, "--no-npcs");
    }

    [TestCaseSource(nameof(Refusals))]
    public void Refusal(TravelLink link, TripRules rules, string? reason) => Assert.That(rules.Refusal(link, Town), Is.EqualTo(reason));

    [Test]
    public void ProfileParses()
    {
        var p = TripProfile.Parse("""
            {"schema": "redox-travel-profile/1", "level": 275, "pkStatus": 2, "olthoi": false, "vitae": false,
             "spells": [2931, 5175], "gems": [{"name": "Town Network Sending Gem", "count": 1, "usedUp": null}]}
            """);
        Assert.That((p.Known, p.Level, p.Spells.Contains(5175), p.Gem("town network sending gem")!.UsedUp),
            Is.EqualTo((true, 275, true, (bool?)null)));
        Assert.That(() => TripProfile.Parse("{}"), Throws.TypeOf<FormatException>().With.Message.Contains("schema"));
        Assert.That(() => TripProfile.Parse("nope"), Throws.TypeOf<FormatException>());
    }
}
