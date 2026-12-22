#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

using NUnit.Framework;

using RedoxExtensions.Nav;
using RedoxExtensions.Nav.Indoor;

using RynthNav.TownNet;

namespace RedoxExtensions.Tests.Nav.Indoor;

/// <summary>Ramps, steps and decks that stand in outdoor cells, on made-up floors: the LandBlockInfo reader, the walk over
/// a structure with the indoor engine, and the join with the mesh walk at its foot.</summary>
[TestFixture]
[Category("Nav")]
public class RaisedStructureTests
{
    private const ushort Lb = 0x0101;
    private const uint Cell = 0x0101F000;
    private const double Base = 192.0; // landblock 0x0101: world = 192 + local on both axes

    private static Vector3[] Wall(float x0, float y0, float x1, float y1) =>
        new[] { new Vector3(x0, y0, 0), new Vector3(x1, y1, 0), new Vector3(x1, y1, 10), new Vector3(x0, y0, 10) };

    /// <summary>The L-shaped ramp of IndoorSelfTests, as a structure's one cell: 4 m wide, east along y 0-4 from z 0 to 3,
    /// a landing, then north along x 12-16 up to z 6.</summary>
    private static RaisedStructure Structure()
    {
        var w = new IndoorWorld { Landblock = Lb, AgentRadius = 0.5f, StepUpLimit = 0.6f, StepDownLimit = 1.5f };
        var c = new EnvCell { Id = Cell, GeometryOk = true };
        foreach (var floor in new[]
                 {
                     new[] { new Vector3(0, 0, 0), new Vector3(12, 0, 3), new Vector3(12, 4, 3), new Vector3(0, 4, 0) },
                     new[] { new Vector3(12, 0, 3), new Vector3(16, 0, 3), new Vector3(16, 4, 3), new Vector3(12, 4, 3) },
                     new[] { new Vector3(12, 4, 3), new Vector3(16, 4, 3), new Vector3(16, 16, 6), new Vector3(12, 16, 6) },
                 })
        {
            c.Floors.Add(floor);
            w.ObjectFloors.Add(floor);
        }

        foreach (var wall in new[] { Wall(0, 0, 16, 0), Wall(0, 0, 0, 4), Wall(0, 4, 12, 4), Wall(12, 4, 12, 16), Wall(16, 0, 16, 16), Wall(12, 16, 16, 16) })
            c.Walls.Add(wall);
        w.OwnFloors[Cell] = new List<Vector3[]>();
        w.Cells[Cell] = c;
        w.Derive();
        return new RaisedStructure(w, Cell, new WorldPoint(Base + 14, Base + 15, 5.8), 0);
    }

    private static WorldPoint At(double x, double y, double z) => new(Base + x, Base + y, z);

