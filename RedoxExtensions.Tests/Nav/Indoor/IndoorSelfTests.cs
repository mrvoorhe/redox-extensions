#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;

using NUnit.Framework;

using RedoxExtensions.Nav;
using RedoxExtensions.Nav.Indoor;

using RynthNav.TownNet;

namespace RedoxExtensions.Tests.Nav.Indoor;

/// <summary>The indoor engine on made-up floors, no dats.  The two-room fixture is RynthNav.TownNet's SelfTest
/// (two 10 x 10 m rooms joined by a 2 m doorway, a pillar in the second); the others are the geometry rules the
/// dungeon ground truth taught us (directional steps, sloped ceilings, folded doorways, stairs over ramps).</summary>
[TestFixture]
[Category("Nav")]
public class IndoorSelfTests
{
    private const ushort Lb = 0x0101;
    private const uint A = 0x01010100, B = 0x01010101, C = 0x01010102;
    private const float Base = 192f; // landblock 0x0101: world = 192 + local on both axes

    private static Vector3[] Quad(float x0, float y0, float x1, float y1, float z) =>
        new[] { new Vector3(x0, y0, z), new Vector3(x1, y0, z), new Vector3(x1, y1, z), new Vector3(x0, y1, z) };

    /// <summary>An upright wall from (x0, y0) to (x1, y1) between heights z0 and z1.</summary>
    private static Vector3[] Wall(float x0, float y0, float x1, float y1, float z0 = 0, float z1 = 4) =>
        new[] { new Vector3(x0, y0, z0), new Vector3(x1, y1, z0), new Vector3(x1, y1, z1), new Vector3(x0, y0, z1) };

    private static void Join(EnvCell a, EnvCell b, Vector3[] door)
    {
        a.Portals.Add(new CellPortal { OtherCell = (ushort)(b.Id & 0xFFFF), Polygon = door });
        b.Portals.Add(new CellPortal { OtherCell = (ushort)(a.Id & 0xFFFF), Polygon = door });
    }

    private static IndoorWorld TwoRooms(bool doorway = true)
    {
        var w = new IndoorWorld { Landblock = Lb, AgentRadius = 0.5f };
        var a = new EnvCell { Id = A, Floors = { Quad(0, 0, 10, 10, 0) } };
        var b = new EnvCell { Id = B, Floors = { Quad(10, 0, 20, 10, 0) } };
        foreach (var c in new[] { a, b })
        {
            float x0 = c == a ? 0 : 10, x1 = x0 + 10;
            c.Walls.Add(Wall(x0, 0, x1, 0));
            c.Walls.Add(Wall(x0, 10, x1, 10));
            c.Walls.Add(Wall(c == a ? 0 : 20, 0, c == a ? 0 : 20, 10));
            c.Walls.Add(Wall(10, 0, 10, 4));
            c.Walls.Add(Wall(10, 6, 10, 10));
            if (!doorway)
                c.Walls.Add(Wall(10, 4, 10, 6));
        }

        if (doorway)
            Join(a, b, Wall(10, 4, 10, 6));
        w.Cells[A] = a;
        w.Cells[B] = b;
        w.Derive();
        w.AddSolid(Footprint.Disc(15, 3, 0.5f, 0, 3, "pillar"));
        return w;
    }

    private static PathResult Plan(IndoorWorld w, uint fromCell, Vector3 from, uint toCell, Vector3 to, IndoorOptions? options = null) =>
        IndoorPathfinder.Plan(w, new CellPos(fromCell, from.X, from.Y, from.Z), new CellPos(toCell, to.X, to.Y, to.Z),
            options ?? new IndoorOptions(), Stopwatch.StartNew());

    private static List<Vector2> Local(PathResult r) =>
        r.Corners.Select(c => new Vector2((float)(c.At.X - Base), (float)(c.At.Y - Base))).ToList();

    [Test]
    public void TheTraceChangesCellOnlyThroughADoorway()
    {
        var w = TwoRooms();
        Assert.That(w.Trace(new Vector3(5, 5, 0), new Vector3(15, 5, 0), A, out _), Is.EqualTo(new[] { A, B }));
        Assert.That(w.Trace(new Vector3(5, 1, 0), new Vector3(15, 1, 0), A, out var why), Is.Null, "through the wall");
        Assert.That(why, Is.Not.Empty);
        Assert.That(w.Trace(new Vector3(5, 5, 0), new Vector3(5, 12, 0), A, out _), Is.Null, "off the floor");
    }

