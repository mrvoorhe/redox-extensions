using System.Diagnostics;
using System.Numerics;

namespace RedoxExtensions.Nav.Indoor;

/// <summary>Indoor and dungeon paths from the client dats (Plan-IndoorPathing §5.3): a cell-portal A* picks the
/// corridor of cells, a 0.25 m floor grid over that corridor finds the walk with wall clearance, then the walk is
/// string-pulled and checked with the exact trace.</summary>
public sealed partial class IndoorPathfinder : IIndoorPlanner, IDisposable
{
    public const int NodeCap = 1_500_000;
    public const float DensifySpacing = 1.5f;
    private const float NarrowPenalty = 3f;
    /// <summary>How far before a remembered doorway its Door corner is.</summary>
    public const float DoorLead = 1.2f;
    private const float MaxDrop = 6f;
    private const int WorldCacheSize = 4;

    private readonly DatLocation _location;
    private readonly Func<string, string?> _getEnv;
    private readonly object _gate = new();
    private readonly LinkedList<IndoorWorld> _worlds = new();
    private readonly Dictionary<ushort, bool> _dungeonLb = new();
    private DatSource? _dats;
    private DungeonIndex? _index;
    private bool _failed;

    public IndoorPathfinder(DatLocation location, Func<string, string?>? getEnv = null)
    {
        _location = location;
        _getEnv = getEnv ?? Environment.GetEnvironmentVariable;
    }

    /// <summary>Registers a pathfinder when the dats resolve; false (and nothing registered) when they don't.</summary>
    public static bool TryRegister(DatSourceOptions options, Func<string, string?> getEnv)
    {
        DatLocation location;
        try
        {
            location = DatSource.Resolve(options, getEnv);
        }
        catch (NavDataException)
        {
            return false;
        }

        if (!location.Found)
            return false;
        IndoorPlanners.Register(new IndoorPathfinder(location, getEnv));
        return true;
    }

    public string? DatsDir => _location.Dir;

    internal DatSource? Dats
    {
        get
        {
            lock (_gate)
            {
                if (_dats == null && !_failed)
                {
                    try
                    {
                        _dats = DatSource.Open(_location);
                    }
                    catch (NavDataException)
                    {
                        _failed = true;
                    }
                }

                return _dats;
            }
        }
    }

    public DungeonIndex? Index(bool rebuild = false)
    {
        lock (_gate)
        {
            if ((_index == null || rebuild) && Dats is { } dats)
                _index = DungeonIndex.Load(dats, DungeonIndex.CacheDir(_getEnv, dats.Stamp), rebuild);
            return _index;
        }
    }

    internal IndoorWorld? World(ushort landblock)
    {
        lock (_gate)
        {
            for (var n = _worlds.First; n != null; n = n.Next)
            {
                if (n.Value.Landblock != landblock)
                    continue;
                _worlds.Remove(n);
                _worlds.AddFirst(n);
                return n.Value;
            }

            if (Dats is not { } dats)
                return null;
            var w = IndoorWorld.Load(dats, landblock);
            _worlds.AddFirst(w);
            while (_worlds.Count > WorldCacheSize)
                _worlds.RemoveLast();
            return w;
        }
    }

    public bool IsDungeonLandblock(ushort landblock)
    {
        lock (_gate)
        {
            if (_dungeonLb.TryGetValue(landblock, out var known))
                return known;
            var result = false;
            if (Dats is { } dats)
            {
                foreach (var id in dats.Cell.GetLandblockCellIds(landblock))
                {
                    if (DungeonIndex.ReadHeader(dats.Read(id)) is { } h && (h.Flags & 0x01) == 0)
                    {
                        result = true;
                        break;
                    }
                }
            }

            _dungeonLb[landblock] = result;
            return result;
        }
    }

    public bool IsDungeonCell(uint landcell)
    {
        if (!Cells.IsIndoor(landcell) || Dats is not { } dats)
            return false;
        lock (_gate)
            return DungeonIndex.ReadHeader(dats.Read(landcell)) is { } h && (h.Flags & 0x01) == 0;
    }

    /// <summary>An EnvCell's origin in world coordinates, from its header alone (no geometry is loaded).</summary>
    internal WorldPoint? CellOrigin(uint landcell)
    {
        if (!Cells.IsIndoor(landcell) || Dats is not { } dats)
            return null;
        lock (_gate)
            return DungeonIndex.ReadHeader(dats.Read(landcell)) is { } h ? WorldPoint.FromCell(landcell, h.X, h.Y, h.Z) : null;
    }

    public bool CanPlan(CellPos start, CellPos goal) => Dats != null && start.Landblock == goal.Landblock;

