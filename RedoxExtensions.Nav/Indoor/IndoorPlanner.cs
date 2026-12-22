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
    /// <summary>Why the string-pulled walk was refused when the grid nodes were taken instead (null otherwise).</summary>
    public string? PullError;
    /// <summary>The least clearance (walls, objects, floor edges) kept anywhere in the climb zone, float.MaxValue when
    /// the walk has none.</summary>
    public float ClimbClear = float.MaxValue;
}

/// <summary>Plans and checks walks over one <see cref="NavGrid"/>, keeping <c>radius + extra</c> from walls and objects.</summary>
internal sealed class WalkPlanner
{
    public const float DefaultExtra = 0.5f;

    /// <summary>How far from a start in a doorway cell the first node may be, in the next cell.</summary>
    public const float DoorStep = 1.5f;

    /// <summary>The grid's floor-edge distances are good to about one grid square; walls and objects are checked
    /// exactly, so this slack only matters at drops with no wall.</summary>
    public readonly float EdgeSlack;

    private readonly IndoorWorld _w;
    private readonly NavGrid _g;
    public readonly float PassClear, PassPortal, SmoothClear, MustClear, MustPortal;

    /// <summary>The clearance a climb's corners aim for where the strip allows (0 = none: climbs are walked like
    /// flat floor).</summary>
    public readonly float ClimbClear;

    /// <summary>Corners of a climb closer than this (flat) are merged: points 0.35 m apart wedged a walker.</summary>
    public const float MinClimbSpacing = 0.9f;

    /// <summary>The climb clearance leaves out the walk's first and last metre: its ends are where the caller put them.</summary>
    public const float ClimbEndMargin = 1f;

