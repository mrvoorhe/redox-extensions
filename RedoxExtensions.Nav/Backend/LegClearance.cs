using DotRecast.Core.Numerics;
using DotRecast.Detour;

namespace RedoxExtensions.Nav.Backend;

/// <summary>
/// Keeps a path's legs, not only its corners, a clearance from the mesh's walls.  RynthNav's PushFromWalls moves the
/// corners a path turns round; a straight leg with no corner (or one between two pushed corners) can still slide
/// along a building.  Each leg is sampled every <see cref="Step"/> m; where it passes closer than the clearance, it
/// is bent: the corner next to the worst sample moved out, or a corner (two for a long grazing stretch) inserted at
/// the worst sample pushed out along the wall's normal, the clearance or as far as the mesh allows.  A change is
/// kept only when its legs are walkable (a mesh raycast and every metre on the mesh), legal (the caller's keep-outs)
/// and clearer than before.  A bounded number of rounds; the path's ends never move, and the stretch of a leg next
/// to an end (or corner) that is itself near a wall is not judged: doors and NPCs sit by walls.
/// </summary>
internal sealed class LegClearance
{
    public const double Step = 0.5;
    public const double Slack = 0.1;
    public const double OnMeshTolerance = 0.3;
    private const int Rounds = 6;
    private const int MaxChanges = 48;
    private const double MoveNear = 1.5;
    private const double LongRun = 2.0;
    private const double Better = 0.05;
    private static readonly RcVec3f ProbeExtents = new(0.5f, 4f, 0.5f);
    private static readonly RcVec3f OnMeshExtents = new(0.5f, 24f, 0.5f);

    private readonly Func<DtNavMeshQuery> _query;
    private readonly Action<double, double, double, double> _load;
    private readonly IDtQueryFilter _filter;
    private readonly double _clearance;
    private readonly HashSet<(double X, double Y, double Z)> _added = new();

    public LegClearance(Func<DtNavMeshQuery> query, Action<double, double, double, double> load, IDtQueryFilter filter, double clearance)
    {
        _query = query;
        _load = load;
        _filter = filter;
        _clearance = clearance;
    }

    /// <summary>The old points of a stretch and its new ones (same ends): false when the new ones break a keep-out.</summary>
    public Func<IReadOnlyList<(double X, double Y)>, IReadOnlyList<(double X, double Y)>, bool>? Legal { get; init; }

    public int MaxCorners { get; init; } = int.MaxValue;

    /// <summary>A wall probe: on the mesh (snapped within <see cref="OnMeshTolerance"/>), its distance, the wall's nearest point and normal (away from the wall).</summary>
    public readonly record struct Wall(bool OnMesh, double X, double Y, double Z, double Distance, bool Hit, double HitX, double HitY, double HitZ,
                                       double NormalX, double NormalY);

    /// <summary>
    /// The wall nearest (x, y) on the floor near z, within <paramref name="max"/>.  Snaps to the nearest polygon; off
    /// the mesh when there is none or it is more than <see cref="OnMeshTolerance"/> away across (inside a building).
    /// </summary>
    public static Wall Probe(DtNavMeshQuery q, IDtQueryFilter filter, double x, double y, double z, double max)
    {
        var at = new RcVec3f((float)x, (float)(double.IsNaN(z) ? 0 : z), (float)y);
        var ext = double.IsNaN(z) ? new RcVec3f(0.5f, 1000f, 0.5f) : ProbeExtents;
        q.FindNearestPoly(at, ext, filter, out var r, out var pt, out _);
        if (r == 0)
            return new Wall(false, x, y, z, 0, false, 0, 0, 0, 0, 0);
        var off = Math.Sqrt((pt.X - x) * (pt.X - x) + (pt.Z - y) * (pt.Z - y));
        if (off > OnMeshTolerance)
            return new Wall(false, pt.X, pt.Z, pt.Y, 0, false, 0, 0, 0, 0, 0);
        var st = q.FindDistanceToWall(r, pt, (float)max, filter, out var d, out var hp, out var hn);
        if (st.Failed())
            return new Wall(false, pt.X, pt.Z, pt.Y, 0, false, 0, 0, 0, 0, 0);
        if (d >= max)
            return new Wall(true, pt.X, pt.Z, pt.Y, max, false, 0, 0, 0, 0, 0);
        double ex = pt.X - hp.X, ey = pt.Z - hp.Z, el = Math.Sqrt(ex * ex + ey * ey);
        double nx = 0, ny = 0;
        if (el > 1e-3)
        {
            nx = ex / el;
            ny = ey / el;
        }
        else
        {
            var nl = Math.Sqrt(hn.X * hn.X + hn.Z * hn.Z);
            if (nl > 1e-3)
            {
                nx = hn.X / nl;
                ny = hn.Z / nl;
            }
        }

        return new Wall(true, pt.X, pt.Z, pt.Y, d, true, hp.X, hp.Z, hp.Y, nx, ny);
    }