    private static IndoorOptions Remember(ulong key, string name) =>
        new() { RememberedDoors = new Dictionary<ulong, string> { [key] = name } };

    [Test]
    public void ARememberedDoorwayGetsADoorCornerAMeterAndAHalfBefore()
    {
        var w = TwoRooms();
        var plain = Plan(w, A, new Vector3(2, 5, 0), B, new Vector3(18, 5, 0));
        var r = Plan(w, A, new Vector3(2, 5, 0), B, new Vector3(18, 5, 0), Remember(DoorwayRef.KeyOf(A, B), "Oak Door"));
        Assert.That(r.Status, Is.EqualTo(PathStatus.Ok), r.Note);
        var doors = r.Corners.Where(c => c.Kind == CornerKind.Door).ToList();
        Assert.That(doors, Has.Count.EqualTo(1));
        Assert.That(doors[0].Note, Is.EqualTo("Oak Door"));
        Assert.That(doors[0].At.X - Base, Is.EqualTo(10 - IndoorPathfinder.DoorLead).Within(0.05), "1.2 m before the wall line");
        Assert.That(doors[0].At.Y - Base, Is.EqualTo(5).Within(0.05));
        Assert.That(doors[0].Landcell, Is.EqualTo(A));
        Assert.That(r.Corners[0].Kind, Is.EqualTo(CornerKind.Start));
        Assert.That(r.Corners[^1].Kind, Is.EqualTo(CornerKind.Goal));
        Assert.That(r.Length2D, Is.EqualTo(plain.Length2D).Within(0.01), "the extra corner is on the walk");
        Assert.That(r.Cells, Is.EqualTo(plain.Cells));

        Assert.That(plain.Corners.Any(c => c.Kind == CornerKind.Door), Is.False, "no memory, no Door corner");
        var other = Plan(w, A, new Vector3(2, 5, 0), B, new Vector3(18, 5, 0), Remember(DoorwayRef.KeyOf(A, C), "Other"));
        Assert.That(other.Corners.Any(c => c.Kind == CornerKind.Door), Is.False, "a different doorway");
    }

    [Test]
    public void ADoorCornerIsNotMadeOfTheStartCorner()
    {
        var w = TwoRooms();
        var r = Plan(w, A, new Vector3(9.5f, 5, 0), B, new Vector3(18, 5, 0), Remember(DoorwayRef.KeyOf(A, B), "Oak Door"));
        Assert.That(r.Status, Is.EqualTo(PathStatus.Ok), r.Note);
        Assert.That(r.Corners[0].Kind, Is.EqualTo(CornerKind.Start));
        Assert.That(r.Corners.Any(c => c.Kind == CornerKind.Door), Is.False, "the start is 0.5 m from the doorway");
    }

    [Test]
    public void DoorwayNearFindsTheDoorwayWithinTheRange()
    {
        var w = TwoRooms();
        var hit = IndoorPathfinder.DoorwayNearIn(w, new WorldPoint(Base + 10, Base + 5), 2);
        Assert.That(hit, Is.Not.Null);
        Assert.That(hit!.Value.Key, Is.EqualTo(DoorwayRef.KeyOf(A, B)));
        Assert.That(hit.Value.Center.X, Is.EqualTo(Base + 10).Within(0.01));
        Assert.That(IndoorPathfinder.DoorwayNearIn(w, new WorldPoint(Base + 11.9, Base + 5), 2), Is.Not.Null, "1.9 m");
        Assert.That(IndoorPathfinder.DoorwayNearIn(w, new WorldPoint(Base + 12.1, Base + 5), 2), Is.Null, "2.1 m");
        Assert.That(IndoorPathfinder.DoorwayNearIn(w, new WorldPoint(Base + 10, Base + 5, 5), 2), Is.Null, "5 m above");
    }

    [Test]
    public void TheGridSeesThePillarAndTheWalls()
    {
        var w = TwoRooms();
        w.EnsureSolids(new[] { A, B });
        var grid = new NavGrid(w, new[] { A, B });
        var nearPillar = grid.Nearest(B, 15f, 2.6f, _ => true);
        Assert.That(grid.Clear[nearPillar], Is.LessThan(0.2f));
        var middle = grid.Nearest(A, 5f, 5f, _ => true);
        Assert.That(grid.Clear[middle], Is.EqualTo(NavGrid.ClearMax).Within(0.01f), "mid-room clearance is capped");
        var byWall = grid.Nearest(A, 0.6f, 5f, _ => true);
        Assert.That(grid.Clear[byWall], Is.LessThan(0.7f));
    }