    public double? WalkCost(CellPos start, CellPos goal)
    {
        var r = FindPath(start, goal, new IndoorOptions());
        return r.Status == PathStatus.Ok ? r.Length3D : null;
    }

    public CellPos? Locate(WorldPoint p, ushort? landblockHint, out bool ambiguous)
    {
        var hits = LocateAll(p, landblockHint);
        ambiguous = hits.Count > 1;
        return hits.Count > 0 ? hits[0].At : p.ToOutdoorCell();
    }

    public CellPos? StandIn(uint landcell)
    {
        if (!Cells.IsIndoor(landcell) || World(Cells.Landblock(landcell)) is not { } w || !w.Cells.TryGetValue(landcell, out var c) || c.Floors.Count == 0)
            return null;
        lock (w)
        {
            var near = Ring(w, new[] { landcell }, 1);
            w.EnsureSolids(Ring(w, near, 1));
            var g = new NavGrid(w, near, 0.5f);
            var reached = new bool[g.Count];
            var queue = new Queue<int>();
            for (var i = 0; i < g.Count; i++)
            {
                if (g.CellId[i] != landcell && g.Clear[i] >= w.AgentRadius)
                {
                    reached[i] = true;
                    queue.Enqueue(i);
                }
            }

            while (queue.Count > 0)
            {
                var n = queue.Dequeue();
                for (var k = g.NbrStart[n]; k < g.NbrStart[n + 1]; k++)
                {
                    var m = g.Nbr[k];
                    if (reached[m] || g.Clear[m] < w.AgentRadius)
                        continue;
                    reached[m] = true;
                    queue.Enqueue(m);
                }
            }

            var mine = Enumerable.Range(0, g.Count).Where(i => g.CellId[i] == landcell).ToList();
            var walkable = mine.Where(i => reached[i]).ToList();
            var pool = walkable.Count > 0 ? walkable : mine;
            if (pool.Count == 0)
                return null;
            float mx = pool.Average(i => g.X[i]), my = pool.Average(i => g.Y[i]);
            var best = pool
                .OrderByDescending(i => MathF.Round(g.Clear[i] * 4) / 4)
                .ThenBy(i => (g.X[i] - mx) * (g.X[i] - mx) + (g.Y[i] - my) * (g.Y[i] - my))
                .First();
            return new CellPos(landcell, g.X[best], g.Y[best], g.Z[best]);
        }
    }

    public sealed record LocateHit(CellPos At, double Dz, bool Snapped);

    /// <summary>Every dungeon (or building) cell floor at p, best first: the hint, then the smallest |dz|.</summary>
    public IReadOnlyList<LocateHit> LocateAll(WorldPoint p, ushort? landblockHint)
    {
        var candidates = new List<ushort>();
        if (landblockHint is { } hint)
            candidates.Add(hint);
        if (Index() is { } index)
            candidates.AddRange(index.Containing(p).Select(e => e.Landblock).Where(lb => lb != landblockHint));
        if (p.Landblock != 0xFFFF && !candidates.Contains(p.Landblock))
            candidates.Add(p.Landblock);

        var hits = new List<(LocateHit Hit, bool Hint)>();
        foreach (var lb in candidates)
        {
            if (World(lb) is not { } w || w.Cells.Count == 0)
                continue;
            var local = new Vector3((float)(p.X - (lb >> 8) * WorldPoint.LandblockMeters), (float)(p.Y - (lb & 0xFF) * WorldPoint.LandblockMeters),
                p.HasZ ? (float)p.Z : 0f);
            var hit = LocateIn(w, local, p.HasZ);
            if (hit != null)
                hits.Add((hit, lb == landblockHint));
        }

        return hits.OrderByDescending(h => h.Hint).ThenBy(h => h.Hit.Dz).Select(h => h.Hit).ToList();
    }

    private static LocateHit? LocateIn(IndoorWorld w, Vector3 local, bool hasZ)
    {
        float below = hasZ ? 1.0f : float.MaxValue, above = hasZ ? 0.5f : float.MaxValue;
        var cell = w.FindCell(local.X, local.Y, local.Z, below, above);
        if (cell != 0)
        {
            var z = w.FloorZ(w.Cells[cell], local.X, local.Y, local.Z, 0.02f)!.Value;
            return new LocateHit(new CellPos(cell, local.X, local.Y, z), Math.Abs(z - local.Z), false);
        }

        if (!hasZ)
            return null;
        var snap = SnapToFloor(w, 0, local, 1.5f);
        return snap is { } s ? new LocateHit(new CellPos(s.Cell, s.P.X, s.P.Y, s.P.Z), Math.Abs(s.P.Z - local.Z), true) : null;
    }

