using System;
using System.IO;
using System.Linq;

using NUnit.Framework;

using RedoxExtensions.Nav;

namespace RedoxExtensions.Tests.Nav.RealData;

[TestFixture]
[Category("NavData")]
public class MiniFixtureTests
{
    private static WorldPoint Cell(string cell, double x, double y, double z) =>
        WorldPoint.FromCell(Convert.ToUInt32(cell, 16), x, y, z);

    [Test]
    public void MiniFixtureOpensWithoutAGraph()
    {
        using var data = RealDataLocator.OpenMiniOrSkip();

        Assert.That(data.HasGraph, Is.False);
        Assert.That(data.GetTileKind(0xA9B4), Is.EqualTo(TileKind.Walkable));
        Assert.That(data.GetTileKind(0x0001), Is.Not.EqualTo(TileKind.Walkable));
        Assert.That(data.Location.Layers.Select(l => l.Name), Does.Contain("common"));
    }

    [Test]
    public void HoltburgHopPlansInDirectMode()
    {
        using var data = RealDataLocator.OpenMiniOrSkip();
        var planner = data.CreatePlanner();

        var result = planner.FindPath(WorldPoint.FromNav(56.6450, 33.2676), WorldPoint.FromNav(56.7807, 33.5793), new PathOptions());

        Assert.That(result.Status, Is.EqualTo(PathStatus.Ok), result.Note);
        Assert.That(result.Mode, Is.EqualTo("direct"));
        Assert.That(data.Portals, Is.Not.Empty);
    }

    [Test]
    public void RynthidGapLegTakesTheManualLink()
    {
        using var data = RealDataLocator.OpenMiniOrSkip();
        if (data.ManualLinks.All(l => l.Id != "common-rynthid-gotoloop-s5"))
            Assert.Ignore("overlay link not found");
        var planner = data.CreatePlanner();
        var from = Cell("3032001B", 94.58, 55.37, 119.53);
        var to = Cell("30320022", 96.35, 46.19, 112.43);

        var result = planner.FindPath(from, to, new PathOptions());
        var without = planner.FindPath(from, to, new PathOptions { UseManualLinks = false });

        Assert.That(result.Status, Is.EqualTo(PathStatus.Ok), result.Note);
        Assert.That(result.Corners.Any(c => c.LegIn == LegKind.ManualLink), Is.True);
        Assert.That(result.Length2D, Is.LessThanOrEqualTo(9.3 * 1.2));
        TestContext.Out.WriteLine($"with link {result.Length2D:F1} m; without {without.Status} {without.Length2D:F1} m");
    }

    [Test]
    public void ShoushiBufferCircleBendsAPathThatWouldCrossIt()
    {
        using var data = RealDataLocator.OpenMiniOrSkip();
        var buffer = data.StaticAvoids.FirstOrDefault(a => a.Id == "ilt-shoushi-hub-buffer");
        if (buffer == null)
            Assert.Ignore("ilt overlay not loaded");
        var planner = data.CreatePlanner();
        var c = buffer.Center;
        var from = new WorldPoint(c.X - 14, c.Y, c.Z);
        var to = new WorldPoint(c.X + 14, c.Y, c.Z);

        var with = planner.FindPath(from, to, new PathOptions { Mode = PathMode.Direct });
        var without = planner.FindPath(from, to, new PathOptions { Mode = PathMode.Direct, UseStaticAvoids = false });

        Assert.That(without.Status, Is.EqualTo(PathStatus.Ok), without.Note);
        Assert.That(with.HasPath, Is.True, with.Note);
        foreach (var (a, b) in with.Corners.Zip(with.Corners.Skip(1)))
        {
            double dx = b.At.X - a.At.X, dy = b.At.Y - a.At.Y, l2 = dx * dx + dy * dy;
            var t = l2 < 1e-9 ? 0 : Math.Clamp(((c.X - a.At.X) * dx + (c.Y - a.At.Y) * dy) / l2, 0, 1);
            var d = Math.Sqrt(Math.Pow(a.At.X + t * dx - c.X, 2) + Math.Pow(a.At.Y + t * dy - c.Y, 2));
            Assert.That(d, Is.GreaterThanOrEqualTo(buffer.Radius - 0.05));
        }
    }
}