    [Test]
    public void AWalkGoesThroughTheDoorwayAndKeepsClear()
    {
        var w = TwoRooms();
        var r = Plan(w, A, new Vector3(2, 8.5f, 0), B, new Vector3(18, 8, 0));
        Assert.That(r.Status, Is.EqualTo(PathStatus.Ok), r.Note);
        Assert.That(r.Cells, Is.EqualTo(new[] { A, B }));
        Assert.That(r.MinClearance, Is.GreaterThanOrEqualTo(w.AgentRadius));
        var pts = Local(r);
        Assert.That(Vector2.Distance(pts[^1], new Vector2(18, 8)), Is.LessThan(0.01f), "it ends at the goal");
        var door = false;
        for (var i = 1; i < pts.Count; i++)
        {
            Vector2 a = pts[i - 1], b = pts[i];
            if ((a.X - 10) * (b.X - 10) <= 0 && b.X != a.X)
            {
                var y = a.Y + (b.Y - a.Y) * (10 - a.X) / (b.X - a.X);
                door = y > 4f && y < 6f;
            }
        }

        Assert.That(door, Is.True, "it crosses the wall line inside the doorway");
        Assert.That(r.Length2D, Is.InRange(16.0, 22.0));
    }

    [Test]
    public void AWalkStaysOutOfAKeepOut()
    {
        var w = TwoRooms();
        var keepOut = new KeepOut(new CellPos(B, 14, 8, 0), 1.2, "portal", null);
        var r = Plan(w, A, new Vector3(2, 8.5f, 0), B, new Vector3(18, 8, 0), new IndoorOptions { KeepOuts = new[] { keepOut } });
        Assert.That(r.Status, Is.EqualTo(PathStatus.Ok), r.Note);
        var pts = Local(r);
        for (var i = 1; i < pts.Count; i++)
            Assert.That(SegmentDistance(new Vector2(14, 8), pts[i - 1], pts[i]), Is.GreaterThanOrEqualTo(1.2f), $"segment {i}");
    }

    [Test]
    public void AWalledUpRoomHasNoWalk()
    {
        var w = TwoRooms(doorway: false);
        var r = Plan(w, A, new Vector3(2, 2, 0), B, new Vector3(18, 8, 0));
        Assert.That(r.Status, Is.EqualTo(PathStatus.NoPath));
        Assert.That(r.HasPath, Is.False);
    }

    [Test]
    public void TheCheckRefusesAShortcutThroughTheWall()
    {
        var w = TwoRooms();
        w.EnsureSolids(new[] { A, B });
        var planner = new WalkPlanner(w, new NavGrid(w, new[] { A, B }));
        var cut = new Walk { Points = { new Waypoint(A, new Vector3(2, 2, 0)), new Waypoint(B, new Vector3(18, 2, 0)) } };
        planner.Check(cut, null);
        Assert.That(cut.Error, Is.Not.Null);
    }

    /// <summary>Room A at z 0, room C next to it (y 10-20) 1 m lower: a 1 m step is down within the human's
    /// StepDownHeight (1.5 m) but up beyond its StepUpHeight (0.6 m).</summary>
    [Test]
    public void StepsGoDownFurtherThanUp()
    {
        var w = new IndoorWorld { Landblock = Lb, AgentRadius = 0.5f, StepUpLimit = 0.6f, StepDownLimit = 1.5f };
        var a = new EnvCell { Id = A, Floors = { Quad(0, 0, 10, 10, 0) }, Walls = { Wall(0, 0, 10, 0), Wall(0, 0, 0, 10), Wall(10, 0, 10, 10) } };
        var c = new EnvCell { Id = C, Floors = { Quad(0, 10, 10, 20, -1) }, Walls = { Wall(0, 20, 10, 20, -1, 3), Wall(0, 10, 0, 20, -1, 3), Wall(10, 10, 10, 20, -1, 3) } };
        Join(a, c, Wall(3, 10, 7, 10, -1, 4));
        w.Cells[A] = a;
        w.Cells[C] = c;
        w.Derive();

        var down = Plan(w, A, new Vector3(5, 5, 0), C, new Vector3(5, 15, -1));
        Assert.That(down.Status, Is.EqualTo(PathStatus.Ok), down.Note + " corners " + string.Join(" ", down.Corners.Select(c => $"({c.At.X - Base:F2},{c.At.Y - Base:F2},{c.At.Z:F2})")));
        var up = Plan(w, C, new Vector3(5, 15, -1), A, new Vector3(5, 5, 0));
        Assert.That(up.Status, Is.Not.EqualTo(PathStatus.Ok), "1 m is too high to step up");
    }

