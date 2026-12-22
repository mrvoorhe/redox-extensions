// Ported from RynthSuite Tools/RynthNav.TownNet/NavGrid.cs (MIT, see ThirdParty/RynthNav/LICENSE-RynthSuite.txt):
// structure-of-arrays nodes, a chosen grid size, a node cap, and A* next to Dijkstra.
using System.Numerics;
using RynthNav.TownNet;

namespace RedoxExtensions.Nav.Indoor;

internal sealed class GridTooBigException : Exception
{
    public GridTooBigException(int cap) : base($"more than {cap} grid nodes") { }
}

/// <summary>One node per (cell, grid square) whose centre is on that cell's floor.  Nodes of one cell connect to
/// their neighbours; nodes of two cells connect only where the step passes through a doorway between them.  Every
/// node knows its clearance: the distance to the nearest wall, solid object or floor edge.</summary>
internal sealed class NavGrid
{
    public const float DefaultCell = 0.25f;
    /// <summary>Clearance is measured up to here: the centre bias of <see cref="StepCost"/> stops at it, and no walker
    /// needs more to pass.</summary>
    public const float ClearMax = 1.5f;

    public readonly float Cell;
    public int Count { get; private set; }
    public float[] X = Array.Empty<float>(), Y = Array.Empty<float>(), Z = Array.Empty<float>();
    public float[] Clear = Array.Empty<float>(), PortalClear = Array.Empty<float>();
    public uint[] CellId = Array.Empty<uint>();
    public int[] NbrStart = Array.Empty<int>(), Nbr = Array.Empty<int>();

    private int[] _ix = Array.Empty<int>(), _iy = Array.Empty<int>();
    private int[] _nextAt = Array.Empty<int>();
    private readonly Dictionary<long, int> _headAt = new();
    private readonly IndoorWorld _w;