    private static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.X, a.Y), new Vector2(b.X, b.Y));

    public WalkPlanner(IndoorWorld w, NavGrid g, float extra = DefaultExtra, float climbClear = 0)
    {
        _w = w;
        _g = g;
        ClimbClear = climbClear;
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
        // A start in a doorway's own thin cell has no roomy floor of its own: the cell beside it, a step away.
        if (n < 0 && cell != 0)
            n = _g.Nearest(0, at.X, at.Y, i => Passable(i) && SegmentOk(at, cell, _g.Pos(i), target, MustClear, out _), DoorStep, at.Z, 1.0f);
        return n;
    }

    /// <summary>The passable node nearest to <paramref name="end"/> within <see cref="SnapReach"/> and 1.2 m of its height, or -1.
    /// The floor runs on from it to the goal: never a node on the other side of a wall.</summary>
    public int SnapGoal(Vector3 end) => _g.Nearest(0, end.X, end.Y, n => Passable(n) && _w.Trace(_g.Pos(n), end, _g.CellId[n], out _) != null, SnapReach, end.Z, 1.2f);

    /// <summary>How far from a goal off the grid its last node may be.</summary>
    public const float SnapReach = 1.2f;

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
    public Walk Finish(Waypoint start, IReadOnlyList<int> nodes, Waypoint? end, PortalZone? target, bool climb = false)
    {
        var raw = new List<Waypoint> { start };
        raw.AddRange(nodes.Select(n => new Waypoint(_g.CellId[n], _g.Pos(n))));
        if (end != null)
            raw.Add(end);
        if (climb && ClimbClear > 0)
            return FinishClimb(raw, nodes, end != null, target);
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
            {
                plain.PullError = walk.Error;
                return plain;
            }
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
    /// straight segment reaches (<paramref name="ok"/>: raw indices from and to; by default a segment that keeps
    /// <see cref="SmoothClear"/>).</summary>
    public List<int> Straighten(List<Waypoint> raw, PortalZone? target, Func<int, int, bool>? ok = null)
    {
        ok ??= (a, b) => SegmentOk(raw[a].P, raw[a].Cell, raw[b].P, target, SmoothClear, out _);
        var kept = new List<int> { 0 };
        var i = 0;
        while (i < raw.Count - 1)
        {
            var j = i + 1;
            int lo = i + 1, hi = raw.Count - 1;
            for (var k = hi; k > lo; k = Math.Max(lo, k - Math.Max(1, (k - lo) / 2)))
            {
                if (ok(i, k))
                {
                    j = k;
                    break;
                }

                if (k == lo + 1)
                    break;
            }

            while (j + 1 < raw.Count && ok(i, j + 1))
                j++;
            kept.Add(j);
            i = j;
        }

        return kept;
    }

    /// <summary>The finished walk of a climb (a stair or ramp, and the landings and turns beside it).  The string pull
    /// keeps <see cref="ClimbClear"/> from walls and floor edges there, or what the grid path itself kept when the strip
    /// is narrower, so a corner stands a metre off the inside edge and not on it; segments are checked to end in the
    /// cell their waypoint names, or one with the same floor; corners closer than <see cref="MinClimbSpacing"/> are
    /// merged.  The walk's <see cref="Walk.Error"/> says when it fails the check: the caller keeps its other walk then.</summary>
    private Walk FinishClimb(List<Waypoint> raw, IReadOnlyList<int> nodes, bool hasEnd, PortalZone? target)
    {
        var rawNode = new int[raw.Count];
        Array.Fill(rawNode, -1);
        for (var i = 0; i < nodes.Count; i++)
            rawNode[i + 1] = nodes[i];
        var zone = new bool[raw.Count];
        for (var i = 0; i < raw.Count; i++)
            zone[i] = rawNode[i] >= 0 && _g.Climb[rawNode[i]];
        if (raw.Count > 1)
        {
            zone[0] = zone[1];
            zone[^1] = zone[^2];
        }

        bool Ok(int a, int b)
        {
            var inZone = false;
            var seen = float.MaxValue;
            for (var t = a; t <= b; t++)
            {
                inZone |= zone[t];
                if (rawNode[t] >= 0)
                    seen = MathF.Min(seen, _g.Clear[rawNode[t]]);
            }

            var need = inZone ? MathF.Max(SmoothClear, MathF.Min(ClimbClear, seen)) : SmoothClear;
            if (!SegmentOk(raw[a].P, raw[a].Cell, raw[b].P, target, need, out _))
                return false;
            var trace = _w.Trace(raw[a].P, raw[b].P, raw[a].Cell, out _);
            return trace != null && (trace[^1] == raw[b].Cell || SameFloor(trace[^1], raw[b].P));
        }

        var kept = Straighten(raw, target, Ok);
        var points = new List<Waypoint>();
        for (var k = 0; k < kept.Count; k++)
        {
            var w = Rounded(raw[kept[k]]);
            if (k > 0)
            {
                var trace = _w.Trace(points[^1].P, w.P, points[^1].Cell, out _);
                if (trace == null && kept[k] - kept[k - 1] > 1)
                {
                    for (var i = kept[k - 1] + 1; i < kept[k]; i++)
                        points.Add(raw[i]);
                }
                else if (trace != null && trace[^1] != w.Cell && SameFloor(trace[^1], w.P))
                    w = Rounded(new Waypoint(trace[^1], w.P));
            }

            points.Add(w);
        }

        CenterCorners(points, target);
        // A corner right beside an end is dropped only if the walk keeps its clearance without it.
        var inner = new List<Waypoint>(points);
        MergeClose(inner, target, false);
        var walk = new Walk { Points = inner };
        Check(walk, target);
        MergeClose(points, target, true);
        if (points.Count < inner.Count)
        {
            var ends = new Walk { Points = points };
            Check(ends, target);
            if (ends.Error == null && (walk.Error != null || ends.ClimbClear >= walk.ClimbClear - 0.02f))
                return ends;
        }

        return walk;
    }

    /// <summary>Can the walker go from a to b in a straight line and arrive in b's cell, keeping what a climb keeps?  The
    /// ends are where the caller put them, however near a wall: a segment into one needs only the body's clearance.</summary>
    private bool Joined(Waypoint a, Waypoint b, bool toEnd, PortalZone? target)
    {
        var need = toEnd ? MustClear
            : MathF.Max(SmoothClear, MathF.Min(ClimbClear, MathF.Min(_g.ClearAt(a.P, a.Cell, out _), _g.ClearAt(b.P, b.Cell, out _))));
        if (!SegmentOk(a.P, a.Cell, b.P, target, need, out _))
            return false;
        var trace = _w.Trace(a.P, b.P, a.Cell, out _);
        return trace != null && trace[^1] == b.Cell;
    }

    /// <summary>How much longer than before the walk past a centred corner may be.</summary>
    public const float CenterDetour = 1.5f;

    private static float Detour(Waypoint a, Waypoint b, Waypoint c) => Flat(a.P, b.P) + Flat(b.P, c.P);

    /// <summary>How far round a corner of a climb its middle is looked for.</summary>
    public const float CenterReach = 3f;

    /// <summary>Corners of a climb move to the middle of the roomiest floor round them: the nodes with the most clearance
    /// within <see cref="CenterReach"/> (the grid measures up to <see cref="NavGrid.ClearMax"/>), the one nearest their
    /// centre, when the segments to the corners beside it stay clear.  A strip wider than that keeps its corner a metre
    /// and a half off the edges, not on the line a shortcut would give.</summary>
    private void CenterCorners(List<Waypoint> pts, PortalZone? target)
    {
        for (var i = 1; i < pts.Count - 1; i++)
        {
            var p = pts[i];
            if (!_g.ClimbAt(p.P) || (i == 1 || i == pts.Count - 2))
                continue;
            var near = _g.Around(p.P.X, p.P.Y, CenterReach)
                .Where(n => MathF.Abs(_g.Z[n] - p.P.Z) <= 0.6f && Vector2.Distance(new Vector2(_g.X[n], _g.Y[n]), new Vector2(p.P.X, p.P.Y)) <= CenterReach)
                .ToList();
            if (near.Count == 0)
                continue;
            var roomiest = near.Max(n => _g.Clear[n]);
            if (roomiest <= _g.ClearAt(p.P, p.Cell, out _) + 0.05f)
                continue;
            var top = near.Where(n => _g.Clear[n] >= roomiest - 0.01f).ToList();
            float cx = top.Average(n => _g.X[n]), cy = top.Average(n => _g.Y[n]);
            foreach (var n in top.OrderBy(n => (_g.X[n] - cx) * (_g.X[n] - cx) + (_g.Y[n] - cy) * (_g.Y[n] - cy)).Take(8))
            {
                var at = Rounded(new Waypoint(_g.CellId[n], _g.Pos(n)));
                if (Detour(pts[i - 1], at, pts[i + 1]) > Detour(pts[i - 1], p, pts[i + 1]) + CenterDetour)
                    continue;
                if (Joined(pts[i - 1], at, i == 1, target) && Joined(at, pts[i + 1], i == pts.Count - 2, target))
                {
                    pts[i] = at;
                    break;
                }
            }
        }
    }

    /// <summary>Is p on a floor of <paramref name="cell"/> at its own height (cells can share a floor at a stair top)?</summary>
    private bool SameFloor(uint cell, Vector3 p) =>
        _w.Cells.TryGetValue(cell, out var c) && _w.FloorZ(c, p.X, p.Y, p.Z, 0.02f) is { } z && MathF.Abs(z - p.Z) <= 0.03f;

    /// <summary>One point per corner on a climb: of two corners closer than <see cref="MinClimbSpacing"/>, one is dropped,
    /// or both become the point between them, whichever stays clear of the walls and keeps the segments around it in
    /// their cells; the one with the most clearance wins.  A corner beside an end of the walk (the caller's start or goal)
    /// goes only with <paramref name="atEnds"/>.</summary>
    private void MergeClose(List<Waypoint> pts, PortalZone? target, bool atEnds)
    {
        float Gap(Waypoint a, Waypoint b) => Vector2.Distance(new Vector2(a.P.X, a.P.Y), new Vector2(b.P.X, b.P.Y));
        bool Joins(Waypoint a, Waypoint b, bool toEnd) => Joined(a, b, toEnd, target);

        for (var q = 1; q < pts.Count; q++)
        {
            var p = q - 1;
            if (Gap(pts[p], pts[q]) >= MinClimbSpacing || !(_g.ClimbAt(pts[p].P) || _g.ClimbAt(pts[q].P)))
                continue;
            bool first = p == 0, last = q == pts.Count - 1;
            if (first && last)
                continue;
            if ((first || last) && !atEnds)
                continue;
            if (first)
            {
                if (Joins(pts[p], pts[q + 1], true))
                {
                    pts.RemoveAt(q);
                    q--;
                }

                continue;
            }

            if (last)
            {
                if (Joins(pts[p - 1], pts[q], true))
                {
                    pts.RemoveAt(p);
                    q--;
                }

                continue;
            }

            var before = pts[p - 1];
            var after = pts[q + 1];
            var mid = new Vector3((pts[p].P.X + pts[q].P.X) / 2, (pts[p].P.Y + pts[q].P.Y) / 2, 0);
            var middle = (Waypoint?)null;
            foreach (var cell in new[] { pts[q].Cell, pts[p].Cell })
                if (middle == null && _w.Cells.TryGetValue(cell, out var c) && _w.FloorZ(c, mid.X, mid.Y, (pts[p].P.Z + pts[q].P.Z) / 2, 0.02f) is { } z
                    && MathF.Abs(z - (pts[p].P.Z + pts[q].P.Z) / 2) <= 0.3f)
                    middle = Rounded(new Waypoint(cell, mid with { Z = z }));
            var options = new List<Waypoint> { pts[p], pts[q] };
            if (middle != null)
                options.Add(middle);
            Waypoint? pick = null;
            var best = -1f;
            foreach (var o in options)
            {
                var clear = _g.ClearAt(o.P, o.Cell, out _);
                if (clear > best + 1e-3f && Joins(before, o, p == 1) && Joins(o, after, q == pts.Count - 2))
                {
                    best = clear;
                    pick = o;
                }
            }

            if (pick == null)
                continue;
            pts.RemoveRange(p, 2);
            pts.Insert(p, pick);
            q = Math.Max(0, p - 1);
        }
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
        walk.ClimbClear = float.MaxValue;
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

                if (_g.ClimbAt(p) && Flat(p, walk.Points[0].P) >= ClimbEndMargin && Flat(p, walk.Points[^1].P) >= ClimbEndMargin)
                    walk.ClimbClear = MathF.Min(walk.ClimbClear, MathF.Min(d, edge));
            }

            walk.Length += Vector3.Distance(a.P, wp.P);
        }

        walk.Cells = cells.Count;
    }
}
