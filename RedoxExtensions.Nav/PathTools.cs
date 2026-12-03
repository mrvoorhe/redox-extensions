using RynthNav.Routing;

namespace RedoxExtensions.Nav;

public static class PathTools
{
    public static int Advance(IReadOnlyList<PathCorner> path, int idx, WorldPoint at, double cornerReach,
                              double arrival, double lookahead, Func<WorldPoint, WorldPoint, bool>? clear)
    {
        while (idx < path.Count)
        {
            var last = idx >= path.Count - 1;
            var d = at.FlatDistanceTo(path[idx].At);
            if (d < (last ? arrival : cornerReach))
            {
                idx++;
                continue;
            }

            if (!last && clear != null && d < lookahead && clear(at, path[idx + 1].At))
            {
                idx++;
                continue;
            }

            break;
        }

        return idx;
    }

    public static double Remaining(IReadOnlyList<PathCorner> path, int idx, WorldPoint at)
    {
        if (path.Count == 0 || idx >= path.Count)
            return 0;
        idx = Math.Max(idx, 0);
        var total = at.FlatDistanceTo(path[idx].At);
        for (var i = idx + 1; i < path.Count; i++)
            total += path[i - 1].At.FlatDistanceTo(path[i].At);
        return total;
    }

    public static (int Leg, double CrossTrack, double Along) Project(IReadOnlyList<PathCorner> path, WorldPoint at)
    {
        if (path.Count < 2)
            return (0, path.Count == 1 ? at.FlatDistanceTo(path[0].At) : 0, 0);

        var best = (Leg: 0, Cross: double.MaxValue, Along: 0.0);
        var walked = 0.0;
        for (var i = 1; i < path.Count; i++)
        {
            var a = path[i - 1].At;
            var b = path[i].At;
            var dx = b.X - a.X;
            var dy = b.Y - a.Y;
            var len2 = dx * dx + dy * dy;
            var len = Math.Sqrt(len2);
            var t = len2 < 1e-12 ? 0 : Math.Clamp(((at.X - a.X) * dx + (at.Y - a.Y) * dy) / len2, 0, 1);
            var cross = Math.Sqrt(Math.Pow(a.X + t * dx - at.X, 2) + Math.Pow(a.Y + t * dy - at.Y, 2));
            if (cross < best.Cross)
                best = (i - 1, cross, walked + t * len);
            walked += len;
        }

        return (best.Leg, best.Cross, best.Along);
    }

    public static List<WorldPoint> Densify(IPathPlanner planner, IReadOnlyList<PathCorner> path, double spacing,
                                           double nearWallSpacing, double nearWallMeters)
    {
        var result = new List<WorldPoint>();
        if (path.Count == 0)
            return result;

        result.Add(path[0].At);
        for (var i = 1; i < path.Count; i++)
        {
            var a = path[i - 1].At;
            var b = path[i].At;
            var length = a.FlatDistanceTo(b);
            var cursor = 0.0;
            while (cursor < length)
            {
                var t = cursor / length;
                var p = new WorldPoint(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t,
                    double.IsNaN(a.Z) || double.IsNaN(b.Z) ? double.NaN : a.Z + (b.Z - a.Z) * t);
                var near = planner.TrySnap(p, 1.0, out var ground) && planner.WallDistance(ground, nearWallMeters) < nearWallMeters;
                var step = near ? nearWallSpacing : spacing;
                cursor += step;
                if (cursor >= length)
                    break;
                var q = cursor / length;
                result.Add(new WorldPoint(a.X + (b.X - a.X) * q, a.Y + (b.Y - a.Y) * q,
                    double.IsNaN(a.Z) || double.IsNaN(b.Z) ? double.NaN : a.Z + (b.Z - a.Z) * q));
            }

            result.Add(b);
        }

        return result;
    }

    public static double UnstickHeading(double headingDeg, int side, Func<double, bool> open) =>
        WalkSteer.UnstickHeading(headingDeg, side, open);
}