    /// <summary>A ceiling sloping from 1 m to 5 m over flat floor: only where it is below head height is it in the way.</summary>
    [Test]
    public void ASlopedCeilingBlocksOnlyWhereItIsLow()
    {
        var ceiling = new[] { new Vector3(0, 0, 1), new Vector3(10, 0, 5), new Vector3(10, 10, 5), new Vector3(0, 10, 1) };
        var f = Footprint.FromPolygon(ceiling, "ceiling");
        Assert.That(f.Sloped, Is.True);
        Assert.That(f.Blocks(0), Is.True);
        Assert.That(f.Dist(1, 5, 0), Is.EqualTo(0).Within(1e-3), "under the low end");
        var lowPartEndsAt = (IndoorWorld.BodyHeight - 1f) / 0.4f;
        Assert.That(f.Dist(8, 5, 0), Is.EqualTo(8 - lowPartEndsAt).Within(0.01), "under the high end, only the low part counts");
        Assert.That(f.Dist(8, 5), Is.EqualTo(0).Within(1e-3), "the plan distance alone would block it");
    }

    /// <summary>A tunnel mouth whose doorway polygon folds: it meets the floor only at the cell boundary (x = 10) and
    /// leans back above it, so a step at waist height misses it and only one near the floor crosses.</summary>
    [Test]
    public void AFoldedDoorwayIsCrossedNearTheFloor()
    {
        var mouth = new[]
        {
            new Vector3(10, -2.3f, 0), new Vector3(8.5f, -2.7f, 2.1f), new Vector3(7, -2.3f, 3),
            new Vector3(7, 2.3f, 3), new Vector3(8.5f, 2.7f, 2.1f), new Vector3(10, 2.3f, 0),
        };
        Vector3 a = new(9.9f, 0, 0), b = new(10.1f, 0, 0);
        Assert.That(Geo.SegmentCrosses(mouth, a + new Vector3(0, 0, 0.6f), b + new Vector3(0, 0, 0.6f)), Is.False, "at waist height");
        Assert.That(IndoorWorld.StepCrosses(new[] { mouth }, a, b), Is.True);
    }

    /// <summary>Stair treads laid over a cell's sloped floor, 0.3 m above it: one level, and the treads are it.</summary>
    [Test]
    public void TheHigherSurfaceWithinAStepIsTheFloor()
    {
        var w = new IndoorWorld { Landblock = Lb };
        w.Cells[A] = new EnvCell { Id = A, Floors = { Quad(0, 0, 10, 10, 0), Quad(2, 2, 4, 4, 0.3f) } };
        w.Derive();
        var grid = new NavGrid(w, new[] { A });
        var under = grid.Around(3.1f, 3.1f, 0f).ToList();
        Assert.That(under, Has.Count.EqualTo(1));
        Assert.That(grid.Z[under[0]], Is.EqualTo(0.3f).Within(1e-4));
    }