    /// <summary>The nearest floor point within <paramref name="reach"/> of p, in <paramref name="cell"/> (0 = any), at about p's height.</summary>
    internal static Waypoint? SnapToFloor(IndoorWorld w, uint cell, Vector3 p, float reach)
    {
        for (var r = 0.25f; r <= reach + 1e-3f; r += 0.25f)
        {
            Waypoint? best = null;
            var bestD = float.MaxValue;
            var steps = Math.Max(8, (int)(r * 16));
            for (var k = 0; k < steps; k++)
            {
                var a = k * MathF.Tau / steps;
                float x = p.X + r * MathF.Cos(a), y = p.Y + r * MathF.Sin(a);
                var c = cell != 0 ? (w.Cells.ContainsKey(cell) && w.FloorZ(w.Cells[cell], x, y, p.Z, 0.02f) is { } fz && MathF.Abs(fz - p.Z) <= 1.5f ? cell : 0)
                    : w.FindCell(x, y, p.Z, 1.5f, 1.0f);
                if (c == 0)
                    continue;
                var z = w.FloorZ(w.Cells[c], x, y, p.Z, 0.02f)!.Value;
                var d = MathF.Abs(z - p.Z);
                if (d < bestD)
                {
                    bestD = d;
                    best = new Waypoint(c, new Vector3(x, y, z));
                }
            }

            if (best != null)
                return best;
        }

        return null;
    }

    public DoorwayRef? DoorwayNear(ushort landblock, WorldPoint p, double maxMeters)
    {
        lock (_gate)
            return World(landblock) is { } w ? DoorwayNearIn(w, p, maxMeters) : null;
    }

    internal static DoorwayRef? DoorwayNearIn(IndoorWorld w, WorldPoint p, double maxMeters)
    {
        double bx = (w.Landblock >> 8) * WorldPoint.LandblockMeters, by = (w.Landblock & 0xFF) * WorldPoint.LandblockMeters;
        double lx = p.X - bx, ly = p.Y - by;
        Doorway? best = null;
        var bestD = maxMeters;
        foreach (var d in w.Doorways)
        {
            if (p.HasZ && Math.Abs(d.Center.Z - p.Z) > 2.5)
                continue;
            var dist = Math.Sqrt((d.Center.X - lx) * (d.Center.X - lx) + (d.Center.Y - ly) * (d.Center.Y - ly));
            if (dist <= bestD)
            {
                bestD = dist;
                best = d;
            }
        }

        return best is { } b ? new DoorwayRef(b.Key, b.A, b.B, WorldPoint.FromCell(b.A, b.Center.X, b.Center.Y, b.Center.Z)) : null;
    }

    public IReadOnlyList<(CellPos Inside, WorldPoint Outside)> OutdoorExits(ushort landblock)
    {
        var exits = new List<(CellPos, WorldPoint)>();
        if (World(landblock) is not { } w)
            return exits;
        foreach (var c in w.Cells.Values.Where(c => !w.DungeonCells.Contains(c.Id)))
        {
            foreach (var p in c.Portals)
            {
                if (p.OtherCell != 0xFFFF || p.Polygon.Length < 3)
                    continue;
                var center = new Vector3(p.Polygon.Average(v => v.X), p.Polygon.Average(v => v.Y), p.Polygon.Min(v => v.Z));
                var n3 = RynthNav.TownNet.CellDat.Normal(p.Polygon);
                var n = new Vector2(n3.X, n3.Y);
                if (n.LengthSquared() < 1e-6f)
                    continue;
                n = Vector2.Normalize(n);
                foreach (var sign in new[] { 1f, -1f })
                {
                    float ix = center.X + sign * n.X * 0.5f, iy = center.Y + sign * n.Y * 0.5f;
                    if (w.FloorZ(c, ix, iy, center.Z, 0.05f) is not { } iz)
                        continue;
                    float ox = center.X - sign * n.X * 0.8f, oy = center.Y - sign * n.Y * 0.8f;
                    exits.Add((new CellPos(c.Id, ix, iy, iz),
                        WorldPoint.FromCell(c.Id, ox, oy, center.Z)));
                    break;
                }
            }
        }

        return exits;
    }

    public PathResult FindPath(CellPos start, CellPos goal, IndoorOptions options)
    {
        var clock = Stopwatch.StartNew();
        if (start.Landblock != goal.Landblock)
            return Fail(PathStatus.Indoor, "different areas: use the trip planner", clock);
        if (World(start.Landblock) is not { } w)
            return Fail(PathStatus.NoData, "dats not readable", clock);
        if (w.Cells.Count == 0)
            return Fail(PathStatus.NoData, "no dat geometry (server-only area?)", clock);

        lock (w)
            return Plan(w, start, goal, options, clock);
    }

