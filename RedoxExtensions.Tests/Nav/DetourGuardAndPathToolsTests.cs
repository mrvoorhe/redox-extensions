using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using RedoxExtensions.Nav;

namespace RedoxExtensions.Tests.Nav;

[TestFixture]
[Category("Nav")]
public class DetourGuardAndPathToolsTests
{
    private static List<PathCorner> Line(params (double X, double Y)[] points) =>
        points.Select((p, i) => new PathCorner(new WorldPoint(p.X, p.Y, 0), i == 0 ? LegKind.Start : LegKind.Mesh,
            i == 0 ? CornerKind.Start : CornerKind.Turn)).ToList();

    [TestCase(9, 518, true)]
    [TestCase(11, 87, false)]
    [TestCase(11, 170, true)]
    [TestCase(100, 250, false)]
    [TestCase(100, 301, true)]
    [TestCase(30, 119, false)]
    [TestCase(30, 181, true)]
    [TestCase(399, 1500, true)]
    [TestCase(401, 5000, false)]
    public void GuardArithmetic(double straight, double length, bool trips)
    {
        Assert.That(DetourGuard.Default.Trips(length, straight), Is.EqualTo(trips));
    }

    [Test]
    public void NoneNeverTrips()
    {
        Assert.That(DetourGuard.None.Trips(10000, 1), Is.False);
    }

    [Test]
    public void AdvancePassesCornersWithinReachAndAtLookahead()
    {
        var path = Line((0, 0), (10, 0), (10, 10), (30, 10));
        Assert.That(PathTools.Advance(path, 1, new WorldPoint(9, 0), 1.5, 1.5, 6, null), Is.EqualTo(2));
        Assert.That(PathTools.Advance(path, 1, new WorldPoint(5, 0), 1.5, 1.5, 6, null), Is.EqualTo(1));
        Assert.That(PathTools.Advance(path, 1, new WorldPoint(5, 0), 1.5, 1.5, 6, (_, _) => true), Is.EqualTo(2));
        Assert.That(PathTools.Advance(path, 3, new WorldPoint(29, 10), 1.5, 1.5, 6, null), Is.EqualTo(4));
    }

    [Test]
    public void RemainingIsAlongThePath()
    {
        var path = Line((0, 0), (10, 0), (10, 10));
        Assert.That(PathTools.Remaining(path, 1, new WorldPoint(4, 0)), Is.EqualTo(16).Within(1e-9));
        Assert.That(PathTools.Remaining(path, 3, new WorldPoint(4, 0)), Is.EqualTo(0));
    }

    [Test]
    public void ProjectFindsTheNearestLeg()
    {
        var path = Line((0, 0), (10, 0), (10, 10));
        var (leg, cross, along) = PathTools.Project(path, new WorldPoint(11, 4));
        Assert.That(leg, Is.EqualTo(1));
        Assert.That(cross, Is.EqualTo(1).Within(1e-9));
        Assert.That(along, Is.EqualTo(14).Within(1e-9));
    }

    [Test]
    public void UnstickHeadingTakesTheFirstOpenOne()
    {
        Assert.That(PathTools.UnstickHeading(0, 1, _ => true), Is.EqualTo(100).Within(1e-9));
        Assert.That(PathTools.UnstickHeading(0, 1, h => h > 250 && h < 280), Is.EqualTo(260).Within(1e-9));
        Assert.That(PathTools.UnstickHeading(0, 1, _ => false), Is.EqualTo(180).Within(1e-9));
    }
}
