using DotRecast.Core.Numerics;
using DotRecast.Detour;
using RynthNav.Routing;

namespace RedoxExtensions.Nav.Backend;

/// <summary>
/// An overlay avoid polygon in world units (x east, y north), counter-clockwise.  <see cref="Touches"/> is the
/// filter test of Acquisition 9.2 (a navmesh polygon with its middle or a corner inside; a big polygon that only
/// straddles it is kept, and the path is bent round it afterwards); <see cref="Bend"/> takes a path round it.
/// </summary>
internal sealed class KeepOutPolygon
{
    public const double Margin = PortalAvoid.SteerMargin + 0.5;
    private const double ZSlack = 0.5;
    private const double MaxMiter = 3.0;

    private readonly double[] _xs, _ys, _ox, _oy;
    private readonly double _minX, _maxX, _minY, _maxY;

    public KeepOutPolygon(string id, IReadOnlyList<(double X, double Y)> points, (double Min, double Max)? zRange)
    {
        Id = id;
        ZRange = zRange;
        var pts = points.ToList();
        if (SignedArea(pts) < 0)
            pts.Reverse();
        _xs = pts.Select(p => p.X).ToArray();
        _ys = pts.Select(p => p.Y).ToArray();
        _minX = _xs.Min();
        _maxX = _xs.Max();
        _minY = _ys.Min();
        _maxY = _ys.Max();
        (_ox, _oy) = Inflate(_xs, _ys, Margin);
    }

    public static KeepOutPolygon From(AvoidArea area) => new(area.Id, area.Polygon!, area.ZRange);

    public string Id { get; }

    public (double Min, double Max)? ZRange { get; }

    public int Count => _xs.Length;

    public bool AtHeight(double z) =>
        ZRange is not { } r || double.IsNaN(z) || (z >= r.Min - ZSlack && z <= r.Max + ZSlack);

    public bool Spans(double zLo, double zHi) =>
        ZRange is not { } r || (zLo <= r.Max + ZSlack && zHi >= r.Min - ZSlack);

    public bool Contains(double x, double y) =>
        x >= _minX && x <= _maxX && y >= _minY && y <= _maxY && PointIn(x, y, _xs, _ys);

    public bool Crosses(double ax, double ay, double bx, double by)
    {
        if (Math.Max(ax, bx) < _minX || Math.Min(ax, bx) > _maxX || Math.Max(ay, by) < _minY || Math.Min(ay, by) > _maxY)
            return false;
        for (int i = 0, j = _xs.Length - 1; i < _xs.Length; j = i++)
            if (SegmentsCross(ax, ay, bx, by, _xs[j], _ys[j], _xs[i], _ys[i], out _))
                return true;
        return Contains((ax + bx) / 2, (ay + by) / 2);
    }

    public bool Touches(ReadOnlySpan<double> xs, ReadOnlySpan<double> ys)
    {
        if (xs.Length < 3)
            return false;
        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue, mx = 0, my = 0;
        for (var i = 0; i < xs.Length; i++)
        {
            minX = Math.Min(minX, xs[i]);
            maxX = Math.Max(maxX, xs[i]);
            minY = Math.Min(minY, ys[i]);
            maxY = Math.Max(maxY, ys[i]);
            mx += xs[i];
            my += ys[i];
        }

        if (maxX < _minX || minX > _maxX || maxY < _minY || minY > _maxY)
            return false;
        if (Contains(mx / xs.Length, my / ys.Length))
            return true;
        for (var i = 0; i < xs.Length; i++)
            if (Contains(xs[i], ys[i]))
                return true;
        return false;
    }

    /// <summary>
    /// <paramref name="path"/> with corners added beside this polygon (its outline pushed out by <see cref="Margin"/>,
    /// pulled tight, the shorter way round first) wherever a leg crosses it, as <see cref="PortalAvoid.Bend"/> does for
    /// a circle.  A way round is taken only when <paramref name="good"/> passes it (corners and legs on the mesh).  Legs
    /// that start or end inside, or lie at another height (<paramref name="zAt"/>), are left alone.
    /// </summary>
    public static List<(double X, double Y)> Bend(IReadOnlyList<(double X, double Y)> path, IReadOnlyList<KeepOutPolygon> areas,
                                                  Func<(double X, double Y), List<(double X, double Y)>, (double X, double Y), bool> good,
                                                  Func<double, double, double> zAt, int maxInserts = 12)
    {
        var pts = new List<(double X, double Y)>(path);
        if (areas.Count == 0 || pts.Count < 2)
            return pts;
        var tried = new HashSet<(int, int)>();
        for (var pass = 0; pass < maxInserts; pass++)
        {
            var changed = false;
            for (var i = 1; i < pts.Count && !changed; i++)
            {
                var a = pts[i - 1];
                var b = pts[i];
                for (var k = 0; k < areas.Count; k++)
                {
                    var area = areas[k];
                    if (!area.AtHeight(zAt(a.X, a.Y)) && !area.AtHeight(zAt(b.X, b.Y)))
                        continue;
                    if (area.Contains(a.X, a.Y) || area.Contains(b.X, b.Y) || !area.Crosses(a.X, a.Y, b.X, b.Y))
                        continue;
                    var key = (HashCode.Combine(Math.Round(a.X, 2), Math.Round(a.Y, 2), Math.Round(b.X, 2), Math.Round(b.Y, 2)), k);
                    if (tried.Contains(key))
                        continue;
                    var pick = area.WaysRound(a, b).FirstOrDefault(w => good(a, w, b));
                    if (pick == null)
                    {
                        tried.Add(key);
                        continue;
                    }

                    pts.InsertRange(i, pick);
                    changed = true;
                    break;
                }
            }

            if (!changed)
                break;
        }

        return pts;
    }

