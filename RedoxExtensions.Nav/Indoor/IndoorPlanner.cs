// Ported from RynthSuite Tools/RynthNav.TownNet/Walks.cs (MIT, see ThirdParty/RynthNav/LICENSE-RynthSuite.txt):
// any start and goal (not only arrival to portal), A* over the grid, and a check that falls back to grid nodes.
using System.Numerics;

namespace RedoxExtensions.Nav.Indoor;

internal sealed record Waypoint(uint Cell, Vector3 P);

internal sealed class Walk
{
    public List<Waypoint> Points = new();
    public float Length;
    public float MinClear;
    public float MinPortalClear;
    public string MinClearAt = "";
    public int Cells;
    public string? Error;
}

/// <summary>Plans and checks walks over one <see cref="NavGrid"/>, keeping <c>radius + extra</c> from walls and objects.</summary>
internal sealed class WalkPlanner
{
    public const float DefaultExtra = 0.5f;

    /// <summary>The grid's floor-edge distances are good to about one grid square; walls and objects are checked
    /// exactly, so this slack only matters at drops with no wall.</summary>
    public readonly float EdgeSlack;

    private readonly IndoorWorld _w;
    private readonly NavGrid _g;
    public readonly float PassClear, PassPortal, SmoothClear, MustClear, MustPortal;

    public WalkPlanner(IndoorWorld w, NavGrid g, float extra = DefaultExtra)
    {
        _w = w;
        _g = g;
        EdgeSlack = g.Cell;
        var r = w.AgentRadius;
        PassClear = r + extra;
        PassPortal = r + extra + 0.25f;
        SmoothClear = MathF.Max(r + extra - 0.10f, r);
        MustClear = r;
        MustPortal = r + 0.25f;
    }

    public bool Passable(int n) => _g.Clear[n] >= PassClear && _g.PortalClear[n] >= PassPortal;

    /// <summary>The first grid node of a walk from <paramref name="at"/>: the nearest passable one a clear straight step reaches.</summary>
    public int Entry(uint cell, Vector3 at, PortalZone? target, float within = 4f)
    {
        var n = _g.Nearest(cell, at.X, at.Y, i => Passable(i) && SegmentOk(at, cell, _g.Pos(i), target, SmoothClear, out _), within, at.Z, 1.0f);
        if (n < 0)
            n = _g.Nearest(cell, at.X, at.Y, i => Passable(i) && SegmentOk(at, cell, _g.Pos(i), target, MustClear, out _), within, at.Z, 1.0f);
        return n;
    }

    /// <summary>The last grid node: passable, near <paramref name="end"/> and with a clear straight step into it.  A
    /// roomy approach first, then a tight one.  With <paramref name="cost"/> (a Dijkstra from the start) the cheapest
    /// reached; else the nearest.</summary>
    public int Exit(uint endCell, Vector3 end, PortalZone? target, float[]? cost, float within = 5f)
    {
        foreach (var need in new[] { SmoothClear, MustClear })
        {
            var best = float.MaxValue;
            var goal = -1;
            foreach (var n in _g.Around(end.X, end.Y, within))
            {
                if (MathF.Abs(_g.Z[n] - end.Z) > 1.5f)
                    continue;
                if (cost != null ? cost[n] == float.MaxValue : !Passable(n))
                    continue;
                var d = Vector2.Distance(new Vector2(_g.X[n], _g.Y[n]), new Vector2(end.X, end.Y));
                var score = (cost?[n] ?? 0) + d;
                if (score >= best || !SegmentOk(_g.Pos(n), _g.CellId[n], end, target, need, out _))
                    continue;
                best = score;
                goal = n;
            }

            if (goal >= 0)
                return goal;
        }

        return -1;
    }

    /// <summary>The finished walk: start, the grid nodes, end; string-pulled, rounded, then checked.  A segment that
    /// fails the check is replaced by the grid nodes it skipped.</summary>
    public Walk Finish(Waypoint start, IReadOnlyList<int> nodes, Waypoint? end, PortalZone? target)
    {
        var raw = new List<Waypoint> { start };
        raw.AddRange(nodes.Select(n => new Waypoint(_g.CellId[n], _g.Pos(n))));
        if (end != null)
            raw.Add(end);
        var kept = Straighten(raw, target);
        var points = new List<Waypoint>();
        for (var k = 0; k < kept.Count; k++)
        {
            var w = Rounded(raw[kept[k]]);
            if (k > 0 && kept[k] - kept[k - 1] > 1 && _w.Trace(points[^1].P, w.P, points[^1].Cell, out _) == null)
            {
                for (var i = kept[k - 1] + 1; i < kept[k]; i++)
                    points.Add(raw[i]);
            }

            points.Add(w);
        }

        var walk = new Walk { Points = points };
        Check(walk, target);
        if (walk.Error != null)
        {
            var repaired = new Walk { Points = Repair(raw, kept, target) };
            Check(repaired, target);
            if (repaired.Error == null)
                return repaired;

            var plain = new Walk { Points = raw };
            Check(plain, target);
            if (plain.Error == null)
                return plain;
        }

        return walk;
    }

