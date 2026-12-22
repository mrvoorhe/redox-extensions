using System.Diagnostics;
using System.Numerics;

using RynthNav.TownNet;

namespace RedoxExtensions.Nav.Indoor;

/// <summary>A static object or a building shell in a landblock's LandBlockInfo (0xLLLLFFFE), in landblock coordinates.</summary>
internal sealed record LandblockStab(uint Id, Vector3 Origin, Quaternion Rotation);

/// <summary>Reads the objects and the building shells of a LandBlockInfo (formats as in ACE: LandblockInfo.Unpack).
/// Ramps, steps and decks that stand in outdoor cells are among them: the outdoor navmesh has none of their floors
/// in the right place, and they are not in any EnvCell.</summary>
internal static class LandblockInfo
{
    public static List<LandblockStab> Read(byte[]? data)
    {
        var stabs = new List<LandblockStab>();
        if (data == null || data.Length < 12)
            return stabs;
        try
        {
            using var r = new BinaryReader(new MemoryStream(data));
            r.ReadUInt32();
            r.ReadUInt32();
            var objects = r.ReadUInt32();
            for (var i = 0; i < objects && i < 8192; i++)
                stabs.Add(ReadStab(r));
            var buildings = r.ReadUInt32();
            for (var i = 0; i < buildings && i < 8192; i++)
            {
                stabs.Add(ReadStab(r));
                r.ReadUInt32(); // leaves
                var portals = r.ReadUInt32();
                for (var k = 0; k < portals && k < 4096; k++)
                {
                    r.ReadUInt16();
                    r.ReadUInt16();
                    r.ReadUInt16();
                    var visible = r.ReadUInt16();
                    r.BaseStream.Seek(visible * 2L, SeekOrigin.Current);
                    r.BaseStream.Seek((4 - r.BaseStream.Position % 4) % 4, SeekOrigin.Current);
                }
            }
        }
        catch (EndOfStreamException)
        {
        }

        return stabs;
    }

    private static LandblockStab ReadStab(BinaryReader r)
    {
        var id = r.ReadUInt32();
        var origin = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        float w = r.ReadSingle(), x = r.ReadSingle(), y = r.ReadSingle(), z = r.ReadSingle();
        return new LandblockStab(id, origin, new Quaternion(x, y, z, w));
    }
}

/// <summary>A ramp, steps or a deck that stands in outdoor cells and that someone is on (or is going to): the floors of
/// the static objects and building shells around it, as one cell of an <see cref="IndoorWorld"/> with the objects as its
/// solids.  The outdoor mesh carries the walk to its foot; <see cref="Walk"/> climbs it with the indoor engine's grid and
/// clearance rules, so a stair's corners keep off its edges as they do inside a building.</summary>
public sealed class RaisedStructure
{
    private readonly IndoorWorld _world;
    private readonly uint _cell;
    private NavGrid? _grid;
    private WalkPlanner? _planner;

    internal RaisedStructure(IndoorWorld world, uint cell, WorldPoint standing, double lowestFloor)
    {
        _world = world;
        _cell = cell;
        Standing = standing;
        Rise = standing.Z - lowestFloor;
    }

    /// <summary>The point that was asked about, on a floor of the structure.</summary>
    public WorldPoint Standing { get; }

    internal IndoorWorld WorldForTests => _world;

    /// <summary>How far <see cref="Standing"/> is above the structure's lowest floor.</summary>
    public double Rise { get; }

    private (float X, float Y) Local(WorldPoint p) =>
        ((float)(p.X - (_world.Landblock >> 8) * WorldPoint.LandblockMeters), (float)(p.Y - (_world.Landblock & 0xFF) * WorldPoint.LandblockMeters));

    private CellPos Pos(WorldPoint p)
    {
        var (x, y) = Local(p);
        return new CellPos(_cell, x, y, p.Z);
    }

    private WorldPoint World(float x, float y, float z) => WorldPoint.FromCell(_cell, x, y, z);

