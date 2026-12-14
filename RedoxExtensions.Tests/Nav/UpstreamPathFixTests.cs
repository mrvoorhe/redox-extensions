using System;
using System.Linq;

using NUnit.Framework;

using RedoxExtensions.Nav;

namespace RedoxExtensions.Tests.Nav;

/// <summary>
/// RynthSuite 2026.12.12.2's NavPathQuery fixes, through both direct planners: the vendored FindPathEx (no avoid areas)
/// and DirectPath (an avoid area anywhere routes through it).
/// </summary>
[TestFixture]
[Category("Nav")]
public class UpstreamPathFixTests
{
    private static WorldPoint P(double x, double y, double z = double.NaN) => new(x, y, z);

    private static readonly (double X, double Y)[] FarSquare = { (5, 190), (10, 190), (10, 195), (5, 195) };

    private static AvoidArea Area(string id, (double X, double Y)[] points)
    {
        var cx = points.Average(p => p.X);
        var cy = points.Average(p => p.Y);
        var r = points.Max(p => Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy)));
        return new AvoidArea(id, "server-object", new WorldPoint(cx, cy, double.NaN), r, points, null, true, Array.Empty<string>(), "ilt");
    }

    private static IPathPlanner Planner(NavData data, params AvoidArea[] areas)
    {
        if (areas.Length > 0)
            data.SetOverlay(NavOverlay.Create(avoid: areas));
        return data.CreatePlanner();
    }

    // A strip of floor 2 u off the big floor's east edge: eroded by the agent radius it's a piece of mesh joined to nothing.
    [TestCase(false, TestName = "StartOnACrumbStepsOffIt(vendored)")]
    [TestCase(true, TestName = "StartOnACrumbStepsOffIt(DirectPath)")]
    public void StartOnACrumbStepsOffIt(bool direct)
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 100, 100), SyntheticWorld.Floor(101.5f, 40, 105.5f, 44));
        using var data = world.Open();
        var planner = direct ? Planner(data, Area("far", FarSquare)) : Planner(data);

        var result = planner.FindPath(P(102.2, 42, 0), P(20, 42, 0), new PathOptions { Mode = PathMode.Direct });

        Assert.That(result.Status, Is.EqualTo(PathStatus.Ok), result.Note);
        Assert.That(result.Corners[0].At.X, Is.EqualTo(102.2).Within(0.3), "starts where it stands");
        Assert.That(result.Corners[1].At.X, Is.InRange(98.5, 100.0), "first leg steps onto the big floor");
        Assert.That(result.Corners[^1].At.X, Is.EqualTo(20).Within(0.5));
    }

    // Two floors joined only by a narrow strip (one navmesh polygon) and, far round, by a walkway to the north. A portal
    // circle grazes the strip's south edge: keeping out of every polygon it touches sends the path round the north.
    private static SyntheticWorld StripWorld() => SyntheticWorld.Bake(
        SyntheticWorld.Floor(0, 0, 50, 100), SyntheticWorld.Floor(150, 0, 200, 100),
        SyntheticWorld.Floor(52, 40, 148, 60), SyntheticWorld.Floor(50, 45, 52, 55), SyntheticWorld.Floor(148, 45, 150, 55),
        SyntheticWorld.Floor(0, 102, 200, 112), SyntheticWorld.Floor(10, 100, 20, 102), SyntheticWorld.Floor(180, 100, 190, 102));

    private static readonly AvoidCircle EdgePortal = new(100, 41.5, 2, AvoidKind.Portal, "Edge Portal", true);

    [TestCase(false, TestName = "PlainCorridorClearOfThePortalIsTaken(vendored)")]
    [TestCase(true, TestName = "PlainCorridorClearOfThePortalIsTaken(DirectPath)")]
    public void PlainCorridorClearOfThePortalIsTaken(bool direct)
    {
        using var world = StripWorld();
        using var data = world.Open();
        var planner = direct ? Planner(data, Area("far", FarSquare)) : Planner(data);

        var result = planner.FindPath(P(25, 50, 0), P(175, 50, 0), new PathOptions { Mode = PathMode.Direct, Avoid = new[] { EdgePortal } });

        Assert.That(result.Status, Is.EqualTo(PathStatus.Ok), result.Note);
        Assert.That(result.FellBack, Is.False);
        Assert.That(result.Length2D, Is.LessThan(155), "through the strip, not round the north");
        for (var i = 1; i < result.Corners.Count; i++)
            Assert.That(DistanceToSegment(100, 41.5, result.Corners[i - 1].At, result.Corners[i].At),
                Is.GreaterThanOrEqualTo(4));
    }

    [Test]
    public void PlainCorridorThroughAnAvoidAreaIsNotTaken()
    {
        using var world = StripWorld();
        using var data = world.Open();
        var planner = Planner(data, Area("strip", new[] { (90.0, 45.0), (110.0, 45.0), (110.0, 58.0), (90.0, 58.0) }));

        var result = planner.FindPath(P(25, 50, 0), P(175, 50, 0), new PathOptions { Mode = PathMode.Direct, Avoid = new[] { EdgePortal } });

        Assert.That(result.Status, Is.EqualTo(PathStatus.Ok), result.Note);
        Assert.That(result.Length2D, Is.GreaterThan(250), "round the north");
    }

    private static double DistanceToSegment(double x, double y, WorldPoint a, WorldPoint b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y, l2 = dx * dx + dy * dy;
        var t = l2 == 0 ? 0 : Math.Clamp(((x - a.X) * dx + (y - a.Y) * dy) / l2, 0, 1);
        double px = a.X + t * dx - x, py = a.Y + t * dy - y;
        return Math.Sqrt(px * px + py * py);
    }
}
