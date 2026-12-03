#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli.NavEmit;

internal sealed record ShaperOptions
{
    public double DuplicateM { get; init; } = 0.5;
    public double ThinToleranceM { get; init; } = 0.75;
    public double OpenSpacingM { get; init; } = 30;
    public double NearSpacingM { get; init; } = 6;
    public double TightSpacingM { get; init; } = 1.5;
    public double OpenClearM { get; init; } = 4.0;
    public double TightClearM { get; init; } = 1.5;
    public double ArriveM { get; init; } = 1.8;
    public double MinSegClearM { get; init; } = 0.6;
    public double ZRidgeM { get; init; } = 3.0;
    public double ClimbSpacingM { get; init; } = 1.5;
}

internal sealed record ShapedPoint(WorldPoint At, double Clear, IReadOnlyList<string> Flags);

internal sealed class VtNavShaper
{
    private const double CornerTurnDegrees = 20;

    private readonly IMeshProbe _probe;
    private readonly ShaperOptions _o;
    private readonly IReadOnlyList<AvoidCircle> _keepOut;
    private readonly ArrivalModel _arrival;

    public VtNavShaper(IMeshProbe probe, ShaperOptions options, IReadOnlyList<AvoidCircle>? keepOut = null)
    {
        _probe = probe;
        _o = options;
        _keepOut = keepOut ?? Array.Empty<AvoidCircle>();
        _arrival = new ArrivalModel(this, probe, options);
    }

    public double Clearance(WorldPoint p) => _probe.Clearance(p, _o.OpenClearM + 1);

    public bool SegSafe(WorldPoint a, WorldPoint b)
    {
        foreach (var c in _keepOut)
            if (Geo.SegDistance(c.X, c.Y, a, b) < c.Radius)
                return false;
        if (_probe.Raycast(a, b).Fraction < 0.999)
            return false;
        var len = Geo.Flat(a, b);
        var n = (int)Math.Floor(len);
        for (var k = 1; k <= n; k++)
        {
            var p = Geo.Lerp(a, b, k / len);
            if (_probe.Clearance(p, _o.MinSegClearM + 0.5) < _o.MinSegClearM)
                return false;
        }

        return true;
    }

    public List<ShapedPoint> Shape(IReadOnlyList<WorldPoint> raw, bool circular, List<string>? notes = null, double tightHeadM = 0, double tightTailM = 0)
    {
        var pts = Clean(raw);
        if (pts.Count < 2)
            return pts.Select(p => new ShapedPoint(p, Clearance(p), Array.Empty<string>())).ToList();

        pts = Simplify(pts);
        var dense = Densify(pts, tightHeadM, tightTailM);
        var nodes = dense.Select(d => new Working(d.At, d.Flags)).ToList();
        _arrival.Fix(nodes);

        if (circular && nodes.Count > 2 && Geo.Flat(nodes[0].At, nodes[^1].At) < 2.0)
            nodes.RemoveAt(nodes.Count - 1);

        return nodes.Select(n => new ShapedPoint(n.At, Clearance(n.At), n.Flags.Distinct().ToList())).ToList();
    }

    internal sealed class Working
    {
        public Working(WorldPoint at, IEnumerable<string>? flags = null)
        {
            At = at;
            Flags = flags?.ToList() ?? new List<string>();
        }

        public WorldPoint At { get; set; }
        public List<string> Flags { get; }
    }

    private List<WorldPoint> Clean(IReadOnlyList<WorldPoint> raw)
    {
        var pts = new List<WorldPoint>();
        foreach (var p in raw)
        {
            if (double.IsNaN(p.X) || double.IsNaN(p.Y))
                continue;
            if (pts.Count > 0 && Geo.Flat(pts[^1], p) < _o.DuplicateM)
            {
                pts[^1] = p;
                continue;
            }

            pts.Add(p);
        }

        for (var i = 0; i < pts.Count; i++)
        {
            if (!double.IsNaN(pts[i].Z))
                continue;
            var z = double.NaN;
            for (var d = 1; d < pts.Count && double.IsNaN(z); d++)
            {
                if (i - d >= 0 && !double.IsNaN(pts[i - d].Z))
                    z = pts[i - d].Z;
                else if (i + d < pts.Count && !double.IsNaN(pts[i + d].Z))
                    z = pts[i + d].Z;
            }

            pts[i] = pts[i] with { Z = z };
        }

        return pts;
    }