    internal static PathResult Plan(IndoorWorld w, CellPos startPos, CellPos goalPos, IndoorOptions options, Stopwatch clock)
    {
        var timings = new Dictionary<string, long>();
        var startEnd = ResolveEnd(w, startPos, true);
        if (startEnd == null)
            return Fail(PathStatus.NoMeshAtStart, "start off floor", clock);
        var goalEnd = ResolveEnd(w, goalPos, false);
        if (goalEnd == null)
            return Fail(PathStatus.NoMeshAtGoal, "goal off floor", clock);

        w.Portals.Clear();
        PortalZone? target = null;
        var lbBase = new Vector2((w.Landblock >> 8) * 192f, (w.Landblock & 0xFF) * 192f);
        for (var i = 0; i < options.KeepOuts.Count; i++)
        {
            var k = options.KeepOuts[i];
            if (k.Center.Landblock != w.Landblock)
                continue;
            var zone = new PortalZone
            {
                Guid = k.ObjectId?.ToString("X8") ?? $"keepout{i}", Name = k.Reason, Cell = k.Center.Landcell,
                Pos = new Vector3((float)k.Center.X, (float)k.Center.Y, (float)k.Center.Z), Radius = (float)k.Radius,
            };
            if (options.GoalPortalToEnter is { } id && k.ObjectId == id)
                target = zone;
            w.Portals.Add(zone);
        }

        var t0 = clock.ElapsedMilliseconds;
        var route = CellRoute(w, startEnd.Cell, startEnd.P, goalEnd.Cell, goalEnd.P, options, true, out var reached)
                    ?? CellRoute(w, startEnd.Cell, startEnd.P, goalEnd.Cell, goalEnd.P, options, false, out reached);
        timings["corridorMs"] = clock.ElapsedMilliseconds - t0;
        if (route == null)
            return Fail(PathStatus.NoPath, $"no cell route ({reached} cells reachable)", clock);

        Walk? best = null;
        Walk? partial = null;
        var mode = "indoor-grid";
        var attempts = new List<(int Rings, float[] Extras)>
        {
            (1, new[] { 0.5f, 0.25f, 0f }),
            (2, new[] { 0.5f, 0.25f }),
            (-1, new[] { 0.25f }),
        };
        var gridNodes = 0;
        var tried = new List<string>();
        foreach (var (rings, ladder) in attempts)
        {
            var extras = ladder.Where(e => e <= options.ExtraClear + 1e-3).DefaultIfEmpty((float)options.ExtraClear).ToArray();
            var corridor = rings < 0 ? w.Cells.Keys.Where(c => w.Cells[c].Floors.Count > 0).ToHashSet() : Corridor(w, route, rings, startEnd.P, goalEnd.P);
            t0 = clock.ElapsedMilliseconds;
            w.EnsureSolids(Ring(w, corridor, 1));
            timings["solidsMs"] = timings.GetValueOrDefault("solidsMs") + clock.ElapsedMilliseconds - t0;
            t0 = clock.ElapsedMilliseconds;
            NavGrid grid;
            try
            {
                grid = new NavGrid(w, corridor, NavGrid.DefaultCell, NodeCap);
            }
            catch (GridTooBigException)
            {
                grid = new NavGrid(w, corridor, 0.5f);
                mode = "indoor-grid-0.5";
            }

            timings["gridMs"] = timings.GetValueOrDefault("gridMs") + clock.ElapsedMilliseconds - t0;
            gridNodes = grid.Count;
            tried.Add($"{(rings < 0 ? "all" : $"ring{rings}")} {corridor.Count} cells {grid.Count} nodes{(grid.Cell > NavGrid.DefaultCell ? " (0.5 m)" : "")}:");
            t0 = clock.ElapsedMilliseconds;
            foreach (var extra in extras)
            {
                var planner = new WalkPlanner(w, grid, extra, (float)options.ClimbClearance);
                var entry = planner.Entry(startEnd.Cell, startEnd.P, target);
                var exit = planner.Exit(goalEnd.Cell, goalEnd.P, target, null);
                var finishAt = goalEnd;
                if (exit < 0 && entry >= 0 && planner.SnapGoal(goalEnd.P) is var snap and >= 0)
                {
                    // A goal on the very edge of a floor (a stand point at a stair's top) has no node a clear step reaches:
                    // the nearest node within a metre is where the walk ends, and its distance is the plan's endDistance.
                    exit = snap;
                    finishAt = new Waypoint(grid.CellId[snap], grid.Pos(snap));
                }

                if (entry < 0 || exit < 0)
                {
                    tried[^1] += $" {extra:0.##} {(entry < 0 ? "no start node" : "no goal node")};";
                    continue;
                }

                var ta = clock.ElapsedMilliseconds;
                var (cost, prev) = grid.Search(entry, planner.Passable, exit, out var closest);
                timings["astarMs"] = timings.GetValueOrDefault("astarMs") + clock.ElapsedMilliseconds - ta;
                // The nearest node can belong to a cell that only shares the goal's space (Facility Hub 8A020220 in
                // 8A0201BD): the search has then visited all it can reach, so take the last node from those.
                if (cost[exit] == float.MaxValue && planner.Exit(goalEnd.Cell, goalEnd.P, target, cost) is var near and >= 0)
                {
                    exit = near;
                    finishAt = goalEnd;
                }

                if (cost[exit] < float.MaxValue)
                {
                    var tf = clock.ElapsedMilliseconds;
                    var nodes = grid.PathTo(exit, prev);
                    var walk = planner.Finish(startEnd, nodes, finishAt, target);
                    if (walk.Error == null && planner.ClimbClear > 0 && grid.Climbs(nodes))
                        walk = KeepToTheMiddle(grid, planner, entry, exit, nodes, walk, startEnd, finishAt, target);
                    timings["finishMs"] = timings.GetValueOrDefault("finishMs") + clock.ElapsedMilliseconds - tf;
                    if (walk.Error == null)
                    {
                        best = walk;
                        break;
                    }

                    tried[^1] += $" {extra:0.##} check failed ({walk.Error});";
                }
                else
                {
                    tried[^1] += $" {extra:0.##} cut off;";
                    if (partial == null && closest != entry)
                        partial = planner.Finish(startEnd, grid.PathTo(closest, prev), null, target);
                }
            }

            timings["searchMs"] = timings.GetValueOrDefault("searchMs") + clock.ElapsedMilliseconds - t0;
            if (best != null)
                break;
        }

        var result = best ?? partial;
        if (result == null || result.Points.Count < 2)
            return Fail(PathStatus.NoPath, $"no clear way on the floor [{string.Join(" ", tried)}]", clock, timings, gridNodes);

        var points = options.DensifyForVt ? Densify(w, result.Points) : result.Points;
        return ToResult(w, points, result, best != null ? PathStatus.Ok : PathStatus.Partial,
            best != null ? (best.PullError != null ? $"string pull refused ({best.PullError})" : "") : $"no clear way on the floor [{string.Join(" ", tried)}]", mode, options, startEnd, goalEnd, clock, timings, gridNodes);
    }

