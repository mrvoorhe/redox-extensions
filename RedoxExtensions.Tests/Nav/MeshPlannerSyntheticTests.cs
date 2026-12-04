using System.Linq;

using NUnit.Framework;

using RedoxExtensions.Nav;

namespace RedoxExtensions.Tests.Nav;

[TestFixture]
[Category("Nav")]
public class MeshPlannerSyntheticTests
{
    private static WorldPoint P(double x, double y, double z = double.NaN) => new(x, y, z);

    [Test]
    public void WallForcesThePathThroughTheBridge()
    {
        using var world = SyntheticWorld.Bake(
            SyntheticWorld.Floor(0, 0, 180, 192), SyntheticWorld.Floor(204, 0, 384, 192), SyntheticWorld.Floor(180, 76, 204, 116));
        using var data = world.Open();
        var planner = data.CreatePlanner();

        var result = planner.FindPath(P(50, 20, 0), P(330, 20, 0), new PathOptions { Mode = PathMode.Direct });

        Assert.That(result.Status, Is.EqualTo(PathStatus.Ok), result.Note);
        Assert.That(result.Length2D, Is.GreaterThan(result.StraightDistance + 15));
        Assert.That(result.Corners.Any(c => c.At.X is > 178 and < 206 && c.At.Y is > 75 and < 117), Is.True, "passes the bridge");
        Assert.That(result.Corners.Skip(1).Any(c => c.LegIn == LegKind.Gap), Is.False);
        Assert.That(planner.WalkableStraight(P(50, 20, 0), P(330, 20, 0)), Is.False);
        Assert.That(planner.WalkableStraight(P(50, 20, 0), P(120, 100, 0)), Is.True);
    }

    [Test]
    public void BridgeCornersKeepClearOfTheEdge()
    {
        using var world = SyntheticWorld.Bake(
            SyntheticWorld.Floor(0, 0, 180, 192), SyntheticWorld.Floor(204, 0, 384, 192), SyntheticWorld.Floor(180, 76, 204, 116));
        using var data = world.Open();
        var planner = data.CreatePlanner();

        var result = planner.FindPath(P(50, 20, 0), P(330, 20, 0), new PathOptions { Mode = PathMode.Direct });

        foreach (var corner in result.Corners.Skip(1).Take(result.Corners.Count - 2))
            Assert.That(planner.TrySnap(corner.At, 1, out var ground) && planner.WallDistance(ground, 5) >= 0.4, Is.True, corner.At.ToString());
    }

    [Test]
    public void GoalWithoutZEndsOnTheGroundAndZSixGoesByTheRamp()
    {
        using var world = SyntheticWorld.Bake(
            SyntheticWorld.Floor(0, 0, 200, 120), SyntheticWorld.Floor(30, 30, 50, 50, 6), SyntheticWorld.Ramp(50, 38, 80, 42, 6, 0));
        using var data = world.Open();
        var planner = data.CreatePlanner();

        Assert.That(planner.FloorsAt(40, 40).Count, Is.EqualTo(2));

        var ground = planner.FindPath(P(100, 60, 0), P(40, 40), new PathOptions { Mode = PathMode.Direct });
        Assert.That(ground.Status, Is.EqualTo(PathStatus.Ok), ground.Note);
        Assert.That(ground.Corners[^1].At.Z, Is.EqualTo(0).Within(0.6));

        var upper = planner.FindPath(P(100, 60, 0), P(40, 40, 6), new PathOptions { Mode = PathMode.Direct });
        Assert.That(upper.Status, Is.EqualTo(PathStatus.Ok), upper.Note);
        Assert.That(upper.Corners[^1].At.Z, Is.EqualTo(6).Within(0.6));
        Assert.That(upper.Corners.Any(c => c.At.X is > 49 and < 81 && c.At.Y is > 36 and < 44), Is.True, "uses the ramp");
    }

