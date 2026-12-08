using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using NUnit.Framework;

using RedoxExtensions.Nav;

namespace RedoxExtensions.Tests.Nav;

[TestFixture]
[Category("Nav")]
public class PlaceSearchTests
{
    private static MapLocation Loc(string name, string type, double x, double y, CellPos? cell = null, string layer = "base") =>
        new(name, type, cell == null ? new WorldPoint(x, y) : null, cell, layer, null);

    private static readonly NavAtlas World = NavAtlas.Create(locations: new[]
    {
        Loc("Rexford's Town", "Town", 1000, 1000),
        Loc("Oi-Tong Ye", "NPC", 1010, 1010),
        Loc("Oi-Tong Ye ", "NPC", 0, 0, new CellPos(0x00000100, 1011, 1010, 12), "ilt"),
        Loc("Guard", "NPC", 900, 900),
        Loc("Guard", "NPC", 1500, 1500),
        Loc("Guard Captain", "NPC", 1200, 1200),
        Loc("Wexley the Smith", "Vendor", 1100, 1100),
    });

    [Test]
    public void FindIgnoresCaseAndSpacesAndPutsExactNamesFirst()
    {
        var found = PlaceSearch.Find(World, "  GUARD ");

        Assert.That(found.Select(m => m.Name), Is.EqualTo(new[] { "Guard", "Guard", "Guard Captain" }));
        Assert.That(found.Take(2).All(m => m.Exact), Is.True);
        Assert.That(found[2].Exact, Is.False);
        Assert.That(PlaceSearch.Find(World, "smith", type: "vendor").Single().Name, Is.EqualTo("Wexley the Smith"));
        Assert.That(PlaceSearch.Find(World, "smith", type: "NPC"), Is.Empty);
        Assert.That(PlaceSearch.Find(World, "nobody"), Is.Empty);
    }

    [Test]
    public void ApostrophesHyphensAndSpacesDontCount()
    {
        Assert.That(PlaceSearch.Find(World, "rexfords town").Single().Exact, Is.True, "no apostrophe in the query");
        Assert.That(PlaceSearch.Find(World, "Rex'ford's-Town").Single().Exact, Is.True, "extra punctuation in the query");
        Assert.That(PlaceSearch.Find(World, "oitongye").Count, Is.EqualTo(2));
        Assert.That(PlaceSearch.Resolve(World, "wexleythesmith").Name, Is.EqualTo("Wexley the Smith"));
        Assert.That(PlaceSearch.Find(World, "'- "), Is.Empty, "a query with no letters matches nothing");
    }

    [Test]
    public void NearOrdersByDistance()
    {
        var found = PlaceSearch.Find(World, "guard", near: new WorldPoint(1490, 1490));

        Assert.That(found[0].Point.X, Is.EqualTo(1500));
        Assert.That(found[0].Distance, Is.EqualTo(Math.Sqrt(200)).Within(0.01));
    }

    [Test]
    public void ResolveMergesTheSamePlaceSeenTwiceAndPrefersTheRecordWithAFloor()
    {
        // The base record has the map spot only; the observed one (trailing space, as in game) has the cell and z.
        var m = PlaceSearch.Resolve(World, "oi-tong ye");

        Assert.That(m.IndoorCell, Is.Not.Null);
        Assert.That(m.Point.Z, Is.EqualTo(12));
        Assert.That(m.Location.Layer, Is.EqualTo("ilt"));
    }

    [Test]
    public void ResolvePrefersExactNamesAndFailsOnRealAmbiguity()
    {
        Assert.That(PlaceSearch.Resolve(World, "Guard Captain").Name, Is.EqualTo("Guard Captain"));
        Assert.That(PlaceSearch.Resolve(World, "captain").Name, Is.EqualTo("Guard Captain"));

        var e = Assert.Throws<PlaceSearchException>(() => PlaceSearch.Resolve(World, "guard"))!;
        Assert.That(e.Matches, Has.Count.EqualTo(2), "two exact Guards; Guard Captain is only partial");
        Assert.That(e.Message, Does.Contain("matches 2 places"));
        Assert.That(PlaceSearch.Resolve(World, "guard", near: new WorldPoint(1400, 1400)).Point.X, Is.EqualTo(1500));
        Assert.Throws<PlaceSearchException>(() => PlaceSearch.Resolve(World, "nobody"));
    }

