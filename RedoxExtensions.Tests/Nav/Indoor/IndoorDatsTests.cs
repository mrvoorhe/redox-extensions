#nullable enable
using System;
using System.IO;
using System.Linq;

using NUnit.Framework;

using RedoxExtensions.Nav;
using RedoxExtensions.Nav.Indoor;

namespace RedoxExtensions.Tests.Nav.Indoor;

/// <summary>The indoor engine on the real AC client dats (Plan-IndoorPathing §7.2): skipped where there are none
/// (set REDOX_AC_DATS, or acDatsDir in navdata/local.json).  The dats are never in the repo.</summary>
[TestFixture]
[Category("Dats")]
public class IndoorDatsTests
{
    private IndoorPathfinder? _pf;

    private static DatLocation DatsOrSkip()
    {
        var loc = DatSource.Resolve(new DatSourceOptions(), Environment.GetEnvironmentVariable);
        if (!loc.Found)
            Assert.Ignore("No AC client dats: " + string.Join("; ", loc.Tried));
        return loc;
    }

    [OneTimeSetUp]
    public void OpenDats()
    {
        var loc = DatSource.Resolve(new DatSourceOptions(), Environment.GetEnvironmentVariable);
        if (loc.Found)
            _pf = new IndoorPathfinder(loc);
    }

    [OneTimeTearDown]
    public void CloseDats() => _pf?.Dispose();

    private IndoorPathfinder Pathfinder()
    {
        DatsOrSkip();
        return _pf!;
    }

    /// <summary>The walk the Halls kill-task metas could not find: from the drop to the Daily Portals hub.  VT's
    /// proven nav for it is 66.8 m through 012F0125; the planner takes the shorter ramp (object 0200071A) down
    /// through 012F0108, about 53 m.</summary>
    [Test]
    public void TheHallsDropReachesTheDailyPortals()
    {
        var pf = Pathfinder();
        var r = pf.FindPath(new CellPos(0x012F0126, 30.1, -60.1, 6.0), new CellPos(0x012F0100, 1.68, -29.78, 0), new IndoorOptions());
        Assert.That(r.Status, Is.EqualTo(PathStatus.Ok), r.Note);
        Assert.That(r.Length3D, Is.InRange(48.0, 80.0));
        Assert.That(r.Cells, Does.Contain(0x012F0125u).Or.Contain(0x012F0108u));
        Assert.That(r.MinClearance, Is.GreaterThanOrEqualTo(0.45));

        var back = pf.FindPath(new CellPos(0x012F0100, 1.68, -29.78, 0), new CellPos(0x012F0126, 30.1, -60.1, 6.0), new IndoorOptions());
        Assert.That(back.Status, Is.EqualTo(PathStatus.Ok), back.Note);
        Assert.That(back.Length3D, Is.InRange(48.0, 80.0));
    }

    /// <summary>Every arrival in the Facility Hub is on a platform over a ramp that another, unconnected stair
    /// (8A020306/0307) shares its space with; and the level 12 m below is down stairs, not through the open floor.</summary>
    [TestCase(0x8A0201C2u, 60, -60, 0)]
    [TestCase(0x8A020112u, 50, -40, -12)]
    public void TheFacilityHubArrivalIsLeft(uint cell, double x, double y, double z)
    {
        var pf = Pathfinder();
        var arrival = new CellPos(0x8A020212, 58.64, -89.92, 6.01);
        var r = pf.FindPath(arrival, new CellPos(cell, x, y, z), new IndoorOptions());
        Assert.That(r.Status, Is.EqualTo(PathStatus.Ok), r.Note);
        Assert.That(r.Corners.Count, Is.LessThan(40), "string-pulled: one segment that fails the check used to leave a corner every 0.25 m");
        var back = pf.FindPath(new CellPos(cell, x, y, z), arrival, new IndoorOptions());
        Assert.That(back.Status, Is.EqualTo(PathStatus.Ok), back.Note);
        Assert.That(back.Corners.Count, Is.LessThan(40));
    }

    [Test]
    public void TheHallsAreADungeonAndTheirCellsAreLocated()
    {
        var pf = Pathfinder();
        Assert.That(pf.IsDungeonLandblock(0x012F), Is.True);
        Assert.That(pf.IsDungeonCell(0x012F0100), Is.True);
        var hits = pf.LocateAll(new CellPos(0x012F0100, 1.68, -29.78, 0).ToWorld(), 0x012F);
        Assert.That(hits, Is.Not.Empty);
        Assert.That(hits[0].At.Landcell, Is.EqualTo(0x012F0100u));
    }

    /// <summary>Plan 7.2.1: every Town Network walk RynthNav.TownNet proved is found again, within ±10% of its length.</summary>
    [Test]
    public void TheTownNetworkWalksAreAllFoundAgain()
    {
        var loc = DatsOrSkip();
        var nav = NavDataLocator.Resolve(new NavDataOptions(), Environment.GetEnvironmentVariable, out var why);
        var townnet = nav.Dir == null ? null : Path.Combine(nav.Dir, "townnet.json");
        if (townnet == null || !File.Exists(townnet))
            Assert.Ignore("No NavData townnet.json: " + why);
        using var dats = DatSource.Open(loc);
        var r = TownNetOracle.Run(dats, townnet);
        Assert.That(r.Walks, Is.GreaterThan(0));
        Assert.That(r.Passed, Is.EqualTo(r.Walks),
            string.Join("\n", r.Results.Where(x => !x.Pass).Take(10).Select(x => x.ToString())));
        Assert.That(r.MedianRatio, Is.InRange(0.9, 1.1));
    }
}