    private List<WorldPoint> Simplify(List<WorldPoint> pts)
    {
        var keep = new bool[pts.Count];
        keep[0] = keep[^1] = true;
        var stack = new Stack<(int, int)>();
        stack.Push((0, pts.Count - 1));
        while (stack.Count > 0)
        {
            var (i, j) = stack.Pop();
            if (j - i < 2)
                continue;
            var far = -1;
            var max = -1.0;
            for (var k = i + 1; k < j; k++)
            {
                var d = Geo.SegDistance(pts[k].X, pts[k].Y, pts[i], pts[j]);
                if (d > max)
                {
                    max = d;
                    far = k;
                }
            }

            if (max > _o.ThinToleranceM || !SegSafe(pts[i], pts[j]))
            {
                keep[far] = true;
                stack.Push((i, far));
                stack.Push((far, j));
            }
        }

        return pts.Where((_, i) => keep[i]).ToList();
    }

    private List<ShapedPoint> Densify(List<WorldPoint> pts, double tightHeadM, double tightTailM)
    {
        var result = new List<ShapedPoint> { new(pts[0], double.NaN, Array.Empty<string>()) };
        var total = Geo.Length(pts);
        var offset = 0.0;
        for (var s = 1; s < pts.Count; s++)
        {
            var a = pts[s - 1];
            var b = pts[s];
            var len = Geo.Flat(a, b);
            var segStart = offset;
            offset += len;
            var count = (int)Math.Floor(len);
            if (count < 2)
            {
                result.Add(new ShapedPoint(b, double.NaN, Array.Empty<string>()));
                continue;
            }

            var at = new double[count + 1];
            var spacing = new double[count + 1];
            var height = new double[count + 1];
            var ridge = new bool[count + 1];
            var zGuess = new bool[count + 1];
            var zLine = new double[count + 1];
            for (var k = 0; k <= count; k++)
            {
                var dist = k == count ? len : k;
                at[k] = dist;
                var p = Geo.Lerp(a, b, dist / len);
                zLine[k] = p.Z;
                height[k] = k == 0 ? a.Z : k == count ? b.Z : _probe.HeightAt(p, p.Z);
                if (k == 0 || k == count)
                {
                    spacing[k] = double.PositiveInfinity;
                    continue;
                }

                var c = _probe.Clearance(p, _o.OpenClearM + 1);
                spacing[k] = c >= _o.OpenClearM ? _o.OpenSpacingM : c >= _o.TightClearM ? _o.NearSpacingM : _o.TightSpacingM;
                if (segStart + dist <= tightHeadM || total - segStart - dist <= tightTailM)
                    spacing[k] = _o.TightSpacingM;
            }

            for (var k = 1; k < count; k++)
            {
                if (double.IsNaN(height[k]))
                {
                    height[k] = zLine[k];
                    zGuess[k] = true;
                }

                if (k >= 2 && Math.Abs(height[k] - height[k - 2]) > 0.5)
                    spacing[k] = Math.Min(spacing[k], _o.ClimbSpacingM);
            }

            for (var k = 1; k < count; k++)
            {
                var dz = Math.Abs(height[k] - zLine[k]);
                if (dz <= _o.ZRidgeM)
                    continue;
                var prev = k > 1 ? Math.Abs(height[k - 1] - zLine[k - 1]) : 0;
                var next = k < count - 1 ? Math.Abs(height[k + 1] - zLine[k + 1]) : 0;
                ridge[k] = dz >= prev && dz >= next;
            }

            var last = 0;
            var allowed = double.PositiveInfinity;

            void Emit(int index)
            {
                var p = Geo.Lerp(a, b, at[index] / len) with { Z = height[index] };
                result.Add(new ShapedPoint(p, double.NaN, zGuess[index] ? new[] { "z_guess" } : Array.Empty<string>()));
                last = index;
                allowed = double.PositiveInfinity;
            }

            for (var k = 1; k < count; k++)
            {
                allowed = Math.Min(allowed, spacing[k]);
                if (at[k] - at[last] > allowed)
                {
                    Emit(k - 1 > last ? k - 1 : k);
                    for (var j = last + 1; j <= k; j++)
                        allowed = Math.Min(allowed, spacing[j]);
                }

                if (ridge[k] && k > last)
                    Emit(k);
            }

            if (at[count] - at[last] > allowed && count - 1 > last)
            {
                var emit = Math.Max(last + 1, count - 1);
                var p = Geo.Lerp(a, b, at[emit] / len) with { Z = height[emit] };
                result.Add(new ShapedPoint(p, double.NaN, zGuess[emit] ? new[] { "z_guess" } : Array.Empty<string>()));
            }

            result.Add(new ShapedPoint(b, double.NaN, Array.Empty<string>()));
        }

        return result;
    }
}