    /// <summary>A ramp in A rises 0 → 2 m and comes up through a hole (x 4-8) in B's floor at 2 m, meeting it at
    /// the hole's far edge (Kinoko red 5B460113): the feet never pass through the doorway's plane.</summary>
    [Test]
    public void ARampComesUpThroughAHoleInTheFloorAbove()
    {
        var w = new IndoorWorld { Landblock = Lb, AgentRadius = 0.5f };
        var ramp = new[] { new Vector3(0, 0, 0), new Vector3(8, 0, 2), new Vector3(8, 4, 2), new Vector3(0, 4, 0) };
        var a = new EnvCell { Id = A, Floors = { ramp } };
        var b = new EnvCell { Id = B, Floors = { Quad(8, -3, 14, 7, 2), Quad(4, -3, 8, 0, 2), Quad(4, 4, 8, 7, 2) } };
        var hole = Quad(4, 0, 8, 4, 2);
        Join(a, b, hole);
        w.Cells[A] = a;
        w.Cells[B] = b;
        w.Derive();

        Vector3 top = new(7.98f, 2, 1.995f), beyond = new(8.03f, 2, 2);
        Assert.That(IndoorWorld.StepCrosses(new[] { hole }, top, beyond), Is.False, "no lift passes through the plane");
        Assert.That(w.Crosses(A, B, top, beyond), Is.True);
        Assert.That(w.Crosses(A, B, new Vector3(5, 2, 1.25f), new Vector3(5.05f, 2, 1.26f)), Is.False, "under the hole, not out of it");
        Assert.That(w.Trace(new Vector3(1, 2, 0.25f), new Vector3(12, 2, 2), A, out var why), Is.EqualTo(new[] { A, B }), why);
        Assert.That(w.Trace(new Vector3(12, 2, 2), new Vector3(1, 2, 0.25f), B, out why), Is.EqualTo(new[] { B, A }), why);
        Assert.That(Plan(w, A, new Vector3(1, 2, 0.25f), B, new Vector3(12, 2, 2), new IndoorOptions { ExtraClear = 0 }).Status, Is.EqualTo(PathStatus.Ok));
    }

    /// <summary>A stair in A climbs to 2 m at x 0, above A's top at 1.5 m, through two floorless cells (X1, X2) to
    /// the landing L beyond x 0 (aKTGraveyard 482E0105 → 010B → 0117 → 0118).</summary>
    [Test]
    public void AStairTopCanStandTwoAirCellsAboveItsStairwell()
    {
        const uint X1 = 0x01010103, X2 = 0x01010104, L = 0x01010105;
        var w = new IndoorWorld { Landblock = Lb, AgentRadius = 0.5f };
        var stair = new[] { new Vector3(0, 0, 2), new Vector3(10, 0, 0), new Vector3(10, 4, 0), new Vector3(0, 4, 2) };
        var a = new EnvCell { Id = A, Floors = { stair } };
        var x1 = new EnvCell { Id = X1 };
        var x2 = new EnvCell { Id = X2 };
        var l = new EnvCell { Id = L, Floors = { Quad(-5, 0, 0, 4, 2) } };
        Join(a, x1, Quad(0, 0, 10, 4, 1.5f));
        Join(x1, x2, Quad(0, 0, 10, 4, 1.9f));
        Join(x2, l, Wall(0, 0, 0, 4, 1.9f, 5));
        foreach (var c in new[] { a, x1, x2, l })
            w.Cells[c.Id] = c;
        w.Derive();

        Assert.That(w.StepTargets(a), Does.Contain(L));
        Assert.That(w.Trace(new Vector3(8, 2, 0.4f), new Vector3(-3, 2, 2), A, out var why), Is.EqualTo(new[] { A, L }), why);
    }

    /// <summary>A platform a step (0.55 m) up, over floor a solid fills (where a staircase's underside comes within a
    /// step of its treads): the solid is no nearer the platform's top for being near the floor beneath it.</summary>
    [Test]
    public void ClearanceUnderAPlatformDoesNotRiseOntoIt()
    {
        var w = new IndoorWorld { Landblock = Lb, AgentRadius = 0.5f, StepUpLimit = 0.6f, StepDownLimit = 1.5f };
        w.Cells[A] = new EnvCell { Id = A, Floors = { Quad(0, 0, 10, 10, 0), Quad(2, 2, 8, 8, 0.55f) } };
        w.Derive();
        w.AddSolid(Footprint.Disc(5, 5, 2.5f, 0, 0.8f, "under the platform"));
        var grid = new NavGrid(w, new[] { A });
        var top = grid.Around(5.1f, 5.1f, 0f).Single(i => grid.Z[i] > 0.3f);
        Assert.That(grid.Clear[top], Is.EqualTo(NavGrid.ClearMax).Within(0.01f));
        var beneath = grid.Around(5.1f, 5.1f, 0f).Single(i => grid.Z[i] < 0.3f);
        Assert.That(grid.Clear[beneath], Is.EqualTo(0).Within(0.01f));
    }

    [Test]
    public void SmoothingNeverCutsCloserThanTheBody()
    {
        var w = TwoRooms();
        var grid = new NavGrid(w, new[] { A, B });
        foreach (var extra in new[] { 0f, 0.05f, 0.25f, 0.5f })
            Assert.That(new WalkPlanner(w, grid, extra).SmoothClear, Is.GreaterThanOrEqualTo(new WalkPlanner(w, grid, extra).MustClear));
    }