    [Test]
    public void TheLandBlockInfoGivesItsObjectsAndBuildings()
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true))
        {
            void Stab(uint id, float x, float y, float z)
            {
                w.Write(id);
                foreach (var v in new[] { x, y, z, 1f, 0f, 0f, 0f })
                    w.Write(v);
            }

            w.Write(0xA21EFFFEu);
            w.Write(5u); // cells
            w.Write(2u);
            Stab(0x02000300, 160.8f, 84f, 0f);
            Stab(0x01000EB4, 152.9f, 81.4f, 1.6f);
            w.Write(2u); // buildings
            Stab(0x01000D67, 156f, 84f, 0f);
            w.Write(7u); // leaves
            w.Write(1u); // portals
            w.Write((ushort)0);
            w.Write((ushort)0x0119);
            w.Write((ushort)0);
            w.Write((ushort)3); // three visible cells, then padding to 4 bytes
            w.Write(new byte[] { 1, 0, 2, 0, 3, 0 });
            w.Write((ushort)0);
            Stab(0x01002A1B, 179f, 65.7f, 0f);
            w.Write(0u);
            w.Write(0u);
        }

        var stabs = LandblockInfo.Read(ms.ToArray());
        Assert.That(stabs.Select(s => s.Id), Is.EqualTo(new[] { 0x02000300u, 0x01000EB4u, 0x01000D67u, 0x01002A1Bu }));
        Assert.That(stabs[3].Origin, Is.EqualTo(new Vector3(179f, 65.7f, 0f)));
        Assert.That(LandblockInfo.Read(new byte[] { 1, 2, 3 }), Is.Empty);
        Assert.That(LandblockInfo.Read(ms.ToArray().Take(40).ToArray()), Has.Count.LessThanOrEqualTo(1), "a cut file gives what was read");
    }

    [Test]
    public void TheFootIsWhereTheLowestFloorCanBeSteppedOn()
    {
        var feet = Structure().Feet(At(-10, 2, 0));
        Assert.That(feet, Is.Not.Empty);
        Assert.That(feet[0].Z, Is.EqualTo(0).Within(0.6));
        Assert.That(feet[0].X - Base, Is.LessThan(4), "the end of the ramp that is nearest the mesh walk");
        for (var i = 1; i < feet.Count; i++)
            Assert.That(feet.Take(i).All(f => f.FlatDistanceTo(feet[i]) >= 3.0), Is.True, "spaced out");
    }

    [Test]
    public void TheClimbKeepsOffTheInsideCornerAndIsInOutdoorCells()
    {
        var s = Structure();
        var walk = s.Walk(s.Feet(At(-10, 2, 0))[0], s.Standing, new IndoorOptions { ClimbClearance = 1.6 });
        Assert.That(walk.Status, Is.EqualTo(PathStatus.Ok), walk.Note);
        Assert.That(walk.Mode, Is.EqualTo("structure-grid"));
        Assert.That(walk.ClimbClearance, Is.GreaterThanOrEqualTo(1.0));
        Assert.That(walk.Corners.All(c => !Cells.IsIndoor(c.Landcell)), Is.True);
        Assert.That(walk.Corners.Min(c => c.At.FlatDistanceTo(At(12, 4, 0))), Is.GreaterThanOrEqualTo(1.3));
        Assert.That(walk.EndDistance, Is.LessThan(0.5));
    }

    private sealed class Mesh : IPathPlanner
    {
        public List<(WorldPoint From, WorldPoint To)> Plans { get; } = new();

        public PathResult FindPath(WorldPoint from, WorldPoint to, PathOptions options)
        {
            this.Plans.Add((from, to));
            var corners = new List<PathCorner>
            {
                new(from, LegKind.Start, CornerKind.Start), new(to, LegKind.Mesh, CornerKind.Goal),
            };
            return new PathResult { Status = PathStatus.Ok, Mode = "direct", Corners = corners, Length2D = from.FlatDistanceTo(to), Length3D = from.DistanceTo(to) };
        }

        public RayResult Raycast(WorldPoint from, WorldPoint to) => throw new NotSupportedException();

        public bool WalkableStraight(WorldPoint from, WorldPoint to, IReadOnlyList<AvoidCircle>? circles = null) => throw new NotSupportedException();

        public bool TrySnap(WorldPoint p, double reach, out WorldPoint ground) => throw new NotSupportedException();

        public IReadOnlyList<double> FloorsAt(double x, double y) => throw new NotSupportedException();

        public double WallDistance(WorldPoint ground, double max) => throw new NotSupportedException();

        public int TilesRead => 0;
    }

    /// <summary>Knows one structure, the one under the point 14, 15 of the landblock.</summary>
    private sealed class Indoor : IIndoorPlanner
    {
        private readonly RaisedStructure _structure = Structure();

        public int Asked { get; private set; }

        public RaisedStructure? RaisedStructureAt(CellPos p)
        {
            this.Asked++;
            return p.ToWorld().FlatDistanceTo(_structure.Standing) < 3 ? _structure : null;
        }

        public bool IsDungeonLandblock(ushort landblock) => false;

        public bool IsDungeonCell(uint landcell) => false;

        public bool CanPlan(CellPos start, CellPos goal) => false;

        public PathResult FindPath(CellPos start, CellPos goal, IndoorOptions options) => throw new NotSupportedException();

        public double? WalkCost(CellPos start, CellPos goal) => null;

        public CellPos? Locate(WorldPoint p, ushort? landblockHint, out bool ambiguous)
        {
            ambiguous = false;
            return null;
        }

        public CellPos? StandIn(uint landcell) => null;

        public IReadOnlyList<(CellPos Inside, WorldPoint Outside)> OutdoorExits(ushort landblock) => Array.Empty<(CellPos, WorldPoint)>();

        public DoorwayRef? DoorwayNear(ushort landblock, WorldPoint p, double maxMeters) => null;
    }

    [Test]
    public void AGoalOnTheStructureIsReachedByTheMeshToItsFootThenTheClimb()
    {
        var mesh = new Mesh();
        var from = At(-30, 2, 0);
        var r = NavRouter.OutdoorLeg(mesh, new Indoor(), from, At(14, 15, 5.8), true, true, new PathOptions(), new IndoorOptions());
        Assert.That(r.Status, Is.EqualTo(PathStatus.Ok), r.Note);
        Assert.That(r.Mode, Is.EqualTo("direct+structure-grid"));
        Assert.That(mesh.Plans, Has.Count.GreaterThanOrEqualTo(1));
        Assert.That(r.Corners[0].At, Is.EqualTo(from));
        Assert.That(r.Corners[^1].At.Z, Is.EqualTo(5.8).Within(0.5));
        Assert.That(r.Corners.Count(c => c.At.FlatDistanceTo(mesh.Plans[0].To) < 0.9), Is.EqualTo(1), "one point at the foot");
        Assert.That(r.Corners.Select(c => c.At.Z).Max(), Is.GreaterThan(5));
        Assert.That(double.IsNaN(r.ClimbClearance), Is.False);
    }

    [Test]
    public void AStartOnTheStructureWalksDownItThenTheMesh()
    {
        var mesh = new Mesh();
        var to = At(-30, 2, 0);
        var r = NavRouter.OutdoorLeg(mesh, new Indoor(), At(14, 15, 5.8), to, true, true, new PathOptions(), new IndoorOptions());
        Assert.That(r.Status, Is.EqualTo(PathStatus.Ok), r.Note);
        Assert.That(r.Mode, Is.EqualTo("structure-grid+direct"));
        Assert.That(r.Corners[^1].At, Is.EqualTo(to));
    }

    [Test]
    public void APointOnTheGroundKeepsTheMeshWalkAsIs()
    {
        var mesh = new Mesh();
        var r = NavRouter.OutdoorLeg(mesh, new Indoor(), At(-30, 2, 0), At(-20, 2, 0), true, true, new PathOptions(), new IndoorOptions());
        Assert.That(r.Mode, Is.EqualTo("direct"));
        Assert.That(r.Corners, Has.Count.EqualTo(2));
        Assert.That(mesh.Plans, Has.Count.EqualTo(1));
    }

    [Test]
    public void TheMeshPlansItAllWhenStructuresAreOffOrThereIsNoHeight()
    {
        var indoor = new Indoor();
        var off = NavRouter.OutdoorLeg(new Mesh(), indoor, At(-30, 2, 0), At(14, 15, 5.8), true, true, new PathOptions(), new IndoorOptions { RaisedStructures = false });
        Assert.That(off.Mode, Is.EqualTo("direct"));
        var flat = NavRouter.OutdoorLeg(new Mesh(), indoor, At(-30, 2, 0), new WorldPoint(Base + 14, Base + 15), true, true, new PathOptions(), new IndoorOptions());
        Assert.That(flat.Mode, Is.EqualTo("direct"));
        Assert.That(indoor.Asked, Is.EqualTo(0), "no height, nothing to ask about");
    }
}
