using System;

using NUnit.Framework;

using RedoxExtensions.AgentCli;
using RedoxExtensions.Nav;

namespace RedoxExtensions.Tests.Nav;

[TestFixture]
[Category("Nav")]
public class CoordinateTests
{
    [Test]
    public void FromNavMatchesTheCliAndNavCoords()
    {
        var random = new Random(7);
        for (var i = 0; i < 50; i++)
        {
            var ew = (random.NextDouble() - 0.5) * 200;
            var ns = (random.NextDouble() - 0.5) * 200;
            var world = WorldPoint.FromNav(ew, ns);
            Assert.That(world.X, Is.EqualTo(Cli.NavToWorld(ew)).Within(1e-9));
            Assert.That(world.Y, Is.EqualTo(Cli.NavToWorld(ns)).Within(1e-9));
            Assert.That(world.X, Is.EqualTo((ew * 10.0 + 1019.5) * 24.0).Within(1e-9));
        }
    }

    [Test]
    public void NavWorldRoundTrip()
    {
        var back = WorldPoint.FromNav(-42.9496, 80.6733, 0.17).ToNav();
        Assert.That(back.Ew, Is.EqualTo(-42.9496).Within(1e-9));
        Assert.That(back.Ns, Is.EqualTo(80.6733).Within(1e-9));
        Assert.That(back.ZNav, Is.EqualTo(0.17).Within(1e-9));
    }

    [Test]
    public void CellPositionsGoToWorldAndBack()
    {
        var cell = new CellPos(0xC6A90012, 49.27, 42.22, 42.2);
        var world = cell.ToWorld();
        Assert.That(world.X, Is.EqualTo(0xC6 * 192 + 49.27).Within(1e-9));
        Assert.That(world.Landblock, Is.EqualTo((ushort)0xC6A9));
        var again = world.ToOutdoorCell();
        Assert.That(again.Landcell, Is.EqualTo(0xC6A90012u));
        Assert.That(again.X, Is.EqualTo(49.27).Within(1e-9));
        Assert.That(cell.IsIndoor, Is.False);
        Assert.That(new CellPos(0x012F0126, 30, -60, 6).IsIndoor, Is.True);
        Assert.That(new CellPos(0x012F0126, 30, -60, 6).Format(), Is.EqualTo("012F0126 30.00 -60.00 6.00"));
    }

    /// <summary>Indoor cells have negative local y in the Halls (Plan-IndoorPathing §7.1): 012F (30, -60, 6).</summary>
    [Test]
    public void AnIndoorCellGoesToNavAndBack()
    {
        var nav = new CellPos(0x012F0126, 30, -60, 6).ToNav();
        Assert.That(nav.Ew, Is.EqualTo(-101.025).Within(1e-9));
        Assert.That(nav.Ns, Is.EqualTo(-64.6).Within(1e-9));
        var world = WorldPoint.FromNav(nav.Ew, nav.Ns, nav.ZNav);
        Assert.That(world.X - 0x01 * 192, Is.EqualTo(30).Within(1e-6));
        Assert.That(world.Y - 0x2F * 192, Is.EqualTo(-60).Within(1e-6));
        Assert.That(world.Z, Is.EqualTo(6).Within(1e-6));
    }

    [Test]
    public void LandblockIsFFFFOffTheMap()
    {
        Assert.That(new WorldPoint(-5, 10).Landblock, Is.EqualTo((ushort)0xFFFF));
        Assert.That(new WorldPoint(256 * 192.0 + 1, 10).Landblock, Is.EqualTo((ushort)0xFFFF));
        Assert.That(new WorldPoint(193, 385).Landblock, Is.EqualTo((ushort)0x0102));
    }

    [Test]
    public void OffsetUsesNorthClockwise()
    {
        var p = new WorldPoint(100, 100).Offset(90, 10);
        Assert.That(p.X, Is.EqualTo(110).Within(1e-9));
        Assert.That(p.Y, Is.EqualTo(100).Within(1e-9));
        var q = new WorldPoint(100, 100).Offset(0, 10);
        Assert.That(q.Y, Is.EqualTo(110).Within(1e-9));
    }

    [Test]
    public void DistanceIgnoresZWhenEitherIsMissing()
    {
        Assert.That(new WorldPoint(0, 0, 0).DistanceTo(new WorldPoint(3, 4, 12)), Is.EqualTo(13).Within(1e-9));
        Assert.That(new WorldPoint(0, 0).DistanceTo(new WorldPoint(3, 4, 12)), Is.EqualTo(5).Within(1e-9));
    }

    [Test]
    public void NavPointParsing()
    {
        Assert.That(NavPoint.TryParse("42.1N, 33.6E", out var a), Is.True);
        Assert.That((a.Ew, a.Ns), Is.EqualTo((33.6, 42.1)));
        Assert.That(NavPoint.TryParse("33.6 42.1", out var b), Is.True);
        Assert.That((b.Ew, b.Ns), Is.EqualTo((33.6, 42.1)));
        Assert.That(NavPoint.TryParse("junk", out _), Is.False);
        Assert.That(a.Format(), Is.EqualTo("42.1N, 33.6E"));
    }
}