    /// <summary>The walk over a stair or ramp, kept off the walls and drop edges: the search again with a higher cost for
    /// the climb zone's nodes short of the planner's climb clearance, then both grid paths string-pulled with that
    /// clearance (<see cref="WalkPlanner.Finish"/> with climb).  The one that keeps the most clearance on the climb wins;
    /// <paramref name="walk"/>, today's walk, stays when neither passes the check or keeps more.</summary>
    private static Walk KeepToTheMiddle(NavGrid grid, WalkPlanner planner, int entry, int exit, List<int> nodes, Walk walk,
        Waypoint start, Waypoint goal, PortalZone? target)
    {
        var best = walk;
        grid.ClimbTarget = planner.ClimbClear;
        try
        {
            var (cost, prev) = grid.Search(entry, planner.Passable, exit, out _);
            var tries = new List<List<int>>();
            if (cost[exit] < float.MaxValue)
                tries.Add(grid.PathTo(exit, prev));
            tries.Add(nodes);
            foreach (var path in tries)
            {
                var candidate = planner.Finish(start, path, goal, target, climb: true);
                var enough = MathF.Min(best.ClimbClear, planner.ClimbClear) - 0.05f;
                if (candidate.Error == null && candidate.ClimbClear >= enough
                    && (candidate.ClimbClear > best.ClimbClear + 1e-3f || candidate.Points.Count < best.Points.Count))
                    best = candidate;
            }
        }
        finally
        {
            grid.ClimbTarget = 0;
        }

        return best;
    }