internal sealed class ArrivalModel
{
    private const double MaxShift = 2.0;
    private const double ShiftStep = 0.25;
    private const double TurnDegrees = 20;

    private readonly VtNavShaper _shaper;
    private readonly IMeshProbe _probe;
    private readonly ShaperOptions _o;

    public ArrivalModel(VtNavShaper shaper, IMeshProbe probe, ShaperOptions options)
    {
        _shaper = shaper;
        _probe = probe;
        _o = options;
    }

    public bool ChordOk(WorldPoint prev, WorldPoint node, WorldPoint next)
    {
        var d = Geo.Flat(prev, node);
        var start = d <= _o.ArriveM ? prev : Geo.Lerp(node, prev, _o.ArriveM / d);
        return _shaper.SegSafe(start, next);
    }

    public void Fix(List<VtNavShaper.Working> nodes)
    {
        for (var i = 1; i < nodes.Count - 1; i++)
        {
            var prev = nodes[i - 1].At;
            var at = nodes[i].At;
            var next = nodes[i + 1].At;
            if (Geo.TurnDegrees(prev, at, next) <= TurnDegrees || ChordOk(prev, at, next))
                continue;

            if (TryShift(nodes, i))
                continue;

            var back = Geo.Flat(prev, at);
            var fwd = Geo.Flat(at, next);
            if (back > 2 * _o.TightSpacingM && fwd > 2 * _o.TightSpacingM)
            {
                var pre = Geo.Lerp(at, prev, _o.TightSpacingM / back);
                var post = Geo.Lerp(at, next, _o.TightSpacingM / fwd);
                if (ChordOk(pre, at, post) && ChordOk(at, post, next))
                {
                    nodes.Insert(i + 1, new VtNavShaper.Working(post, new[] { "corner_post" }));
                    nodes.Insert(i, new VtNavShaper.Working(pre, new[] { "corner_pre" }));
                    i += 2;
                    continue;
                }
            }

            nodes[i].Flags.Add("corner_risk");
        }
    }

    private bool TryShift(List<VtNavShaper.Working> nodes, int i)
    {
        var prev = nodes[i - 1].At;
        var at = nodes[i].At;
        var next = nodes[i + 1].At;
        double ux = at.X - prev.X, uy = at.Y - prev.Y, vx = next.X - at.X, vy = next.Y - at.Y;
        var lu = Math.Sqrt(ux * ux + uy * uy);
        var lv = Math.Sqrt(vx * vx + vy * vy);
        if (lu < 1e-6 || lv < 1e-6)
            return false;
        double ox = ux / lu - vx / lv, oy = uy / lu - vy / lv;
        var lo = Math.Sqrt(ox * ox + oy * oy);
        if (lo < 1e-6)
            return false;
        ox /= lo;
        oy /= lo;
        for (var s = ShiftStep; s <= MaxShift + 1e-9; s += ShiftStep)
        {
            var candidate = new WorldPoint(at.X + ox * s, at.Y + oy * s, at.Z);
            if (!_probe.Snap(candidate, 0.3, out var ground) || ground.FlatDistanceTo(candidate) > 0.3)
                continue;
            candidate = candidate with { Z = ground.Z };
            if (_probe.Clearance(candidate, _o.MinSegClearM + 0.5) < _o.MinSegClearM)
                continue;
            if (!_shaper.SegSafe(prev, candidate) || !ChordOk(prev, candidate, next))
                continue;
            nodes[i].At = candidate;
            nodes[i].Flags.Add("corner_moved");
            return true;
        }

        return false;
    }
}