    /// <summary>The corners of the ways from a to b round this polygon, shortest first.</summary>
    public List<List<(double X, double Y)>> WaysRound((double X, double Y) a, (double X, double Y) b)
    {
        var n = _xs.Length;
        int eIn = -1, eOut = -1;
        double tIn = double.MaxValue, tOut = double.MinValue;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            if (!SegmentsCross(a.X, a.Y, b.X, b.Y, _xs[j], _ys[j], _xs[i], _ys[i], out var t))
                continue;
            if (t < tIn)
            {
                tIn = t;
                eIn = j;
            }

            if (t > tOut)
            {
                tOut = t;
                eOut = j;
            }
        }

        var ways = new List<(List<(double X, double Y)> Corners, double Length)>();
        if (eIn < 0)
            return new List<List<(double X, double Y)>>();
        var forward = new List<int>();
        for (int k = 1, c = Math.Max(1, (eOut - eIn + n) % n); k <= c; k++)
            forward.Add((eIn + k) % n);
        var backward = new List<int>();
        for (int k = 0, c = Math.Max(1, (eIn - eOut + n) % n); k < c; k++)
            backward.Add((eIn - k + n) % n);
        foreach (var order in new[] { forward, backward })
        {
            var route = new List<(double X, double Y)> { a };
            route.AddRange(order.Select(v => (_ox[v], _oy[v])));
            route.Add(b);
            var corners = Pull(route);
            if (corners == null)
                continue;
            double len = 0;
            var prev = a;
            foreach (var c in corners.Append(b))
            {
                len += Math.Sqrt((c.X - prev.X) * (c.X - prev.X) + (c.Y - prev.Y) * (c.Y - prev.Y));
                prev = c;
            }

            ways.Add((corners, len));
        }

        return ways.OrderBy(w => w.Length).Select(w => w.Corners).ToList();
    }

    private List<(double X, double Y)>? Pull(List<(double X, double Y)> route)
    {
        foreach (var p in route)
            if (Contains(p.X, p.Y))
                return null;
        var corners = new List<(double X, double Y)>();
        var cur = 0;
        var last = route.Count - 1;
        while (cur < last)
        {
            var j = last;
            while (j > cur + 1 && Crosses(route[cur].X, route[cur].Y, route[j].X, route[j].Y))
                j--;
            if (Crosses(route[cur].X, route[cur].Y, route[j].X, route[j].Y))
                return null;
            if (j < last)
                corners.Add(route[j]);
            cur = j;
        }

        return corners;
    }

    private static double SignedArea(IReadOnlyList<(double X, double Y)> p)
    {
        double s = 0;
        for (int i = 0, j = p.Count - 1; i < p.Count; j = i++)
            s += p[j].X * p[i].Y - p[i].X * p[j].Y;
        return s / 2;
    }

    private static (double[] X, double[] Y) Inflate(double[] xs, double[] ys, double margin)
    {
        var n = xs.Length;
        var ox = new double[n];
        var oy = new double[n];
        for (var i = 0; i < n; i++)
        {
            int p = (i - 1 + n) % n, q = (i + 1) % n;
            var (n1x, n1y) = OutNormal(xs[p], ys[p], xs[i], ys[i]);
            var (n2x, n2y) = OutNormal(xs[i], ys[i], xs[q], ys[q]);
            double bx = n1x + n2x, by = n1y + n2y, bl = Math.Sqrt(bx * bx + by * by);
            if (bl < 1e-9)
            {
                bx = n1x;
                by = n1y;
                bl = 1;
            }

            bx /= bl;
            by /= bl;
            var miter = Math.Min(MaxMiter, 1.0 / Math.Max(1e-6, bx * n1x + by * n1y));
            ox[i] = xs[i] + bx * margin * miter;
            oy[i] = ys[i] + by * margin * miter;
        }

        return (ox, oy);
    }

    private static (double X, double Y) OutNormal(double ax, double ay, double bx, double by)
    {
        double dx = bx - ax, dy = by - ay, l = Math.Sqrt(dx * dx + dy * dy);
        return l < 1e-9 ? (0, 0) : (dy / l, -dx / l);
    }

    private static bool PointIn(double x, double y, ReadOnlySpan<double> xs, ReadOnlySpan<double> ys)
    {
        var inside = false;
        for (int i = 0, j = xs.Length - 1; i < xs.Length; j = i++)
            if ((ys[i] > y) != (ys[j] > y) && x < (xs[j] - xs[i]) * (y - ys[i]) / (ys[j] - ys[i]) + xs[i])
                inside = !inside;
        return inside;
    }

    private static bool SegmentsCross(double ax, double ay, double bx, double by, double cx, double cy, double dx, double dy, out double t)
    {
        t = 0;
        double rx = bx - ax, ry = by - ay, sx = dx - cx, sy = dy - cy;
        var den = rx * sy - ry * sx;
        if (Math.Abs(den) < 1e-12)
            return false;
        double qx = cx - ax, qy = cy - ay;
        t = (qx * sy - qy * sx) / den;
        var u = (qx * ry - qy * rx) / den;
        return t >= 0 && t <= 1 && u >= 0 && u <= 1;
    }
}