    /// <summary>Where the structure's lowest floor can be stepped onto, nearest <paramref name="toward"/> first, spaced out:
    /// the places to meet the mesh walk.  They are floor nodes that a walk from <see cref="Standing"/> can reach, within
    /// 0.6 m of the lowest of those.</summary>
    public IReadOnlyList<WorldPoint> Feet(WorldPoint toward, int max = 4)
    {
        lock (_world)
        {
            var (g, planner) = Grid();
            var (sx, sy) = Local(Standing);
            // Where a body fits, not where it keeps its usual distance: the walk itself is planned and checked after.
            bool Fits(int n) => g.Clear[n] >= _world.AgentRadius;
            var start = g.Nearest(0, sx, sy, Fits, 4f, (float)Standing.Z, 1.0f);
            if (start < 0)
                return Array.Empty<WorldPoint>();
            var seen = new bool[g.Count];
            var queue = new Queue<int>();
            seen[start] = true;
            queue.Enqueue(start);
            var reached = new List<int>();
            while (queue.Count > 0)
            {
                var n = queue.Dequeue();
                reached.Add(n);
                for (var k = g.NbrStart[n]; k < g.NbrStart[n + 1]; k++)
                {
                    var m = g.Nbr[k];
                    if (!seen[m] && Fits(m))
                    {
                        seen[m] = true;
                        queue.Enqueue(m);
                    }
                }
            }

            var low = reached.Min(n => g.Z[n]);
            var (tx, ty) = Local(toward);
            var feet = new List<WorldPoint>();
            foreach (var n in reached.Where(n => g.Z[n] <= low + 0.6f).OrderBy(n => (g.X[n] - tx) * (g.X[n] - tx) + (g.Y[n] - ty) * (g.Y[n] - ty)))
            {
                var at = World(g.X[n], g.Y[n], g.Z[n]);
                if (feet.All(f => f.FlatDistanceTo(at) >= 3.0))
                    feet.Add(at);
                if (feet.Count >= max)
                    break;
            }

            return feet;
        }
    }

    /// <summary>The walk over the structure between two points on its floors, planned with the indoor engine (its
    /// <see cref="IndoorOptions.ClimbClearance"/> and all).  Its corners are in outdoor cells.</summary>
    public PathResult Walk(WorldPoint from, WorldPoint to, IndoorOptions options)
    {
        PathResult r;
        lock (_world)
            r = IndoorPathfinder.Plan(_world, Pos(from), Pos(to), options, Stopwatch.StartNew());

        var corners = r.Corners.Select(c => c with { Landcell = c.At.ToOutdoorCell().Landcell }).ToList();
        // The grid can be cut off from a stand point at the very edge of a floor, a body's width from it: near enough.
        var close = r.Status == PathStatus.Partial && corners.Count > 1 && corners[^1].At.FlatDistanceTo(to) <= WalkPlanner.SnapReach + 0.3
                   && Math.Abs(corners[^1].At.Z - to.Z) <= 1.2;
        return new PathResult
        {
            Status = close ? PathStatus.Ok : r.Status, Mode = "structure-grid", Corners = corners, Length2D = r.Length2D, Length3D = r.Length3D,
            StraightDistance = r.StraightDistance, EndDistance = corners.Count > 0 ? corners[^1].At.FlatDistanceTo(to) : 0, MinClearance = r.MinClearance,
            ClimbClearance = r.ClimbClearance, Note = r.Note, ElapsedMs = r.ElapsedMs,
            Cells = corners.Select(c => c.Landcell).Distinct().ToList(),
        };
    }

    internal (NavGrid, WalkPlanner) Grid()
    {
        if (_grid == null)
        {
            _world.EnsureSolids(new[] { _cell });
            try
            {
                _grid = new NavGrid(_world, new[] { _cell }, NavGrid.DefaultCell, IndoorPathfinder.NodeCap);
            }
            catch (GridTooBigException)
            {
                _grid = new NavGrid(_world, new[] { _cell }, 0.5f);
            }

            _planner = new WalkPlanner(_world, _grid);
        }

        return (_grid, _planner!);
    }
}

public sealed partial class IndoorPathfinder
{
    /// <summary>The cell id of the one made-up cell of a structure's world: indoor numbering, a number no building uses.</summary>
    private const uint StructureCell = 0xF000;

    /// <summary>Floors this much above the lowest floor of the structure's surroundings make a point part of one.</summary>
    public const double RaisedMinRise = 1.5;

    /// <summary>How far above or below a floor a point still stands on it: callers give the height of a body, not of the floor.</summary>
    private const float SupportReach = 1.0f;
    private const float StructureReach = 60f;
    private const float StructureMargin = 10f;

    private readonly Dictionary<ushort, List<LandblockStab>> _stabs = new();
    private readonly Dictionary<(ushort, int), IndoorWorld> _structureWorlds = new();
    private ModelReader? _models;