    private static Waypoint? ResolveEnd(IndoorWorld w, CellPos p, bool isStart)
    {
        var at = new Vector3((float)p.X, (float)p.Y, double.IsNaN(p.Z) ? 0f : (float)p.Z);
        var cell = p.IsIndoor && w.Cells.ContainsKey(p.Landcell) ? p.Landcell : 0;
        if (cell != 0 && w.FloorZ(w.Cells[cell], at.X, at.Y, at.Z, 0.05f) is { } z && MathF.Abs(z - at.Z) <= 1.5f)
            return new Waypoint(cell, at with { Z = z });
        if (cell == 0)
        {
            var found = w.FindCell(at.X, at.Y, at.Z, double.IsNaN(p.Z) ? float.MaxValue : 1.0f, double.IsNaN(p.Z) ? float.MaxValue : 0.5f);
            if (found != 0)
                return new Waypoint(found, at with { Z = w.FloorZ(w.Cells[found], at.X, at.Y, at.Z, 0.02f)!.Value });
        }

        return SnapToFloor(w, cell, at, 1.5f);
    }

    /// <summary>The coarse corridor: A* over cells, through doorways that are wide enough, not blocked and not a
    /// ledge (unless drops are allowed, then downhill only).  With <paramref name="mindAir"/>, the floor heights of the
    /// last cell stood in are kept while crossing floorless ones, so the way out of them is no ledge either.  State:
    /// (cell, the doorway it was entered by).</summary>
    private static List<uint>? CellRoute(IndoorWorld w, uint from, Vector3 a, uint to, Vector3 b, IndoorOptions options, bool mindAir, out int reached)
    {
        reached = 0;
        if (from == to)
            return new List<uint> { from };
        var minWidth = 2 * w.AgentRadius + 0.1f;
        var cost = new Dictionary<(uint, int), float>();
        var prev = new Dictionary<(uint, int), (uint, int)>();
        var pq = new PriorityQueue<(uint Cell, int Door), float>();
        var seenCells = new HashSet<uint>();
        var feet = new Dictionary<(uint, int), (float Low, float High)>(); // in a floorless cell: the floors last stood on
        cost[(from, -1)] = 0;
        pq.Enqueue((from, -1), Vector3.Distance(a, b));
        (uint, int)? done = null;
        while (pq.TryDequeue(out var s, out var f))
        {
            var g = cost[s];
            var here = s.Door < 0 ? a : w.Doorways[s.Door].Center;
            if (f - Vector3.Distance(here, b) > g + 1e-3f)
                continue;
            seenCells.Add(s.Cell);
            if (s.Cell == to)
            {
                done = s;
                break;
            }

            if (!w.DoorwaysOf.TryGetValue(s.Cell, out var doors))
                continue;
            foreach (var d in doors)
            {
                var next = d.Other(s.Cell);
                if (d.Index == s.Door)
                    continue;
                if (d.Width < minWidth || options.BlockedDoorways.Contains(d.Key))
                    continue;
                if (d.FloorOf(s.Cell) is { } z0 && d.FloorOf(next) is { } z1 && !w.CanStep(z0, z1))
                {
                    if (!options.AllowDrops || z1 > z0 || z0 - z1 > MaxDrop)
                        continue;
                }

                // The floors of the cell being left, or, in the air, of the last one stood in.
                (float Low, float High)? stood = w.Bounds.TryGetValue(s.Cell, out var left) ? (left.ZMin, left.ZMax)
                    : feet.TryGetValue(s, out var kept) ? kept : null;
                // Out of the air onto a cell whose every floor is more than a step below (or above) all of those.
                if (w.Cells[s.Cell].Floors.Count == 0 && stood is { } air && w.Bounds.TryGetValue(next, out var land)
                    && (air.Low - land.ZMax > w.StepDownLimit || land.ZMin - air.High > w.StepUpLimit))
                {
                    if (!options.AllowDrops || land.ZMax > air.High || air.Low - land.ZMax > MaxDrop)
                        continue;
                }

                var step = Vector3.Distance(here, d.Center) + (d.Width < 1.5f ? NarrowPenalty : 0);
                var ns = (next, d.Index);
                var nc = g + step;
                if (cost.TryGetValue(ns, out var old) && old <= nc)
                    continue;
                cost[ns] = nc;
                prev[ns] = s;
                if (mindAir && w.Cells[next].Floors.Count == 0 && stood is { } last)
                    feet[ns] = last;
                else
                    feet.Remove(ns);
                pq.Enqueue(ns, nc + Vector3.Distance(d.Center, b));
            }
        }

        reached = seenCells.Count;
        if (done == null)
            return null;
        var cells = new List<uint>();
        for (var s = done.Value; ; s = prev[s])
        {
            cells.Add(s.Item1);
            if (!prev.ContainsKey(s))
                break;
        }

        cells.Reverse();
        return cells;
    }

    private static HashSet<uint> Ring(IndoorWorld w, IEnumerable<uint> cells, int rings)
    {
        var set = cells.ToHashSet();
        for (var r = 0; r < rings; r++)
        {
            foreach (var c in set.ToList())
                if (w.DoorwaysOf.TryGetValue(c, out var doors))
                    foreach (var d in doors)
                        set.Add(d.Other(c));
        }

        return set;
    }