    [Test]
    public void GapLegIsMarkedAndNoGapsRefuses()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 100, 100), SyntheticWorld.Floor(100, 0, 200, 100, 6));
        using var data = world.Open();
        var planner = data.CreatePlanner();

        var allowed = planner.FindPath(P(50, 50, 0), P(150, 50, 6), new PathOptions { Mode = PathMode.Graph });
        Assert.That(allowed.Status, Is.EqualTo(PathStatus.Partial), allowed.Note);
        Assert.That(allowed.Gaps, Is.GreaterThan(0));
        Assert.That(allowed.Corners.Any(c => c.LegIn == LegKind.Gap), Is.True);

        var refused = planner.FindPath(P(50, 50, 0), P(150, 50, 6), new PathOptions { Mode = PathMode.Graph, AllowGaps = false });
        Assert.That(refused.Status, Is.EqualTo(PathStatus.NoPath));
    }

    [Test]
    public void PortalCircleBendsThePathAndASealedCorridorFallsBackOrFailsStrict()
    {
        using var open = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 150, 150));
        using var openData = open.Open();
        var planner = openData.CreatePlanner();
        var portal = new AvoidCircle(75, 75, 4, AvoidKind.Portal, "Test Portal", true);

        var plain = planner.FindPath(P(10, 75, 0), P(140, 75, 0), new PathOptions { Mode = PathMode.Direct });
        var bent = planner.FindPath(P(10, 75, 0), P(140, 75, 0), new PathOptions { Mode = PathMode.Direct, Avoid = new[] { portal } });
        Assert.That(bent.Status, Is.EqualTo(PathStatus.Ok), bent.Note);
        Assert.That(bent.Length2D, Is.GreaterThan(plain.Length2D));
        for (var i = 1; i < bent.Corners.Count; i++)
            Assert.That(DistanceToSegment(75, 75, bent.Corners[i - 1].At, bent.Corners[i].At), Is.GreaterThanOrEqualTo(3.9));

        using var corridor = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 70, 150, 76));
        using var corridorData = corridor.Open();
        var cp = corridorData.CreatePlanner();
        var seal = new AvoidCircle(75, 73, 4, AvoidKind.Portal, "Sealing Portal", true);
        var from = P(10, 73, 0);
        var to = P(140, 73, 0);

        var fallback = cp.FindPath(from, to, new PathOptions { Mode = PathMode.Direct, Avoid = new[] { seal }, Guard = DetourGuard.None });
        Assert.That(fallback.Status, Is.EqualTo(PathStatus.Ok), fallback.Note);
        Assert.That(fallback.FellBack, Is.True);

        var strict = cp.FindPath(from, to, new PathOptions { Mode = PathMode.Direct, Portals = PortalPolicy.Strict, Avoid = new[] { seal }, Guard = DetourGuard.None });
        Assert.That(strict.Status, Is.EqualTo(PathStatus.NoPath));

        var through = cp.FindPath(from, to, new PathOptions { Mode = PathMode.Direct, Avoid = new[] { seal }, TargetPortal = P(75, 73, 0) });
        Assert.That(through.Status, Is.EqualTo(PathStatus.Ok), through.Note);
        Assert.That(through.FellBack, Is.False);
    }

    [Test]
    public void SoftCircleBendsLessThanThreeMetersAndDoesNotChangeTheCorridor()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 150, 150));
        using var data = world.Open();
        var planner = data.CreatePlanner();
        var soft = new AvoidCircle(75, 75, 1.2, AvoidKind.Npc, "Test Npc", false);
        var hard = soft with { Hard = true };

        var plain = planner.FindPath(P(10, 75, 0), P(140, 75, 0), new PathOptions { Mode = PathMode.Direct });
        var bent = planner.FindPath(P(10, 75, 0), P(140, 75, 0), new PathOptions { Mode = PathMode.Direct, Avoid = new[] { soft } });
        var filtered = planner.FindPath(P(10, 75, 0), P(140, 75, 0), new PathOptions { Mode = PathMode.Direct, Avoid = new[] { hard } });

        Assert.That(bent.Status, Is.EqualTo(PathStatus.Ok), bent.Note);
        Assert.That(bent.Length2D - plain.Length2D, Is.InRange(0.0, 3.0));
        Assert.That(bent.FellBack, Is.False);
        Assert.That(filtered.Length2D, Is.GreaterThanOrEqualTo(bent.Length2D - 0.01));
    }

    [Test]
    public void StubTileIsADungeon()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(50, 50, 60, 60));
        using var data = world.Open();

        Assert.That(data.GetTileKind(0x0000), Is.EqualTo(TileKind.Stub));
        Assert.That(data.Classify(0, P(55, 55)), Is.EqualTo(LocationKind.Dungeon));
        Assert.That(data.CreatePlanner().FindPath(P(52, 52, 0), P(58, 58, 0), new PathOptions()).Status, Is.EqualTo(PathStatus.Indoor));
    }

    [Test]
    public void IndoorCellOutsideItsLandblockIsADungeon()
    {
        // Town Network: landblock 0x0007 has a walkable corner tile, but its cells sit at y -74, outside it.
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 192, 192));
        using var data = world.Open();
        var hub = new CellPos(0x0000016E, 100, -74, 0);
        var house = new CellPos(0x00000105, 100, 74, 0);

        Assert.That(data.GetTileKind(0x0000), Is.EqualTo(TileKind.Walkable));
        Assert.That(data.Classify(hub.Landcell, hub.ToWorld()), Is.EqualTo(LocationKind.Dungeon));
        Assert.That(data.Classify(house.Landcell, house.ToWorld()), Is.EqualTo(LocationKind.BuildingInterior));
    }

    [Test]
    public void MissingTilesAreNoDataAndNotFetchedInASubset()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 100, 100));
        using var full = world.Open();
        using var subset = world.Open("subset");

        Assert.That(full.GetTileKind(0x0505), Is.EqualTo(TileKind.Missing));
        Assert.That(subset.GetTileKind(0x0505), Is.EqualTo(TileKind.NotFetched));
        Assert.That(full.Classify(0, P(5 * 192 + 5, 5 * 192 + 5)), Is.EqualTo(LocationKind.NoData));
        Assert.That(full.CreatePlanner().FindPath(P(10, 10, 0), P(5 * 192 + 5, 5 * 192 + 5, 0), new PathOptions()).Status, Is.EqualTo(PathStatus.NoData));
    }

    private static double DistanceToSegment(double px, double py, WorldPoint a, WorldPoint b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var l2 = dx * dx + dy * dy;
        var t = l2 < 1e-12 ? 0 : System.Math.Clamp(((px - a.X) * dx + (py - a.Y) * dy) / l2, 0, 1);
        return System.Math.Sqrt(System.Math.Pow(a.X + t * dx - px, 2) + System.Math.Pow(a.Y + t * dy - py, 2));
    }
}