    public RaisedStructure? RaisedStructureAt(CellPos p)
    {
        if (p.IsIndoor || double.IsNaN(p.Z))
            return null;
        lock (_gate)
        {
            if (Dats is not { } dats)
                return null;
            var models = _models ??= new ModelReader(dats.Portal);
            if (!_stabs.TryGetValue(p.Landblock, out var stabs))
                _stabs[p.Landblock] = stabs = LandblockInfo.Read(dats.Read(((uint)p.Landblock << 16) | 0xFFFE));
            float x = (float)p.X, y = (float)p.Y, z = (float)p.Z;

            var support = -1;
            for (var i = 0; i < stabs.Count && support < 0; i++)
            {
                if (Vector2.Distance(new Vector2(stabs[i].Origin.X, stabs[i].Origin.Y), new Vector2(x, y)) > StructureReach)
                    continue;
                foreach (var poly in Floors(models, stabs[i]))
                    if (Geo.InsideXY(poly, x, y, 0.05f) && MathF.Abs(Geo.PlaneZ(poly, x, y) - z) <= SupportReach)
                    {
                        support = i;
                        break;
                    }
            }

            if (support < 0)
                return null;
            var (lo, hi) = Extent(models, stabs[support]);
            var patch = new List<int>();
            for (var i = 0; i < stabs.Count; i++)
            {
                if (i != support && Vector2.Distance(new Vector2(stabs[i].Origin.X, stabs[i].Origin.Y), new Vector2(x, y)) > StructureReach)
                    continue;
                var (a, b) = Extent(models, stabs[i]);
                if (a.X <= hi.X + StructureMargin && b.X >= lo.X - StructureMargin && a.Y <= hi.Y + StructureMargin && b.Y >= lo.Y - StructureMargin)
                    patch.Add(i);
            }

            var floors = patch.SelectMany(i => Floors(models, stabs[i])).ToList();
            var lowest = floors.Min(f => f.Min(v => v.Z));
            if (z - lowest < RaisedMinRise)
                return null;

            if (!_structureWorlds.TryGetValue((p.Landblock, support), out var w))
            {
                w = BuildStructureWorld(dats, models, p.Landblock, patch.Select(i => stabs[i]).ToList(), floors);
                _structureWorlds[(p.Landblock, support)] = w;
                while (_structureWorlds.Count > WorldCacheSize)
                    _structureWorlds.Remove(_structureWorlds.Keys.First());
            }

            return new RaisedStructure(w, ((uint)p.Landblock << 16) | StructureCell, p.ToWorld(), lowest);
        }
    }

    private static IEnumerable<Vector3[]> Floors(ModelReader models, LandblockStab s)
    {
        foreach (var poly in models.Get(s.Id).Polygons)
        {
            var p = poly.Select(v => Vector3.Transform(v, s.Rotation) + s.Origin).ToArray();
            if (IndoorWorld.IsObjectFloor(p))
                yield return p;
        }
    }

    /// <summary>A stab's box in landblock coordinates: its polygons, or its origin when it has none.</summary>
    private static (Vector3 Min, Vector3 Max) Extent(ModelReader models, LandblockStab s)
    {
        var shape = models.Get(s.Id);
        var pts = shape.Polygons.SelectMany(poly => poly.Select(v => Vector3.Transform(v, s.Rotation) + s.Origin)).ToList();
        pts.AddRange(shape.Cylinders.Select(c => Vector3.Transform(c.Origin, s.Rotation) + s.Origin));
        pts.AddRange(shape.Spheres.Select(c => Vector3.Transform(c.Center, s.Rotation) + s.Origin));
        if (pts.Count == 0)
            return (s.Origin, s.Origin);
        return (new Vector3(pts.Min(v => v.X), pts.Min(v => v.Y), pts.Min(v => v.Z)), new Vector3(pts.Max(v => v.X), pts.Max(v => v.Y), pts.Max(v => v.Z)));
    }

    private static IndoorWorld BuildStructureWorld(DatSource dats, ModelReader models, ushort landblock, List<LandblockStab> stabs, List<Vector3[]> floors)
    {
        var w = new IndoorWorld(models) { Landblock = landblock };
        w.ConfigureBody(dats, models);
        var cell = new EnvCell { Id = ((uint)landblock << 16) | StructureCell, GeometryOk = true };
        foreach (var s in stabs)
            cell.Stabs.Add(new Stab { Id = s.Id, Origin = s.Origin, Rotation = s.Rotation });
        foreach (var f in floors)
        {
            cell.Floors.Add(f);
            w.ObjectFloors.Add(f);
        }

        w.OwnFloors[cell.Id] = new List<Vector3[]>();
        w.Cells[cell.Id] = cell;
        w.Derive();
        return w;
    }
}
