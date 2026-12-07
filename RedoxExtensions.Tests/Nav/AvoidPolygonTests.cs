using System;
using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using RedoxExtensions.Nav;

namespace RedoxExtensions.Tests.Nav;

[TestFixture]
[Category("Nav")]
public class AvoidPolygonTests
{
    private static WorldPoint P(double x, double y, double z = double.NaN) => new(x, y, z);

    private static AvoidArea Polygon(string id, (double X, double Y)[] points, bool hard = true, (double, double)? zRange = null)
    {
        var cx = points.Average(p => p.X);
        var cy = points.Average(p => p.Y);
        var r = points.Max(p => Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy)));
        return new AvoidArea(id, "server-object", new WorldPoint(cx, cy, double.NaN), r, points, zRange, hard, Array.Empty<string>(), "ilt");
    }

    private static AvoidArea AsCircle(AvoidArea a, double radius) => a with { Polygon = null, Radius = radius, Center = a.Center with { Z = 0 } };

    private static IPathPlanner Planner(NavData data, params AvoidArea[] areas)
    {
        data.SetOverlay(NavOverlay.Create(avoid: areas));
        return data.CreatePlanner();
    }

    private static bool Crosses(PathResult r, (double X, double Y)[] poly)
    {
        for (var i = 1; i < r.Corners.Count; i++)
        {
            var a = r.Corners[i - 1].At;
            var b = r.Corners[i].At;
            var n = Math.Max(2, (int)Math.Ceiling(a.FlatDistanceTo(b) * 4));
            for (var k = 0; k <= n; k++)
                if (Inside(a.X + (b.X - a.X) * k / n, a.Y + (b.Y - a.Y) * k / n, poly))
                    return true;
        }

        return false;
    }

    private static bool Inside(double x, double y, (double X, double Y)[] p)
    {
        var inside = false;
        for (int i = 0, j = p.Length - 1; i < p.Length; j = i++)
            if ((p[i].Y > y) != (p[j].Y > y) && x < (p[j].X - p[i].X) * (y - p[i].Y) / (p[j].Y - p[i].Y) + p[i].X)
                inside = !inside;
        return inside;
    }

    // An L round the only bridge between two floors: the bridge is in its notch, so the polygon leaves the way open;
    // the circle round the same L (what avoid polygons were before) covers the bridge.
    private static readonly (double X, double Y)[] NotchL =
    {
        (220, 40), (240, 40), (240, 150), (150, 150), (150, 130), (220, 130),
    };

    [Test]
    public void AnLShapedPolygonLeavesTheGapInItsNotchOpenWhereItsCircleClosesIt()
    {
        using var world = SyntheticWorld.Bake(
            SyntheticWorld.Floor(0, 0, 180, 192), SyntheticWorld.Floor(204, 0, 384, 192), SyntheticWorld.Floor(180, 76, 204, 116));
        using var data = world.Open();
        var from = P(50, 20, 0);
        var to = P(330, 20, 0);
        var poly = Polygon("l-notch", NotchL);

        var result = Planner(data, poly).FindPath(from, to, new PathOptions { Mode = PathMode.Direct });

        Assert.That(result.Status, Is.EqualTo(PathStatus.Ok), result.Note);
        Assert.That(result.Note, Does.Not.Contain("avoid-relaxed"));
        Assert.That(result.Note, Does.Not.Contain("through avoid area"));
        Assert.That(result.FellBack, Is.False, "the filter leaves the bridge in");
        Assert.That(result.Corners.Any(c => c.At.X is > 178 and < 206 && c.At.Y is > 75 and < 117), Is.True, "passes the bridge");
        Assert.That(Crosses(result, NotchL), Is.False);

        var circle = Planner(data, AsCircle(poly, poly.Radius)).FindPath(from, to, new PathOptions { Mode = PathMode.Direct });
        Assert.That(circle.Note, Does.Contain("avoid-relaxed: l-notch"), "the circle closes the bridge");
    }

    // A long thin L whose arm crosses the way far from its middle: a circle of the same area round the middle misses
    // the arm and lets the path through it; the polygon bends the path round the arm's end.
    private static readonly (double X, double Y)[] ArmL =
    {
        (60, 20), (70, 20), (70, 100), (160, 100), (160, 110), (60, 110),
    };

    [Test]
    public void AnLShapedPolygonKeepsThePathOffAnArmACircleWouldMiss()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 200, 120));
        using var data = world.Open();
        var from = P(20, 40, 0);
        var to = P(180, 40, 0);
        var poly = Polygon("l-arm", ArmL);
        var area = 10 * 80 + 100 * 10;

        foreach (var hard in new[] { true, false })
        {
            var result = Planner(data, poly with { Hard = hard }).FindPath(from, to, new PathOptions { Mode = PathMode.Direct });
            Assert.That(result.Status, Is.EqualTo(PathStatus.Ok), result.Note);
            Assert.That(Crosses(result, ArmL), Is.False, hard ? "hard" : "soft");
            Assert.That(result.AvoidAreasCrossed, Is.Empty);
            Assert.That(result.Length2D, Is.GreaterThan(160.5));
            Assert.That(result.Length2D, Is.LessThan(200), "round the arm's end, not round the whole L");
        }

        var circle = Planner(data, AsCircle(poly, Math.Sqrt(area / Math.PI))).FindPath(from, to, new PathOptions { Mode = PathMode.Direct });
        Assert.That(Crosses(circle, ArmL), Is.True, "the circle misses the arm");
    }

    [Test]
    public void ZRangeKeepsAPolygonOffTheUpperFloorOnly()
    {
        using var world = SyntheticWorld.Bake(
            SyntheticWorld.Floor(0, 0, 200, 120), SyntheticWorld.Floor(60, 50, 140, 70, 6),
            SyntheticWorld.Ramp(20, 55, 60, 65, 0, 6), SyntheticWorld.Ramp(140, 55, 180, 65, 6, 0));
        using var data = world.Open();
        var square = new (double X, double Y)[] { (95, 40), (105, 40), (105, 80), (95, 80) };
        var planner = Planner(data, Polygon("upper", square, zRange: (5, 8)));

        var ground = planner.FindPath(P(10, 45, 0), P(190, 45, 0), new PathOptions { Mode = PathMode.Direct });
        Assert.That(ground.Status, Is.EqualTo(PathStatus.Ok), ground.Note);
        Assert.That(ground.Length2D, Is.EqualTo(180).Within(1), "the ground floor is not kept off");

        var upper = planner.FindPath(P(70, 60, 6), P(130, 60, 6), new PathOptions { Mode = PathMode.Direct, Guard = DetourGuard.None });
        Assert.That(upper.Status, Is.EqualTo(PathStatus.Ok), upper.Note);
        Assert.That(upper.Note, Does.Not.Contain("avoid-relaxed"));
        for (var i = 1; i < upper.Corners.Count; i++)
        {
            var a = upper.Corners[i - 1].At;
            var b = upper.Corners[i].At;
            if (a.Z > 4 && b.Z > 4)
                Assert.That(Math.Min(a.X, b.X) > 105 || Math.Max(a.X, b.X) < 95, Is.True, $"upper-floor leg {a} {b}");
        }

        Assert.That(planner.WalkableStraight(P(70, 60, 6), P(130, 60, 6)), Is.False);
        Assert.That(planner.WalkableStraight(P(10, 45, 0), P(190, 45, 0)), Is.True);
    }

    [Test]
    public void StartAndGoalInsideAHardPolygonAreAllowed()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 200, 120));
        using var data = world.Open();
        var box = new (double X, double Y)[] { (10, 50), (30, 50), (30, 70), (10, 70) };
        var goalBox = new (double X, double Y)[] { (170, 50), (190, 50), (190, 70), (170, 70) };
        var planner = Planner(data, Polygon("start-box", box), Polygon("goal-box", goalBox));

        var result = planner.FindPath(P(20, 60, 0), P(180, 60, 0), new PathOptions { Mode = PathMode.Direct });

        Assert.That(result.Status, Is.EqualTo(PathStatus.Ok), result.Note);
        Assert.That(result.EndDistance, Is.LessThan(1));
        Assert.That(result.Length2D, Is.EqualTo(160).Within(1));
        Assert.That(planner.WalkableStraight(P(20, 60, 0), P(180, 60, 0)), Is.True);
    }

    [Test]
    public void AHardPolygonSealingACorridorIsRelaxedAndNamed()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 70, 150, 76));
        using var data = world.Open();
        var seal = new (double X, double Y)[] { (70, 65), (80, 65), (80, 81), (70, 81) };
        var planner = Planner(data, Polygon("seal", seal));

        var result = planner.FindPath(P(10, 73, 0), P(140, 73, 0), new PathOptions { Mode = PathMode.Direct, Guard = DetourGuard.None });
        var strict = planner.FindPath(P(10, 73, 0), P(140, 73, 0),
            new PathOptions { Mode = PathMode.Direct, Portals = PortalPolicy.Strict, Guard = DetourGuard.None });

        Assert.That(result.HasPath, Is.True, result.Note);
        Assert.That(result.Note, Does.Contain("avoid-relaxed: seal"));
        Assert.That(strict.Note, Does.Contain("avoid-relaxed: seal"));
        Assert.That(planner.WalkableStraight(P(10, 73, 0), P(140, 73, 0)), Is.False);
    }

    [Test]
    public void ASoftPolygonOnlyBendsAndAHardOneAlsoFilters()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 150, 150));
        using var data = world.Open();
        var small = new (double X, double Y)[] { (74, 74), (76, 74), (76, 76), (74, 76) };
        var plain = Planner(data).FindPath(P(10, 75, 0), P(140, 75, 0), new PathOptions { Mode = PathMode.Direct });
        var soft = Planner(data, Polygon("soft", small, hard: false)).FindPath(P(10, 75, 0), P(140, 75, 0), new PathOptions { Mode = PathMode.Direct });
        var hard = Planner(data, Polygon("hard", small)).FindPath(P(10, 75, 0), P(140, 75, 0), new PathOptions { Mode = PathMode.Direct });

        Assert.That(soft.Status, Is.EqualTo(PathStatus.Ok), soft.Note);
        Assert.That(soft.Length2D - plain.Length2D, Is.InRange(0.0, 3.0));
        Assert.That(Crosses(soft, small), Is.False);
        Assert.That(hard.Status, Is.EqualTo(PathStatus.Ok), hard.Note);
        Assert.That(Crosses(hard, small), Is.False);
        Assert.That(hard.Length2D, Is.GreaterThanOrEqualTo(soft.Length2D - 0.01));
    }

    [Test]
    public void GraphModeKeepsOffAHardPolygon()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 200, 120));
        using var data = world.Open();
        var result = Planner(data, Polygon("l-arm", ArmL)).FindPath(P(20, 40, 0), P(180, 40, 0), new PathOptions { Mode = PathMode.Graph });

        Assert.That(result.Status, Is.EqualTo(PathStatus.Ok), result.Note);
        Assert.That(Crosses(result, ArmL), Is.False);
    }
}