    /// <summary>The pulled walk with each segment that fails the check halved until its parts pass, so one bad segment
    /// doesn't cost the whole walk its smoothing: a walk with a corner on every grid node is a zigzag to follow.</summary>
    private List<Waypoint> Repair(List<Waypoint> raw, List<int> kept, PortalZone? target)
    {
        var points = new List<Waypoint> { Rounded(raw[0]) };

        bool Passes(Waypoint to)
        {
            var one = new Walk { Points = new List<Waypoint> { points[^1], to } };
            Check(one, target);
            return one.Error == null;
        }

        void Emit(int i, int j)
        {
            var to = Rounded(raw[j]);
            if (Passes(to))
            {
                points.Add(to);
            }
            else if (j == i + 1)
            {
                points.Add(raw[j]);
            }
            else
            {
                var middle = (i + j) / 2;
                Emit(i, middle);
                Emit(middle, j);
            }
        }

        for (var k = 1; k < kept.Count; k++)
            Emit(kept[k - 1], kept[k]);
        return points;
    }

    /// <summary>A waypoint at centimetres, its height put back on its cell's floor.</summary>
    public Waypoint Rounded(Waypoint w)
    {
        float x = MathF.Round(w.P.X, 2), y = MathF.Round(w.P.Y, 2);
        var z = _w.FloorZ(_w.Cells[w.Cell], x, y, w.P.Z, 0.02f) ?? w.P.Z;
        return new Waypoint(w.Cell, new Vector3(x, y, MathF.Round(z, 2)));
    }

    /// <summary>Greedy string pulling: the indices of raw kept, from each kept point the furthest later point a clear
    /// straight segment reaches.</summary>
    public List<int> Straighten(List<Waypoint> raw, PortalZone? target)
    {
        var kept = new List<int> { 0 };
        var i = 0;
        while (i < raw.Count - 1)
        {
            var j = i + 1;
            int lo = i + 1, hi = raw.Count - 1;
            for (var k = hi; k > lo; k = Math.Max(lo, k - Math.Max(1, (k - lo) / 2)))
            {
                if (SegmentOk(raw[i].P, raw[i].Cell, raw[k].P, target, SmoothClear, out _))
                {
                    j = k;
                    break;
                }

                if (k == lo + 1)
                    break;
            }

            while (j + 1 < raw.Count && SegmentOk(raw[i].P, raw[i].Cell, raw[j + 1].P, target, SmoothClear, out _))
                j++;
            kept.Add(j);
            i = j;
        }

        return kept;
    }

    /// <summary>A straight segment the walker can follow: on the floor, through doorways only, clear of walls,
    /// objects, floor edges and of every keep-out but the target.</summary>
    public bool SegmentOk(Vector3 a, uint cell, Vector3 b, PortalZone? target, float clear, out string why)
    {
        var len = Vector2.Distance(new Vector2(a.X, a.Y), new Vector2(b.X, b.Y));
        var n = Math.Max(1, (int)MathF.Ceiling(len / 0.1f));

        // The grid's clearance first: it is one lookup a sample and turns down most long segments the string pulling
        // tries, before the exact (and slower) trace and solid checks.
        for (var i = 0; i <= n; i++)
        {
            var p = Vector3.Lerp(a, b, i / (float)n);
            if (!InReach(p, target) && _g.ClearAt(p, 0, out _) < clear - EdgeSlack)
            {
                why = $"({p.X:F2},{p.Y:F2}) near a floor edge";
                return false;
            }
        }

        var steps = new List<uint>();
        if (_w.Trace(a, b, cell, out why, perStep: steps) == null)
            return false;
        for (var i = 0; i <= n; i++)
        {
            var p = Vector3.Lerp(a, b, i / (float)n);
            if (InReach(p, target))
                continue;
            var at = CellAt(steps, i / (float)n);
            if (_g.ClearAt(p, at, out _) < clear - EdgeSlack)
            {
                why = $"({p.X:F2},{p.Y:F2}) near a floor edge";
                return false;
            }

            if (_g.ClearAt(p, at, out var own, 0.1f) >= clear + _g.ClearSlack && own && _g.PortalClearAt(p) >= MustPortal + _g.ClearSlack)
                continue;
            var d = _w.SolidDist(p.X, p.Y, p.Z, clear + 0.01f, out var f, at);
            if (d < clear)
            {
                why = $"({p.X:F2},{p.Y:F2}) {d:F2} m from {f!.Source}";
                return false;
            }

            var pd = _w.PortalDist(p.X, p.Y, p.Z, target?.Guid, out var pz);
            if (pd < MustPortal)
            {
                why = $"({p.X:F2},{p.Y:F2}) {pd:F2} m from {pz!.Name}";
                return false;
            }
        }

        why = "";
        return true;
    }