    /// <summary>A stair object overlapping two cells is floor of each only over that cell's own floor, so a point on
    /// it beyond a cell's doorway is not that cell's (aKTGraveyard 482E010C).</summary>
    [Test]
    public void AnObjectFloorIsACellsOnlyOverItsOwnFloor()
    {
        var w = TwoRooms();
        w.AddObjectFloors();
        var tread = Quad(8, 4, 12, 6, 0.3f);
        w.ObjectFloors.Add(tread);
        w.Cells[A].Floors.Add(tread);
        w.Cells[B].Floors.Add(tread);
        Assert.That(w.FloorZ(w.Cells[A], 9, 5, 0.3f), Is.EqualTo(0.3f).Within(1e-4));
        Assert.That(w.FloorZ(w.Cells[A], 11, 5, 0.3f), Is.Null);
        Assert.That(w.FloorZ(w.Cells[B], 11, 5, 0.3f), Is.EqualTo(0.3f).Within(1e-4));
    }

    [Test]
    public void DensifyBreaksUpARamp()
    {
        var w = new IndoorWorld { Landblock = Lb };
        var ramp = new[] { new Vector3(0, 0, 0), new Vector3(10, 0, 3), new Vector3(10, 10, 3), new Vector3(0, 10, 0) };
        w.Cells[A] = new EnvCell { Id = A, Floors = { ramp } };
        w.Derive();
        var pts = IndoorPathfinder.Densify(w, new List<Waypoint> { new(A, new Vector3(1, 5, 0.3f)), new(A, new Vector3(9, 5, 2.7f)) });
        Assert.That(pts.Count, Is.GreaterThanOrEqualTo(7));
        for (var i = 1; i < pts.Count; i++)
        {
            Assert.That(Vector2.Distance(new Vector2(pts[i - 1].P.X, pts[i - 1].P.Y), new Vector2(pts[i].P.X, pts[i].P.Y)),
                Is.LessThanOrEqualTo(IndoorPathfinder.DensifySpacing + 0.01f));
            Assert.That(pts[i].P.Z, Is.EqualTo(pts[i].P.X * 0.3f).Within(0.02f), "on the ramp");
        }

        var flat = IndoorPathfinder.Densify(w, new List<Waypoint> { new(A, new Vector3(1, 2, 0.3f)), new(A, new Vector3(1, 8, 0.3f)) });
        Assert.That(flat, Has.Count.EqualTo(2), "level, no narrow doorway: nothing added");
    }

    /// <summary>Dungeon cells may share space without being connected there, and the client collides a body only with
    /// the cells it reaches through portals (Facility Hub 8A020307's ceiling crosses 8A0201C9's ramp).</summary>
    [Test]
    public void ACellSharingTheSpaceButNotReachableIsNotInTheWay()
    {
        var w = TwoRooms();
        var other = new EnvCell { Id = C, Floors = { Quad(3, 0, 7, 10, -2) }, Walls = { Quad(3, 0, 7, 10, 1) } };
        w.Cells[C] = other;
        w.Derive();
        w.EnsureSolids(new[] { A, B, C });
        Assert.That(w.SolidDist(5, 5, 0, 1, out _, A), Is.EqualTo(1), "C's ceiling is not in A");
        Assert.That(w.SolidDist(5, 5, 0, 1, out _, C), Is.EqualTo(0).Within(0.01f));
        var r = Plan(w, A, new Vector3(1, 5, 0), B, new Vector3(18, 5, 0));
        Assert.That(r.Status, Is.EqualTo(PathStatus.Ok), r.Note);

        Join(w.Cells[A], other, Wall(3, 4, 3, 6, -2, 2));
        w.Derive();
        Assert.That(w.SolidDist(5, 5, 0, 1, out _, A), Is.EqualTo(0).Within(0.01f), "reached through a portal, it is");
    }