    private static readonly (int dx, int dy)[] Dirs = { (1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (1, -1), (-1, 1), (-1, -1) };

    public NavGrid(IndoorWorld world, IEnumerable<uint> cells, float cell = DefaultCell, int maxNodes = int.MaxValue)
    {
        _w = world;
        Cell = cell;
        var b = new Builder();
        foreach (var id in cells)
            if (world.Cells.TryGetValue(id, out var c))
                AddCell(c, b, maxNodes);
        Freeze(b);
        Link();
        Clearance();
    }

    private static long Key(int ix, int iy) => ((long)ix << 32) | (uint)iy;

    public int Idx(float v) => (int)MathF.Floor(v / Cell);

    public Vector3 Pos(int i) => new(X[i], Y[i], Z[i]);

    private sealed class Builder
    {
        public readonly List<float> X = new(), Y = new(), Z = new();
        public readonly List<uint> Cell = new();
        public readonly List<int> Ix = new(), Iy = new();
    }

    private void AddCell(EnvCell c, Builder b, int maxNodes)
    {
        // Per grid square, the levels sampled so far and their nodes.  Two surfaces within a step of each other are one
        // level, and it is the higher one: stair treads laid over a cell's sloped floor are what the feet stand on.
        var mine = new Dictionary<long, List<int>>();
        foreach (var f in c.Floors)
        {
            var objectFloor = _w.ObjectFloors.Contains(f);
            int x0 = Idx(f.Min(v => v.X)), x1 = Idx(f.Max(v => v.X)), y0 = Idx(f.Min(v => v.Y)), y1 = Idx(f.Max(v => v.Y));
            for (var ix = x0; ix <= x1; ix++)
                for (var iy = y0; iy <= y1; iy++)
                {
                    float x = (ix + 0.5f) * Cell, y = (iy + 0.5f) * Cell;
                    if (!Geo.InsideXY(f, x, y, 0) || (objectFloor && !_w.OverOwnFloor(c, x, y)))
                        continue;
                    var z = Geo.PlaneZ(f, x, y);
                    if (!mine.TryGetValue(Key(ix, iy), out var levels))
                        mine[Key(ix, iy)] = levels = new List<int>(1);
                    else if (levels.FindIndex(l => MathF.Abs(b.Z[l] - z) <= IndoorWorld.StepZ) is var same and >= 0)
                    {
                        if (z > b.Z[levels[same]])
                            b.Z[levels[same]] = z;
                        continue;
                    }

                    levels.Add(b.X.Count);
                    if (b.X.Count >= maxNodes)
                        throw new GridTooBigException(maxNodes);
                    b.X.Add(x); b.Y.Add(y); b.Z.Add(z); b.Cell.Add(c.Id); b.Ix.Add(ix); b.Iy.Add(iy);
                }
        }
    }

    private void Freeze(Builder b)
    {
        Count = b.X.Count;
        X = b.X.ToArray(); Y = b.Y.ToArray(); Z = b.Z.ToArray(); CellId = b.Cell.ToArray();
        _ix = b.Ix.ToArray(); _iy = b.Iy.ToArray();
        Clear = new float[Count];
        Array.Fill(Clear, ClearMax);
        PortalClear = new float[Count];
        _nextAt = new int[Count];
        for (var i = 0; i < Count; i++)
        {
            var k = Key(_ix[i], _iy[i]);
            _nextAt[i] = _headAt.TryGetValue(k, out var head) ? head : -1;
            _headAt[k] = i;
        }
    }

    /// <summary>The first node of a grid square (then <see cref="_nextAt"/>), -1 when empty.</summary>
    private int Head(int ix, int iy) => _headAt.TryGetValue(Key(ix, iy), out var i) ? i : -1;

    /// <summary>The nodes in one grid square, in no set order.</summary>
    private IEnumerable<int> At(int ix, int iy)
    {
        if (!_headAt.TryGetValue(Key(ix, iy), out var i))
            yield break;
        for (; i >= 0; i = _nextAt[i])
            yield return i;
    }

    private void Link()
    {
        NbrStart = new int[Count + 1];
        var nbr = new List<int>(Count * 8);
        for (var n = 0; n < Count; n++)
        {
            NbrStart[n] = nbr.Count;
            var dirsCovered = 0;
            var cell = _w.Cells[CellId[n]];
            foreach (var (dx, dy) in Dirs)
            {
                var any = false;
                for (var m = Head(_ix[n] + dx, _iy[n] + dy); m >= 0; m = _nextAt[m])
                {
                    if (!_w.CanStep(Z[n], Z[m]))
                        continue;
                    if (CellId[m] != CellId[n] && !_w.Crosses(cell.Id, CellId[m], Pos(n), Pos(m)))
                        continue;

                    nbr.Add(m);
                    any = true;
                }

                // A ledge someone can drop from onto this node is a step, not a floor edge, from below.
                if (!any)
                {
                    for (var m = Head(_ix[n] + dx, _iy[n] + dy); m >= 0 && !any; m = _nextAt[m])
                        any = _w.CanStep(Z[m], Z[n])
                              && (CellId[m] == CellId[n] || _w.Crosses(CellId[m], cell.Id, Pos(m), Pos(n)));
                }

                if (any)
                    dirsCovered++;
            }

            if (dirsCovered < 8)
                Clear[n] = Cell * 0.5f;
        }

        NbrStart[Count] = nbr.Count;
        Nbr = nbr.ToArray();
    }

    private void Clearance()
    {
        // Floor edges spread along the floor; solids don't, since every node already has its exact distance to them,
        // and a riser's clearance would leak from the floor under a staircase onto the treads above it.
        var dist = (float[])Clear.Clone();
        if (Count > 0)
        {
            float minX = X.Min(), maxX = X.Max(), minY = Y.Min(), maxY = Y.Max();
            foreach (var f in _w.SolidsNear(minX, minY, maxX, maxY, ClearMax))
            {
                int x0 = Idx(f.MinX - ClearMax), x1 = Idx(f.MaxX + ClearMax), y0 = Idx(f.MinY - ClearMax), y1 = Idx(f.MaxY + ClearMax);
                for (var ix = x0; ix <= x1; ix++)
                    for (var iy = y0; iy <= y1; iy++)
                        for (var i = Head(ix, iy); i >= 0; i = _nextAt[i])
                        {
                            float bx = MathF.Max(0, MathF.Max(f.MinX - X[i], X[i] - f.MaxX));
                            float by = MathF.Max(0, MathF.Max(f.MinY - Y[i], Y[i] - f.MaxY));
                            if (bx * bx + by * by >= Clear[i] * Clear[i] || !f.Blocks(Z[i]) || !_w.Touches(CellId[i], f.Cell))
                                continue;
                            var d = f.Dist(X[i], Y[i], Z[i]);
                            if (d < Clear[i])
                                Clear[i] = d;
                        }
            }
        }

        var pq = new PriorityQueue<int, float>();
        for (var i = 0; i < Count; i++)
            if (dist[i] < ClearMax)
                pq.Enqueue(i, dist[i]);
        while (pq.TryDequeue(out var i, out var d))
        {
            if (d > dist[i])
                continue;
            for (var k = NbrStart[i]; k < NbrStart[i + 1]; k++)
            {
                var j = Nbr[k];
                var nd = d + Flat(i, j);
                if (nd < dist[j])
                {
                    dist[j] = nd;
                    pq.Enqueue(j, nd);
                }
            }
        }

        for (var i = 0; i < Count; i++)
            Clear[i] = MathF.Min(Clear[i], dist[i]);
        RefreshPortalClear();
    }

    /// <summary>Recomputes the clearance from <see cref="IndoorWorld.Portals"/> (after changing keep-outs).</summary>
    public void RefreshPortalClear()
    {
        for (var i = 0; i < Count; i++)
            PortalClear[i] = _w.PortalDist(X[i], Y[i], Z[i], null, out _);
    }

    private float Flat(int i, int j) => Vector2.Distance(new Vector2(X[i], Y[i]), new Vector2(X[j], Y[j]));

    private float Dist3(int i, int j) => Vector3.Distance(Pos(i), Pos(j));

    /// <summary>The node of <paramref name="cell"/> (0 = any) nearest to (x, y) that passes <paramref name="ok"/>.</summary>
    public int Nearest(uint cell, float x, float y, Func<int, bool> ok, float within = 3f, float? z = null, float maxDz = float.MaxValue)
    {
        var best = -1;
        var bd = within;
        var r = (int)MathF.Ceiling(within / Cell);
        int cx = Idx(x), cy = Idx(y);
        for (var ix = cx - r; ix <= cx + r; ix++)
            for (var iy = cy - r; iy <= cy + r; iy++)
                foreach (var i in At(ix, iy))
                {
                    if (cell != 0 && CellId[i] != cell)
                        continue;
                    if (z != null && MathF.Abs(Z[i] - z.Value) > maxDz)
                        continue;
                    var d = Vector2.Distance(new Vector2(X[i], Y[i]), new Vector2(x, y));
                    if (d < bd && ok(i))
                    {
                        bd = d;
                        best = i;
                    }
                }

        return best;
    }

    public IEnumerable<int> Around(float x, float y, float within)
    {
        var r = (int)MathF.Ceiling(within / Cell);
        int cx = Idx(x), cy = Idx(y);
        for (var ix = cx - r; ix <= cx + r; ix++)
            for (var iy = cy - r; iy <= cy + r; iy++)
                foreach (var i in At(ix, iy))
                    yield return i;
    }

    private float StepCost(int i, int j)
    {
        var clear = MathF.Min(Clear[j], PortalClear[j]);
        var near = MathF.Max(0, ClearMax - clear);
        if (ClimbTarget > 0 && Climb[j])
            near += ClimbPenalty * MathF.Max(0, ClimbTarget - clear);
        return Dist3(i, j) * (1 + near);
    }

    /// <summary>Rise over run (and at least <see cref="SlopeRise"/> of rise) between two neighbouring nodes that makes
    /// both of them part of a stair or ramp.</summary>
    public const float SlopeGrade = 0.15f, SlopeRise = 0.04f;
    /// <summary>How far past the nodes of a stair or ramp the climb zone reaches: its landings and the turns before it.</summary>
    public const float ClimbMargin = 2f;
    /// <summary>Extra cost of a step per metre short of <see cref="ClimbTarget"/> of clearance, inside the climb zone.</summary>
    public const float ClimbPenalty = 4f;

    /// <summary>When above 0, the search keeps this far from walls and floor edges in the climb zone, where the strip
    /// allows, and otherwise takes the middle of what there is.</summary>
    public float ClimbTarget;

    private bool[]? _sloped, _climb;

    /// <summary>The nodes that stand on a stair or ramp: a neighbour is higher or lower by a grade of
    /// <see cref="SlopeGrade"/> or more.</summary>
    public bool[] Sloped
    {
        get
        {
            if (_sloped != null)
                return _sloped;
            var s = new bool[Count];
            for (var i = 0; i < Count; i++)
                for (var k = NbrStart[i]; k < NbrStart[i + 1]; k++)
                {
                    var j = Nbr[k];
                    var rise = MathF.Abs(Z[j] - Z[i]);
                    if (rise >= SlopeRise && rise >= SlopeGrade * Flat(i, j))
                        s[i] = s[j] = true;
                }

            return _sloped = s;
        }
    }

    /// <summary>The climb zone: the stair and ramp nodes and every node within <see cref="ClimbMargin"/> of one along
    /// the floor.  Corners of a climb, and its landings, are in it.</summary>
    public bool[] Climb
    {
        get
        {
            if (_climb != null)
                return _climb;
            var dist = new float[Count];
            Array.Fill(dist, float.MaxValue);
            var pq = new PriorityQueue<int, float>();
            for (var i = 0; i < Count; i++)
                if (Sloped[i])
                {
                    dist[i] = 0;
                    pq.Enqueue(i, 0);
                }

            while (pq.TryDequeue(out var i, out var d))
            {
                if (d > dist[i])
                    continue;
                for (var k = NbrStart[i]; k < NbrStart[i + 1]; k++)
                {
                    var j = Nbr[k];
                    var nd = d + Flat(i, j);
                    if (nd < dist[j] && nd <= ClimbMargin)
                    {
                        dist[j] = nd;
                        pq.Enqueue(j, nd);
                    }
                }
            }

            var zone = new bool[Count];
            for (var i = 0; i < Count; i++)
                zone[i] = dist[i] <= ClimbMargin;
            return _climb = zone;
        }
    }

    /// <summary>Does the path stand on a stair or ramp anywhere?</summary>
    public bool Climbs(IReadOnlyList<int> path) => path.Any(n => Sloped[n]);

    /// <summary>Is p in the climb zone: is the node under it (within 0.6 m of its height) one of the zone's?</summary>
    public bool ClimbAt(Vector3 p)
    {
        foreach (var k in At(Idx(p.X), Idx(p.Y)))
            if (MathF.Abs(Z[k] - p.Z) <= 0.6f && Climb[k])
                return true;
        return false;
    }

    /// <summary>Shortest walking costs from one node over the nodes that pass <paramref name="ok"/>, with a mild extra
    /// cost near walls (walks keep to the middle of corridors).</summary>
    public (float[] cost, int[] prev) Dijkstra(int start, Func<int, bool> ok) => Search(start, ok, -1, out _);

    /// <summary>A* from <paramref name="start"/> to <paramref name="goal"/> (Dijkstra when goal is -1).  <paramref name="closest"/>
    /// is the reached node nearest the goal, for a partial path.</summary>
    public (float[] cost, int[] prev) Search(int start, Func<int, bool> ok, int goal, out int closest)
    {
        var cost = new float[Count];
        var prev = new int[Count];
        Array.Fill(cost, float.MaxValue);
        Array.Fill(prev, -1);
        var pq = new PriorityQueue<int, float>();
        cost[start] = 0;
        pq.Enqueue(start, goal >= 0 ? Dist3(start, goal) : 0);
        closest = start;
        var closestH = goal >= 0 ? Dist3(start, goal) : 0;
        while (pq.TryDequeue(out var i, out var f))
        {
            var h = goal >= 0 ? Dist3(i, goal) : 0;
            if (f - h > cost[i] + 1e-4f)
                continue;
            if (goal >= 0 && h < closestH)
            {
                closestH = h;
                closest = i;
            }

            if (i == goal)
                break;
            for (var k = NbrStart[i]; k < NbrStart[i + 1]; k++)
            {
                var j = Nbr[k];
                if (!ok(j))
                    continue;
                var nc = cost[i] + StepCost(i, j);
                if (nc < cost[j])
                {
                    cost[j] = nc;
                    prev[j] = i;
                    pq.Enqueue(j, nc + (goal >= 0 ? Dist3(j, goal) : 0));
                }
            }
        }

        return (cost, prev);
    }

    public List<int> PathTo(int goal, int[] prev)
    {
        var path = new List<int>();
        for (var i = goal; i >= 0; i = prev[i])
            path.Add(i);
        path.Reverse();
        return path;
    }

    /// <summary>The clearance of the grid node under p (within <paramref name="maxDz"/> of its height), 0 where there
    /// is none.  Cells can share space, so the node of <paramref name="cell"/> is taken where there is one
    /// (<paramref name="own"/>); with cell 0, the roomiest.</summary>
    public float ClearAt(Vector3 p, uint cell, out bool own, float maxDz = 1.0f)
    {
        var m = -1;
        var roomiest = 0f;
        own = false;
        foreach (var k in At(Idx(p.X), Idx(p.Y)))
        {
            var dz = MathF.Abs(Z[k] - p.Z);
            if (dz > maxDz)
                continue;
            roomiest = MathF.Max(roomiest, Clear[k]);
            var mine = CellId[k] == cell;
            if (m < 0 || (mine && !own) || (mine == own && dz < MathF.Abs(Z[m] - p.Z)))
            {
                m = k;
                own = mine;
            }
        }

        return cell == 0 ? roomiest : m < 0 ? 0 : Clear[m];
    }

    /// <summary>The keep-out clearance of the grid node under p (within 0.1 m of its height), 0 where there is none.</summary>
    public float PortalClearAt(Vector3 p)
    {
        foreach (var k in At(Idx(p.X), Idx(p.Y)))
            if (MathF.Abs(Z[k] - p.Z) <= 0.1f)
                return PortalClear[k];
        return 0;
    }

    /// <summary>How far the clearance of a point can be below that of the node of its square: half the square's
    /// diagonal (clearance changes by at most the distance moved).</summary>
    public float ClearSlack => Cell * 0.7072f;
}