    [Test]
    public void ObservedEntriesCarryGuidConfidenceAndLastSeen()
    {
        var root = Path.Combine(TestContext.CurrentContext.WorkDirectory, "places-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "ilt", "atlas"));
            File.WriteAllText(Path.Combine(root, "ilt", "atlas", "locations.observed.json"), """
                {"schema":"redox-navoverlay/locations/1","server":"ilt","ops":[
                  {"op":"add","id":"obs-npc-0001-cobble","entry":{"name":"Cobble ","type":"NPC","cell":"00010105","guid":1880766141,
                   "x":10.5,"y":20.25,"z":6},"source":"observer","confidence":"observed","added":"2026-12-01",
                   "evidence":{"sightings":4,"days":2,"first":"2026-12-01","last":"2026-12-05"}}]}
                """);
            var loc = new NavDataLocation(root, "test", null, null, NavDataState.Ok, "full", null, "ilt", root,
                new List<OverlayLayer> { new("ilt", Path.Combine(root, "ilt")) }, Array.Empty<string>());
            var atlas = NavAtlas.Load(loc, NavOverlay.Load(loc));

            var m = PlaceSearch.Resolve(atlas, "cobble");

            Assert.That(m.Location.Guid, Is.EqualTo(1880766141));
            Assert.That(m.Location.Confidence, Is.EqualTo("observed"));
            Assert.That(m.Location.Seen, Is.EqualTo("2026-12-05"));
            Assert.That(m.IndoorCell!.Value.Landcell, Is.EqualTo(0x00010105u));
            Assert.That(m.Point.Z, Is.EqualTo(6));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}

[TestFixture]
[Category("Nav")]
public class ScoutPlannerTests
{
    [Test]
    public void StopsCoverEveryPointWithinSightRange()
    {
        var center = new WorldPoint(5000, 5000);
        var points = ScoutPlanner.CirclePoints(center, 300);

        var plan = ScoutPlanner.Plan(points, p => p, start: new WorldPoint(4600, 5000));

        Assert.That(plan.Uncovered, Is.Zero);
        Assert.That(plan.Points, Is.EqualTo(points.Count));
        foreach (var p in points)
            Assert.That(plan.Stops.Min(s => s.At.FlatDistanceTo(p)), Is.LessThanOrEqualTo(ScoutRules.SightRangeMeters + 1e-6));
        Assert.That(plan.Stops.Count, Is.InRange(4, 12), "a 300 m circle needs a handful of 120 m stops, not one per grid point");
        // Nearest first from the start, which is west of the circle.
        Assert.That(plan.Stops[0].At.X, Is.LessThan(center.X));
    }

    [Test]
    public void ATownNeedsOnlyAFewStops()
    {
        var plan = ScoutPlanner.Plan(ScoutPlanner.CirclePoints(new WorldPoint(5000, 5000), ScoutRules.TownRadiusMeters), p => p);

        Assert.That(plan.Uncovered, Is.Zero);
        Assert.That(plan.Stops.Count, Is.InRange(1, 5));
    }

    [Test]
    public void PointsNoStopCanSeeAreCountedAsUncovered()
    {
        // Only a strip at x < 5100 is walkable; the area runs to x = 5400, so its east end is out of sight of any stop.
        var points = ScoutPlanner.LandblockPoints(new ushort[] { 0x1A1A, 0x1B1A });
        WorldPoint? Snap(WorldPoint p) => p.X < 5100 ? p : null;

        var plan = ScoutPlanner.Plan(points, Snap);

        Assert.That(plan.Uncovered, Is.GreaterThan(0));
        Assert.That(plan.Stops.All(s => s.At.X < 5100), Is.True);
        Assert.That(plan.Points, Is.EqualTo(2 * 8 * 8));
    }

    [Test]
    public void NoWalkableGroundGivesNoStops()
    {
        var plan = ScoutPlanner.Plan(ScoutPlanner.CirclePoints(new WorldPoint(5000, 5000), 50), _ => null);

        Assert.That(plan.Stops, Is.Empty);
        Assert.That(plan.Uncovered, Is.EqualTo(plan.Points));
    }
}

[TestFixture]
[Category("Nav")]
public class ScoutCoverageTests
{
    [Test]
    public void LoadKeepsSquaresVisitedWithinTheLastDaysAndSkipsBadRows()
    {
        var path = Path.Combine(TestContext.CurrentContext.WorkDirectory, "coverage-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, """
                {"schema":"redox-observer/coverage/1","squares":[
                  ["DA55",3,4,"2026-12-07"], ["DA55",0,0,"2026-11-01"], ["ZZZZ",1,1,"2026-12-07"], ["DA55",9,1,"2026-12-07"], [1,2]]}
                """);

            var fresh = ScoutCoverage.Load(path, new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc));

            Assert.That(fresh, Has.Count.EqualTo(1));
            Assert.That(fresh[0].X, Is.EqualTo(0xDA * 192 + 3.5 * 24).Within(1e-9));
            Assert.That(fresh[0].Y, Is.EqualTo(0x55 * 192 + 4.5 * 24).Within(1e-9));
            Assert.That(ScoutCoverage.Load(path + ".missing", DateTime.UtcNow), Is.Empty);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void UnseenDropsWhatAVisitedSquareSees()
    {
        var points = ScoutPlanner.CirclePoints(new WorldPoint(5000, 5000), 300);
        var visited = new List<WorldPoint> { new(4800, 5000) };

        var left = ScoutPlanner.Unseen(points, visited);

        Assert.That(left.Count, Is.LessThan(points.Count));
        Assert.That(left.All(p => p.FlatDistanceTo(visited[0]) > ScoutRules.SeenFromSquareMeters), Is.True);
        Assert.That(ScoutPlanner.Unseen(points, new List<WorldPoint>()), Has.Count.EqualTo(points.Count));
    }
}