/// <summary>
/// Detour's default filter minus every polygon that reaches into a hard circle (<see cref="PortalAvoid.Touches"/>, as
/// <see cref="AvoidFilter"/>) or a hard avoid polygon (<see cref="KeepOutPolygon.Touches"/>, within its height range).
/// The start's and the goal's polygons are always allowed.
/// </summary>
internal sealed class KeepOutFilter : IDtQueryFilter
{
    private readonly DtQueryDefaultFilter _inner = new();
    private readonly PortalAvoid? _circles;
    private readonly IReadOnlyList<KeepOutPolygon> _areas;
    private readonly double[] _xs = new double[8], _ys = new double[8];
    public long AllowA, AllowB;

    /// <summary>
    /// Ground to keep off (a building's outline), tested at a polygon's middle only, as the vendored AreaFilter does (a
    /// polygon with just a corner inside is kept: big open-ground polygons reach under eaves).  The start's and the goal's
    /// polygons are always allowed.
    /// </summary>
    public Func<double, double, bool>? Building;

    public KeepOutFilter(PortalAvoid? circles, IReadOnlyList<KeepOutPolygon> areas)
    {
        _circles = circles;
        _areas = areas;
    }

    public KeepOutFilter WithoutCircles() => new(null, _areas) { Building = Building, AllowA = AllowA, AllowB = AllowB };

    public bool PassFilter(long refs, DtMeshTile tile, DtPoly poly)
    {
        if (!_inner.PassFilter(refs, tile, poly))
            return false;
        if (refs == AllowA || refs == AllowB)
            return true;
        var n = Math.Min(poly.vertCount, _xs.Length);
        var v = tile.data.verts;
        if (Building != null && n > 0)
        {
            double mx = 0, my = 0;
            for (var i = 0; i < n; i++)
            {
                var k = poly.verts[i] * 3;
                mx += v[k];
                my += v[k + 2];
            }

            if (Building(mx / n, my / n))
                return false;
        }

        double zLo = double.MaxValue, zHi = double.MinValue;
        for (var i = 0; i < n; i++)
        {
            var k = poly.verts[i] * 3;
            _xs[i] = v[k];
            _ys[i] = v[k + 2];
            zLo = Math.Min(zLo, v[k + 1]);
            zHi = Math.Max(zHi, v[k + 1]);
        }

        if (_circles is { Count: > 0 } && _circles.Touches(_xs.AsSpan(0, n), _ys.AsSpan(0, n)))
            return false;
        foreach (var area in _areas)
            if (area.Spans(zLo, zHi) && area.Touches(_xs.AsSpan(0, n), _ys.AsSpan(0, n)))
                return false;
        return true;
    }

    public float GetCost(RcVec3f pa, RcVec3f pb, long prevRef, DtMeshTile prevTile, DtPoly prevPoly,
                         long curRef, DtMeshTile curTile, DtPoly curPoly, long nextRef, DtMeshTile nextTile, DtPoly nextPoly)
        => _inner.GetCost(pa, pb, prevRef, prevTile, prevPoly, curRef, curTile, curPoly, nextRef, nextTile, nextPoly);
}