    /// <summary>The cell a traced segment is in at t (0 to 1) of its way.</summary>
    private static uint CellAt(List<uint> steps, float t) => steps[(int)MathF.Round(t * (steps.Count - 1))];

    private bool InReach(Vector3 p, PortalZone? target) =>
        target != null && Vector2.Distance(new Vector2(p.X, p.Y), new Vector2(target.Pos.X, target.Pos.Y)) < target.Radius + _w.AgentRadius;

    /// <summary>The offline check of a walk: every waypoint on a floor, every segment on the floor and through
    /// doorways only, the walker never touching a wall, object or keep-out (but the target).</summary>
    public void Check(Walk walk, PortalZone? target)
    {
        walk.Length = 0;
        walk.MinClear = float.MaxValue;
        walk.MinPortalClear = float.MaxValue;
        walk.Error = null;
        var cells = new HashSet<uint>();
        for (var i = 0; i < walk.Points.Count; i++)
        {
            var wp = walk.Points[i];
            if (!_w.Cells.TryGetValue(wp.Cell, out var cell)
                || _w.FloorZ(cell, wp.P.X, wp.P.Y, wp.P.Z, 0.02f) is not { } z || MathF.Abs(z - wp.P.Z) > 0.05f)
            {
                walk.Error = $"waypoint {i} ({wp.P.X:F2},{wp.P.Y:F2}) is not on the floor of {wp.Cell:X8}";
                return;
            }

            cells.Add(wp.Cell);
            if (i == 0)
                continue;
            var a = walk.Points[i - 1];
            var steps = new List<uint>();
            var trace = _w.Trace(a.P, wp.P, a.Cell, out var why, perStep: steps);
            if (trace == null)
            {
                walk.Error = $"segment {i}: {why}";
                return;
            }

            if (trace[^1] != wp.Cell)
            {
                walk.Error = $"segment {i} ends in {trace[^1]:X8}, its waypoint says {wp.Cell:X8}";
                return;
            }

            foreach (var c in trace)
                cells.Add(c);
            var len = Vector2.Distance(new Vector2(a.P.X, a.P.Y), new Vector2(wp.P.X, wp.P.Y));
            var n = Math.Max(1, (int)MathF.Ceiling(len / 0.05f));
            for (var k = 0; k <= n; k++)
            {
                var p = Vector3.Lerp(a.P, wp.P, k / (float)n);
                var pd = _w.PortalDist(p.X, p.Y, p.Z, target?.Guid, out var pz);
                walk.MinPortalClear = MathF.Min(walk.MinPortalClear, pd);
                if (pd < MustPortal)
                {
                    walk.Error = $"segment {i} passes {pd:F2} m from {pz!.Name}";
                    return;
                }

                if (InReach(p, target))
                    continue;
                var at = CellAt(steps, k / (float)n);
                var d = _w.SolidDist(p.X, p.Y, p.Z, 3f, out var f, at);
                if (d < walk.MinClear)
                {
                    walk.MinClear = d;
                    walk.MinClearAt = $"segment {i}/{walk.Points.Count - 1} at ({p.X:F2},{p.Y:F2}) by {f?.Source}";
                }

                if (d < MustClear)
                {
                    walk.Error = $"segment {i} passes {d:F2} m from {f!.Source}";
                    return;
                }

                var edge = _g.ClearAt(p, at, out _);
                if (edge < MustClear - EdgeSlack)
                {
                    walk.Error = $"segment {i} passes {edge:F2} m from a floor edge";
                    return;
                }
            }

            walk.Length += Vector3.Distance(a.P, wp.P);
        }

        walk.Cells = cells.Count;
    }
}