    /// <summary>A doorway into a floorless cell has no floor beyond it to compare, but the way out of the air is still
    /// a ledge when every floor there is out of step: the cell route keeps to the stair (Facility Hub 8A020146 over
    /// 8A020112, 6 m down), here one only the last rung of clearance passes.</summary>
    [Test]
    public void TheCellRouteDoesNotFallThroughAnAirCell()
    {
        var w = new IndoorWorld { Landblock = Lb, AgentRadius = 0.5f, StepUpLimit = 0.6f, StepDownLimit = 1.5f };
        const uint Air = 0x01010102, S1 = 0x01010103, S2 = 0x01010104, S3 = 0x01010105, S4 = 0x01010106, S5 = 0x01010107;
        EnvCell Add(uint id, params Vector3[][] floors)
        {
            var c = new EnvCell { Id = id };
            c.Floors.AddRange(floors);
            return w.Cells[id] = c;
        }

        var top = Add(A, Quad(0, 0, 10, 10, 3));
        var bottom = Add(B, Quad(10, 0, 20, 10, 0));
        var air = Add(Air);
        var s1 = Add(S1, Quad(4, 10, 5.2f, 14, 3));
        var s2 = Add(S2, Quad(4, 14, 5.2f, 15.2f, 3));
        var s3 = Add(S3, new[] { new Vector3(5.2f, 14, 3), new Vector3(13, 14, 0), new Vector3(13, 15.2f, 0), new Vector3(5.2f, 15.2f, 3) });
        var s4 = Add(S4, Quad(13, 14, 14.2f, 15.2f, 0));
        var s5 = Add(S5, Quad(13, 10, 14.2f, 14, 0));
        Join(top, air, Wall(10, 4, 10, 6, 3, 6));
        Join(air, bottom, Quad(10, 0, 20, 10, 3));
        Join(top, s1, Wall(4, 10, 5.2f, 10, 3, 6));
        Join(s1, s2, Wall(4, 14, 5.2f, 14, 3, 6));
        Join(s2, s3, Wall(5.2f, 14, 5.2f, 15.2f, 3, 6));
        Join(s3, s4, Wall(13, 14, 13, 15.2f, 0, 3));
        Join(s4, s5, Wall(13, 14, 14.2f, 14, 0, 3));
        Join(s5, bottom, Wall(13, 10, 14.2f, 10, 0, 3));
        w.Derive();

        var down = Plan(w, A, new Vector3(2, 5, 3), B, new Vector3(18, 5, 0));
        Assert.That(down.Status, Is.EqualTo(PathStatus.Ok), down.Note);
        Assert.That(down.Cells, Does.Contain(S3).And.Not.Contain(Air));
        var up = Plan(w, B, new Vector3(18, 5, 0), A, new Vector3(2, 5, 3));
        Assert.That(up.Status, Is.EqualTo(PathStatus.Ok), up.Note);
    }

    /// <summary>One cell with an L-shaped ramp: 4 m wide, east along y 0-4 from z 0 to 3, a 4 x 4 landing, then north
    /// along x 12-16 from z 3 to 6.  Walls all round; the inside corner of the turn is (12, 4).</summary>
    private static IndoorWorld LRamp()
    {
        var w = new IndoorWorld { Landblock = Lb, AgentRadius = 0.5f, StepUpLimit = 0.6f, StepDownLimit = 1.5f };
        var c = new EnvCell { Id = A };
        c.Floors.Add(new[] { new Vector3(0, 0, 0), new Vector3(12, 0, 3), new Vector3(12, 4, 3), new Vector3(0, 4, 0) });
        c.Floors.Add(Quad(12, 0, 16, 4, 3));
        c.Floors.Add(new[] { new Vector3(12, 4, 3), new Vector3(16, 4, 3), new Vector3(16, 16, 6), new Vector3(12, 16, 6) });
        foreach (var wall in new[]
                 {
                     Wall(0, 0, 16, 0, 0, 10), Wall(0, 0, 0, 4, 0, 10), Wall(0, 4, 12, 4, 0, 10), Wall(12, 4, 12, 16, 0, 10),
                     Wall(16, 0, 16, 16, 0, 10), Wall(12, 16, 16, 16, 0, 10),
                 })
            c.Walls.Add(wall);
        w.Cells[A] = c;
        w.Derive();
        return w;
    }

    private static PathResult ClimbL(double climbClearance) =>
        Plan(LRamp(), A, new Vector3(1.5f, 2, 0.4f), A, new Vector3(14, 15, 5.8f), new IndoorOptions { ClimbClearance = climbClearance });