    private sealed class Scan
    {
        public readonly List<(double T, Wall W)> Samples = new();
        public double Min = double.PositiveInfinity;
        public int Worst = -1;
    }

    /// <summary>What <see cref="Apply"/> did: corners moved or inserted, and the legs' least clearance after (NaN = none judged).</summary>
    public readonly record struct Report(int Bends, double MinClearance);

    public Report Apply(List<(double X, double Y, double Z)> corners)
    {
        if (_clearance <= 0 || corners.Count < 2)
            return new Report(0, double.NaN);

        var changes = 0;
        var original = new HashSet<(double X, double Y, double Z)>(corners);
        var added = _added;
        added.Clear();
        for (var round = 0; round < Rounds && changes < MaxChanges; round++)
        {
            var changed = false;
            for (var k = 1; k < corners.Count - 1 && changes < MaxChanges; k++)
            {
                Load(corners, k - 1, k + 1);
                var w = Probe(_query(), _filter, corners[k].X, corners[k].Y, corners[k].Z, _clearance + Slack);
                if (w.OnMesh && w.Hit && w.Distance < _clearance - Slack && TryPushCorner(corners, k, w))
                {
                    changes++;
                    changed = true;
                }
            }

            for (var i = 1; i < corners.Count && changes < MaxChanges; i++)
            {
                Load(corners, i - 1, i);
                var near = NearFlags(corners, i - 1, i);
                var scan = ScanLeg(corners[i - 1], corners[i], near.A, near.B, _clearance + Slack);
                if (scan.Worst < 0 || scan.Min >= _clearance - Slack)
                    continue;

                var worst = scan.Samples[scan.Worst];
                if (!worst.W.Hit)
                    continue;

                var len = Flat(corners[i - 1], corners[i]);
                var nearA = worst.T * len;
                var nearB = (1 - worst.T) * len;
                if (i - 1 > 0 && nearA <= MoveNear && TryMove(corners, i - 1, worst.W))
                {
                    changes++;
                    changed = true;
                    continue;
                }

                if (i < corners.Count - 1 && nearB <= MoveNear && TryMove(corners, i, worst.W))
                {
                    changes++;
                    changed = true;
                    continue;
                }

                var inserted = TryInsert(corners, i, scan);
                if (inserted > 0)
                {
                    for (var k = 0; k < inserted; k++)
                        added.Add(corners[i + k]);
                    changes += inserted;
                    changed = true;
                    i += inserted;
                }
            }

            if (!changed)
                break;
        }

        // Inserted corners the clearance doesn't need (a later bend made them redundant) go again.
        for (var k = 1; k < corners.Count - 1; k++)
        {
            if (!added.Contains(corners[k]))
                continue;
            Load(corners, k - 1, k + 1);
            var a = corners[k - 1];
            var b = corners[k + 1];
            var with = new List<(double X, double Y, double Z)> { a, corners[k], b };
            var without = new List<(double X, double Y, double Z)> { a, b };
            if (!Walkable(a, b) || !IsLegal(with, without))
                continue;
            if (LegsMin(without) >= Math.Min(LegsMin(with), _clearance - Slack))
            {
                corners.RemoveAt(k);
                k = Math.Max(0, k - 2);
            }
        }

        var min = double.PositiveInfinity;
        for (var i = 1; i < corners.Count; i++)
        {
            Load(corners, i - 1, i);
            var near = NearFlags(corners, i - 1, i);
            var scan = ScanLeg(corners[i - 1], corners[i], near.A, near.B, _clearance + 1.0);
            min = Math.Min(min, scan.Min);
        }

        return new Report(corners.Count(c => !original.Contains(c)), double.IsInfinity(min) ? double.NaN : min);
    }

    private (bool A, bool B) NearFlags(List<(double X, double Y, double Z)> c, int a, int b) => (NearWall(c[a]), NearWall(c[b]));

    private bool NearWall((double X, double Y, double Z) p)
    {
        var w = Probe(_query(), _filter, p.X, p.Y, p.Z, _clearance);
        return !w.OnMesh || w.Distance < _clearance - Slack;
    }

    private void Load(List<(double X, double Y, double Z)> c, int from, int to)
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        for (var i = Math.Max(0, from); i <= Math.Min(c.Count - 1, to); i++)
        {
            x0 = Math.Min(x0, c[i].X);
            y0 = Math.Min(y0, c[i].Y);
            x1 = Math.Max(x1, c[i].X);
            y1 = Math.Max(y1, c[i].Y);
        }

