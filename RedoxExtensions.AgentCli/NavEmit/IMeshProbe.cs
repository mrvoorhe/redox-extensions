#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli.NavEmit;

internal interface IMeshProbe
{
    bool Snap(WorldPoint p, double reach, out WorldPoint ground);

    double Clearance(WorldPoint p, double max);

    RayResult Raycast(WorldPoint a, WorldPoint b);

    double HeightAt(WorldPoint p, double hintZ);

    TileKind TileKindAt(WorldPoint p);

    IReadOnlyList<MapPortal> PortalsNear(WorldPoint p, double radius);

    PathResult FindPath(WorldPoint a, WorldPoint b, PathOptions options);
}

internal sealed class NavWorldProbe : IMeshProbe
{
    private readonly NavData _data;
    private readonly IPathPlanner _planner;

    public NavWorldProbe(NavData data, IPathPlanner planner)
    {
        _data = data;
        _planner = planner;
    }

    public bool Snap(WorldPoint p, double reach, out WorldPoint ground) => _planner.TrySnap(p, reach, out ground);

    public double Clearance(WorldPoint p, double max) =>
        _planner.TrySnap(p, 1.0, out var ground) ? _planner.WallDistance(ground, max) : 0;

    public RayResult Raycast(WorldPoint a, WorldPoint b) => _planner.Raycast(a, b);

    public double HeightAt(WorldPoint p, double hintZ)
    {
        var floors = _planner.FloorsAt(p.X, p.Y);
        if (floors.Count == 0)
            return double.NaN;
        if (double.IsNaN(hintZ))
            return floors[0];
        var best = floors[0];
        foreach (var f in floors)
            if (Math.Abs(f - hintZ) < Math.Abs(best - hintZ))
                best = f;
        return best;
    }

    public TileKind TileKindAt(WorldPoint p) => _data.GetTileKind(p.Landblock);

    public IReadOnlyList<MapPortal> PortalsNear(WorldPoint p, double radius) => _data.PortalsNear(p, radius).ToList();

    public PathResult FindPath(WorldPoint a, WorldPoint b, PathOptions options) => _planner.FindPath(a, b, options);
}

internal static class Geo
{
    public static double Flat(WorldPoint a, WorldPoint b) => a.FlatDistanceTo(b);

    public static WorldPoint Lerp(WorldPoint a, WorldPoint b, double t) =>
        new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t,
            double.IsNaN(a.Z) || double.IsNaN(b.Z) ? (double.IsNaN(a.Z) ? b.Z : a.Z) : a.Z + (b.Z - a.Z) * t);

    public static double SegDistance(double px, double py, WorldPoint a, WorldPoint b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y, l2 = dx * dx + dy * dy;
        var t = l2 < 1e-12 ? 0 : Math.Clamp(((px - a.X) * dx + (py - a.Y) * dy) / l2, 0, 1);
        return Math.Sqrt(Math.Pow(a.X + t * dx - px, 2) + Math.Pow(a.Y + t * dy - py, 2));
    }

    public static double TurnDegrees(WorldPoint prev, WorldPoint at, WorldPoint next)
    {
        double ax = at.X - prev.X, ay = at.Y - prev.Y, bx = next.X - at.X, by = next.Y - at.Y;
        var la = Math.Sqrt(ax * ax + ay * ay);
        var lb = Math.Sqrt(bx * bx + by * by);
        if (la < 0.05 || lb < 0.05)
            return 0;
        var cos = Math.Clamp((ax * bx + ay * by) / (la * lb), -1, 1);
        return Math.Acos(cos) * 180.0 / Math.PI;
    }

    public static double Length(IReadOnlyList<WorldPoint> pts)
    {
        var total = 0.0;
        for (var i = 1; i < pts.Count; i++)
            total += Flat(pts[i - 1], pts[i]);
        return total;
    }
}