    /// <summary>On a climb the corners keep the configured clearance where the strip allows (a 4 m strip leaves 2 m
    /// in its middle), not the 0.9 m the string pull settles for on flat floor.</summary>
    [Test]
    public void ACornerOnARampKeepsItsClearance()
    {
        var flat = ClimbL(0);
        var climb = ClimbL(1.6);
        Assert.That(flat.Status, Is.EqualTo(PathStatus.Ok), flat.Note);
        Assert.That(climb.Status, Is.EqualTo(PathStatus.Ok), climb.Note);
        Assert.That(double.IsNaN(flat.ClimbClearance), Is.False, "reported even when the corners ignore it");
        Assert.That(flat.ClimbClearance, Is.LessThan(1.1), "the string pull hugs the inside corner");
        Assert.That(climb.ClimbClearance, Is.GreaterThanOrEqualTo(1.3));
        Assert.That(climb.ClimbClearance, Is.GreaterThan(flat.ClimbClearance + 0.3));
        var pts = Local(climb);
        Assert.That(pts.Min(p => Vector2.Distance(p, new Vector2(12, 4))), Is.GreaterThanOrEqualTo(1.3f), "the inside corner");
    }

    /// <summary>One point per corner: no two points of a climb closer than 0.9 m but the walk's own ends.</summary>
    [Test]
    public void ARampHasOnePointPerCorner()
    {
        var pts = Local(ClimbL(1.0));
        for (var i = 2; i < pts.Count - 1; i++)
            Assert.That(Vector2.Distance(pts[i - 1], pts[i]), Is.GreaterThanOrEqualTo(0.9f), $"points {i - 1} and {i}");
        Assert.That(pts.Count, Is.LessThanOrEqualTo(7));
    }

    /// <summary>The rooms of the fixture are flat: the walk is the same with the climb clearance on or off, and reports none.</summary>
    [Test]
    public void AFlatWalkIsUnchangedByTheClimbClearance()
    {
        var w = TwoRooms();
        var on = Plan(w, A, new Vector3(2, 2, 0), B, new Vector3(18, 8, 0), new IndoorOptions { ClimbClearance = 1.5 });
        var off = Plan(w, A, new Vector3(2, 2, 0), B, new Vector3(18, 8, 0), new IndoorOptions { ClimbClearance = 0 });
        Assert.That(Local(on), Is.EqualTo(Local(off)));
        Assert.That(double.IsNaN(on.ClimbClearance), Is.True);
    }

    /// <summary>A goal on the very edge of the floor (a stand point at a stair's top) has no node a clear step reaches: the
    /// walk ends at the nearest node and says how far from the goal.</summary>
    [Test]
    public void AGoalOnTheEdgeOfTheFloorEndsAtTheNearestNode()
    {
        var r = Plan(LRamp(), A, new Vector3(1.5f, 2, 0.4f), A, new Vector3(14, 15.97f, 5.95f));
        Assert.That(r.Status, Is.EqualTo(PathStatus.Ok), r.Note);
        Assert.That(r.EndDistance, Is.InRange(0.3, 1.2));
    }

    /// <summary>The floor of a cell that shares the goal's space without being connected to it is not the way in: the walk
    /// ends on the floor it can reach (Facility Hub 8A020220 in 8A0201BD).</summary>
    [Test]
    public void AFloorSharingTheGoalsSpaceIsNotTheLastStep()
    {
        var w = TwoRooms();
        w.Cells[C] = new EnvCell { Id = C, Floors = { Quad(13, 3, 17, 7, 0.3f) } };
        w.Derive();
        var r = Plan(w, A, new Vector3(2, 5, 0), B, new Vector3(15, 5, 0.3f));
        Assert.That(r.Status, Is.EqualTo(PathStatus.Ok), r.Note);
    }

    /// <summary>A goal on a ledge behind a wall is not "reached" from the room on this side of it, however near.</summary>
    [Test]
    public void AGoalBehindAWallIsNotSnappedThroughIt()
    {
        var w = TwoRooms(false);
        w.EnsureSolids(new[] { A });
        var planner = new WalkPlanner(w, new NavGrid(w, new[] { A }));
        Assert.That(planner.SnapGoal(new Vector3(9.9f, 5, 0)), Is.GreaterThanOrEqualTo(0), "on this side");
        Assert.That(planner.SnapGoal(new Vector3(10.02f, 5, 0)), Is.EqualTo(-1), "beyond the wall");
    }

    private static float SegmentDistance(Vector2 p, Vector2 a, Vector2 b)
    {
        var ab = b - a;
        var t = ab.LengthSquared() < 1e-9f ? 0 : Math.Clamp(Vector2.Dot(p - a, ab) / ab.LengthSquared(), 0, 1);
        return Vector2.Distance(p, a + t * ab);
    }
}