    private static HashSet<uint> Corridor(IndoorWorld w, List<uint> route, int rings, Vector3 a, Vector3 b)
    {
        var set = Ring(w, route, rings);
        var levels = route.Where(w.Bounds.ContainsKey).Select(c => w.Bounds[c]).ToList();
        float minX = MathF.Min(a.X, b.X) - 3, maxX = MathF.Max(a.X, b.X) + 3, minY = MathF.Min(a.Y, b.Y) - 3, maxY = MathF.Max(a.Y, b.Y) + 3;
        foreach (var (id, bb) in w.Bounds)
        {
            if (bb.Max.X < minX || bb.Min.X > maxX || bb.Max.Y < minY || bb.Min.Y > maxY)
                continue;
            if (levels.Any(l => bb.ZMin <= l.ZMax + 2 && bb.ZMax >= l.ZMin - 2))
                set.Add(id);
        }

        set.RemoveWhere(c => !w.Cells.TryGetValue(c, out var cell) || cell.Floors.Count == 0);
        return set;
    }

    /// <summary>VT checks horizontal distance only: points every 1.5 m through doorways narrower than 2.5 m (1 m either
    /// side) and on legs that climb or drop more than 0.5 m (Plan §4.3).</summary>
    internal static List<Waypoint> Densify(IndoorWorld w, List<Waypoint> points)
    {
        var output = new List<Waypoint> { points[0] };
        for (var i = 1; i < points.Count; i++)
        {
            var a = points[i - 1];
            var b = points[i];
            var len = Vector2.Distance(new Vector2(a.P.X, a.P.Y), new Vector2(b.P.X, b.P.Y));
            var spans = new List<(float T0, float T1)>();
            if (MathF.Abs(b.P.Z - a.P.Z) > 0.5f)
                spans.Add((0, 1));
            var trace = w.Trace(a.P, b.P, a.Cell, out _);
            if (trace != null && len > 0.01f)
            {
                for (var k = 1; k < trace.Count; k++)
                {
                    if (w.DoorwayBetween(trace[k - 1], trace[k]) is not { Width: < 2.5f } d)
                        continue;
                    var ab = new Vector2(b.P.X - a.P.X, b.P.Y - a.P.Y);
                    var t = Math.Clamp(Vector2.Dot(new Vector2(d.Center.X - a.P.X, d.Center.Y - a.P.Y), ab) / (len * len), 0, 1);
                    spans.Add((MathF.Max(0, t - 1f / len), MathF.Min(1, t + 1f / len)));
                }
            }

            var ts = new SortedSet<float>();
            foreach (var (t0, t1) in spans)
            {
                var n = Math.Max(1, (int)MathF.Ceiling((t1 - t0) * len / DensifySpacing));
                for (var k = 0; k <= n; k++)
                    ts.Add(t0 + (t1 - t0) * k / n);
            }

            foreach (var t in ts)
            {
                if (t <= 1e-3f || t >= 1 - 1e-3f)
                    continue;
                var p = Vector3.Lerp(a.P, b.P, t);
                var cells = w.Trace(a.P, p, a.Cell, out _);
                var cell = cells?[^1] ?? a.Cell;
                var z = w.FloorZ(w.Cells[cell], p.X, p.Y, p.Z, 0.05f) ?? p.Z;
                output.Add(new Waypoint(cell, new Vector3(MathF.Round(p.X, 2), MathF.Round(p.Y, 2), MathF.Round(z, 2))));
            }

            output.Add(b);
        }

        return output;
    }