        _load(x0, y0, x1, y1);
    }

    /// <summary>
    /// Samples a leg every <see cref="Step"/> m, its ends included; the stretch within the clearance (plus half a
    /// metre) of an end that is itself near a wall is left out.  Samples off the mesh are skipped.
    /// </summary>
    private Scan ScanLeg((double X, double Y, double Z) a, (double X, double Y, double Z) b, bool aNear, bool bNear, double max)
    {
        var s = new Scan();
        var q = _query();
        var len = Flat(a, b);
        var n = Math.Max(1, (int)Math.Ceiling(len / Step));
        var skip = _clearance + 0.5;
        for (var k = 0; k <= n; k++)
        {
            var t = (double)k / n;
            if ((aNear && t * len < skip) || (bNear && (1 - t) * len < skip))
                continue;
            var z = double.IsNaN(a.Z) || double.IsNaN(b.Z) ? (double.IsNaN(a.Z) ? b.Z : a.Z) : a.Z + (b.Z - a.Z) * t;
            var w = Probe(q, _filter, a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, z, max);
            if (!w.OnMesh)
                continue;
            s.Samples.Add((t, w));
            if (w.Distance < s.Min)
            {
                s.Min = w.Distance;
                s.Worst = s.Samples.Count - 1;
            }
        }

        return s;
    }

    private double LegsMin(List<(double X, double Y, double Z)> pts)
    {
        var min = double.PositiveInfinity;
        for (var i = 1; i < pts.Count; i++)
        {
            var aNear = i - 1 == 0 ? NearWall(pts[0]) : NearWall(pts[i - 1]);
            var bNear = NearWall(pts[i]);
            min = Math.Min(min, ScanLeg(pts[i - 1], pts[i], aNear, bNear, _clearance + Slack).Min);
        }

        return min;
    }

    /// <summary>
    /// Interior corner <paramref name="k"/>, itself near a wall (RynthNav's push along the turn's bisector failed or fell
    /// short), pushed out along the wall's normal: kept when it ends clearer and its legs no worse.
    /// </summary>
    private bool TryPushCorner(List<(double X, double Y, double Z)> c, int k, Wall w)
    {
        var p = c[k];
        var before = new List<(double X, double Y, double Z)> { c[k - 1], p, c[k + 1] };
        var beforeMin = double.NaN;
        foreach (var f in new[] { 1.0, 0.75, 0.5 })
        {
            if (!Pushed(w, f, out var moved))
                continue;
            var after = new List<(double X, double Y, double Z)> { c[k - 1], moved, c[k + 1] };
            if (!Walkable(c[k - 1], moved) || !Walkable(moved, c[k + 1]) || !IsLegal(before, after))
                continue;
            var nw = Probe(_query(), _filter, moved.X, moved.Y, moved.Z, _clearance + Slack);
            if (!nw.OnMesh || nw.Distance <= w.Distance + Better)
                continue;
            if (double.IsNaN(beforeMin))
                beforeMin = LegsMin(before);
            if (LegsMin(after) < Math.Min(beforeMin, _clearance - Slack) - 0.01)
                continue;
            Replace(c, k, moved);
            return true;
        }

        return false;
    }

    /// <summary>A moved corner stays removable (<see cref="Apply"/>'s last pass) when it was an inserted one.</summary>
    private void Replace(List<(double X, double Y, double Z)> c, int k, (double X, double Y, double Z) moved)
    {
        if (_added.Remove(c[k]))
            _added.Add(moved);
        c[k] = moved;
    }

    /// <summary>Moves interior corner <paramref name="k"/> out along the wall's normal at a sample next to it.</summary>
    private bool TryMove(List<(double X, double Y, double Z)> c, int k, Wall w)
    {
        var p = c[k];
        var push = _clearance - w.Distance + Slack;
        foreach (var f in new[] { 1.0, 0.66, 0.33 })
        {
            if (!Ground(p.X + w.NormalX * push * f, p.Y + w.NormalY * push * f, p.Z, out var moved))
                continue;
            var before = new List<(double X, double Y, double Z)> { c[k - 1], p, c[k + 1] };
            var after = new List<(double X, double Y, double Z)> { c[k - 1], moved, c[k + 1] };
            if (!Walkable(c[k - 1], moved) || !Walkable(moved, c[k + 1]) || !IsLegal(before, after))
                continue;
            if (LegsMin(after) <= LegsMin(before) + Better)
                continue;
            Replace(c, k, moved);
            return true;
        }

        return false;
    }

    /// <summary>Inserts one corner at the worst sample of leg i-1 to i (two at the ends of a long grazing stretch).  Returns how many.</summary>
    private int TryInsert(List<(double X, double Y, double Z)> c, int i, Scan scan)
    {
        if (c.Count >= MaxCorners)
            return 0;
        var a = c[i - 1];
        var b = c[i];
        var oldMin = scan.Min;
        var len = Flat(a, b);

        var lo = scan.Worst;
        var hi = scan.Worst;
        while (lo > 0 && scan.Samples[lo - 1].W.Distance < _clearance - Slack && scan.Samples[lo - 1].W.Hit)
            lo--;
        while (hi < scan.Samples.Count - 1 && scan.Samples[hi + 1].W.Distance < _clearance - Slack && scan.Samples[hi + 1].W.Hit)
            hi++;

        if ((scan.Samples[hi].T - scan.Samples[lo].T) * len >= LongRun && c.Count + 2 <= MaxCorners)
        {
            foreach (var f in new[] { 1.0, 0.75, 0.5 })
            {
                if (!Pushed(scan.Samples[lo].W, f, out var p0) || !Pushed(scan.Samples[hi].W, f, out var p1))
                    continue;
                var pts = new List<(double X, double Y, double Z)> { a, p0, p1, b };
                if (Accept(a, b, pts, oldMin))
                {
                    c.Insert(i, p1);
                    c.Insert(i, p0);
                    return 2;
                }
            }
        }

        foreach (var f in new[] { 1.0, 0.75, 0.5 })
        {
            if (!Pushed(scan.Samples[scan.Worst].W, f, out var p))
                continue;
            var pts = new List<(double X, double Y, double Z)> { a, p, b };
            if (Accept(a, b, pts, oldMin))
            {
                c.Insert(i, p);
                return 1;
            }
        }

        return 0;
    }

    private bool Accept((double X, double Y, double Z) a, (double X, double Y, double Z) b, List<(double X, double Y, double Z)> pts, double oldMin)
    {
        for (var k = 1; k < pts.Count; k++)
            if (!Walkable(pts[k - 1], pts[k]))
                return false;
        if (!IsLegal(new List<(double X, double Y, double Z)> { a, b }, pts))
            return false;
        return LegsMin(pts) > oldMin + Better;
    }

    /// <summary>The wall's point pushed out along its normal to <paramref name="f"/> of the clearance (never less than where the sample was), on the mesh.</summary>
    private bool Pushed(Wall w, double f, out (double X, double Y, double Z) p)
    {
        p = default;
        if (!w.Hit || (w.NormalX == 0 && w.NormalY == 0))
            return false;
        var d = Math.Max(_clearance * f, w.Distance + Better * 2);
        return Ground(w.HitX + w.NormalX * d, w.HitY + w.NormalY * d, w.Z, out p);
    }

    /// <summary>(x, y) inside a polygon near z (not merely near one): its height.</summary>
    private bool Ground(double x, double y, double z, out (double X, double Y, double Z) p)
    {
        p = default;
        _query().FindNearestPoly(new RcVec3f((float)x, (float)(double.IsNaN(z) ? 0 : z), (float)y), ProbeExtents, _filter, out var r, out var pt, out _);
        if (r == 0 || Math.Abs(pt.X - x) > 0.05 || Math.Abs(pt.Z - y) > 0.05)
            return false;
        p = (x, y, pt.Y);
        return true;
    }

    private bool IsLegal(List<(double X, double Y, double Z)> before, List<(double X, double Y, double Z)> after) =>
        Legal == null || Legal(before.Select(p => (p.X, p.Y)).ToList(), after.Select(p => (p.X, p.Y)).ToList());

    /// <summary>A mesh raycast from a reaches b, and every metre between is on the mesh near the leg's height.</summary>
    private bool Walkable((double X, double Y, double Z) a, (double X, double Y, double Z) b)
    {
        var q = _query();
        q.FindNearestPoly(new RcVec3f((float)a.X, (float)a.Z, (float)a.Y), ProbeExtents, _filter, out var ra, out var pa, out _);
        if (ra == 0)
            return false;
        Span<long> visited = stackalloc long[64];
        var st = q.Raycast(ra, pa, new RcVec3f((float)b.X, (float)b.Z, (float)b.Y), _filter, out var t, out _, visited, out _, visited.Length);
        if (st.Failed() || t < 1f)
            return false;
        var len = Flat(a, b);
        var n = Math.Max(1, (int)Math.Ceiling(len));
        for (var k = 1; k < n; k++)
        {
            var f = (double)k / n;
            double x = a.X + (b.X - a.X) * f, y = a.Y + (b.Y - a.Y) * f, z = a.Z + (b.Z - a.Z) * f;
            q.FindNearestPoly(new RcVec3f((float)x, (float)z, (float)y), OnMeshExtents, _filter, out var r, out var np, out _);
            if (r == 0 || Math.Abs(np.X - x) >= 0.05 || Math.Abs(np.Z - y) >= 0.05)
                return false;
        }

        return true;
    }

    private static double Flat((double X, double Y, double Z) a, (double X, double Y, double Z) b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}