    private static PathResult ToResult(IndoorWorld w, List<Waypoint> points, Walk walk, PathStatus status, string note, string mode,
        IndoorOptions options, Waypoint start, Waypoint goal, Stopwatch clock, Dictionary<string, long> timings, int gridNodes)
    {
        WorldPoint World(Waypoint p) => WorldPoint.FromCell(p.Cell, p.P.X, p.P.Y, p.P.Z);
        var corners = new List<PathCorner>();
        var cells = new List<uint>();
        for (var i = 0; i < points.Count; i++)
        {
            if (i > 0)
            {
                var trace = w.Trace(points[i - 1].P, points[i].P, points[i - 1].Cell, out _);
                foreach (var c in trace ?? new List<uint> { points[i].Cell })
                    if (cells.Count == 0 || cells[^1] != c)
                        cells.Add(c);
                if (trace != null && options.RememberedDoors.Count > 0)
                    AnnotateDoors(w, points[i - 1], points[i], trace, options.RememberedDoors, corners);
            }

            var kind = i == 0 ? CornerKind.Start
                : i < points.Count - 1 ? CornerKind.Turn
                : status != PathStatus.Ok ? CornerKind.Turn
                : options.GoalPortalToEnter != null ? CornerKind.Portal : CornerKind.Goal;
            corners.Add(new PathCorner(World(points[i]), i == 0 ? LegKind.Start : LegKind.Mesh, kind, points[i].Cell));
        }

        double len2 = 0, len3 = 0;
        for (var i = 1; i < corners.Count; i++)
        {
            len2 += corners[i - 1].At.FlatDistanceTo(corners[i].At);
            len3 += corners[i - 1].At.DistanceTo(corners[i].At);
        }

        var timingNote = string.Join(", ", timings.Select(t => $"{t.Key} {t.Value}")) + $", gridNodes {gridNodes}";
        return new PathResult
        {
            Status = status,
            Mode = mode,
            Corners = corners,
            Length2D = len2,
            Length3D = len3,
            StraightDistance = World(start).FlatDistanceTo(World(goal)),
            EndDistance = corners[^1].At.FlatDistanceTo(World(goal)),
            MinClearance = walk.MinClear == float.MaxValue ? double.NaN : walk.MinClear,
            ClimbClearance = walk.ClimbClear == float.MaxValue ? double.NaN : walk.ClimbClear,
            Cells = cells,
            Note = string.IsNullOrEmpty(note) ? timingNote : $"{note}; {timingNote}",
            ElapsedMs = clock.ElapsedMilliseconds,
        };
    }

    /// <summary>Annotate (Plan-IndoorPathing 5.3 step 8): for each remembered doorway the segment a-b crosses, a
    /// <see cref="CornerKind.Door"/> corner on the segment <see cref="DoorLead"/> before the crossing, clamped to the
    /// segment's start (there the start corner is made the Door corner, unless it is the walk's start).  The corners
    /// are on the walk, so its length is unchanged.  Appended to <paramref name="corners"/> before b's corner.</summary>
    private static void AnnotateDoors(IndoorWorld w, Waypoint a, Waypoint b, List<uint> trace, IReadOnlyDictionary<ulong, string> remembered,
        List<PathCorner> corners)
    {
        var ab = new Vector2(b.P.X - a.P.X, b.P.Y - a.P.Y);
        var len = ab.Length();
        if (len < 0.01f)
            return;
        for (var k = 1; k < trace.Count; k++)
        {
            if (w.DoorwayBetween(trace[k - 1], trace[k]) is not { } d || !remembered.TryGetValue(d.Key, out var name))
                continue;
            var t = d.Normal != Vector2.Zero && MathF.Abs(Vector2.Dot(ab, d.Normal)) > 1e-4f
                ? Vector2.Dot(new Vector2(d.Center.X - a.P.X, d.Center.Y - a.P.Y), d.Normal) / Vector2.Dot(ab, d.Normal)
                : Vector2.Dot(new Vector2(d.Center.X - a.P.X, d.Center.Y - a.P.Y), ab) / (len * len);
            t = Math.Clamp(t, 0f, 1f);
            var td = t - DoorLead / len;
            WorldPoint World(Waypoint p) => WorldPoint.FromCell(p.Cell, p.P.X, p.P.Y, p.P.Z);
            if (td <= 1e-3f)
            {
                if (corners.Count > 1 && corners[^1].Kind == CornerKind.Turn)
                    corners[^1] = corners[^1] with { Kind = CornerKind.Door, Note = name };
                continue;
            }

            var pt = Vector3.Lerp(a.P, b.P, td);
            var cell = w.Trace(a.P, pt, a.Cell, out _)?[^1] ?? a.Cell;
            var z = w.FloorZ(w.Cells[cell], pt.X, pt.Y, pt.Z, 0.05f) ?? pt.Z;
            corners.Add(new PathCorner(World(new Waypoint(cell, new Vector3(pt.X, pt.Y, z))), LegKind.Mesh, CornerKind.Door, cell, name));
        }
    }

    private static PathResult Fail(PathStatus status, string note, Stopwatch clock, Dictionary<string, long>? timings = null, int gridNodes = 0) =>
        new()
        {
            Status = status,
            Mode = "indoor-grid",
            Note = timings == null ? note : $"{note}; {string.Join(", ", timings.Select(t => $"{t.Key} {t.Value}"))}, gridNodes {gridNodes}",
            ElapsedMs = clock.ElapsedMilliseconds,
        };

    public void Dispose()
    {
        lock (_gate)
        {
            _dats?.Dispose();
            _dats = null;
            _worlds.Clear();
        }
    }
}
