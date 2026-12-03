using System;
using System.Collections.Generic;
using System.Linq;

using RedoxExtensions.AgentCli.NavEmit;
using RedoxExtensions.Nav;

namespace RedoxExtensions.Tests.NavEmit;

internal sealed class FakeMeshProbe : IMeshProbe
{
    public const double Base = 10000;

    public (double X0, double Y0, double X1, double Y1) Walkable { get; set; } = (Base - 500, Base - 500, Base + 500, Base + 500);

    public List<(double X0, double Y0, double X1, double Y1)> Boxes { get; } = new();

    public List<(double X, double Y, double R)> Circles { get; } = new();

    public List<MapPortal> Portals { get; } = new();

    public Func<WorldPoint, double[]> Floors { get; set; } = _ => new[] { 0.0 };

    public Func<WorldPoint, TileKind> Tiles { get; set; } = _ => TileKind.Walkable;

    public Func<WorldPoint, WorldPoint, PathOptions, PathResult>? Planner { get; set; }

    public List<PathOptions> Requests { get; } = new();

    public static WorldPoint P(double x, double y, double z = 0) => new(Base + x, Base + y, z);

    public bool IsWalkable(double x, double y)
    {
        if (x < Walkable.X0 || x > Walkable.X1 || y < Walkable.Y0 || y > Walkable.Y1)
            return false;
        if (Boxes.Any(b => x >= b.X0 && x <= b.X1 && y >= b.Y0 && y <= b.Y1))
            return false;
        return !Circles.Any(c => Math.Sqrt((x - c.X) * (x - c.X) + (y - c.Y) * (y - c.Y)) <= c.R);
    }

    public bool Snap(WorldPoint p, double reach, out WorldPoint ground)
    {
        ground = p;
        if (!IsWalkable(p.X, p.Y))
            return false;
        ground = p with { Z = Floors(p).FirstOrDefault() };
        return true;
    }

    public double Clearance(WorldPoint p, double max)
    {
        if (!IsWalkable(p.X, p.Y))
            return 0;
        var d = new[] { p.X - Walkable.X0, Walkable.X1 - p.X, p.Y - Walkable.Y0, Walkable.Y1 - p.Y }.Min();
        foreach (var b in Boxes)
        {
            var dx = Math.Max(Math.Max(b.X0 - p.X, 0), p.X - b.X1);
            var dy = Math.Max(Math.Max(b.Y0 - p.Y, 0), p.Y - b.Y1);
            d = Math.Min(d, Math.Sqrt(dx * dx + dy * dy));
        }

        foreach (var c in Circles)
            d = Math.Min(d, Math.Sqrt((p.X - c.X) * (p.X - c.X) + (p.Y - c.Y) * (p.Y - c.Y)) - c.R);
        return Math.Min(d, max);
    }

    public RayResult Raycast(WorldPoint a, WorldPoint b)
    {
        var len = a.FlatDistanceTo(b);
        var n = Math.Max(1, (int)(len / 0.05));
        for (var k = 0; k <= n; k++)
        {
            var t = (double)k / n;
            if (!IsWalkable(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t))
                return new RayResult(Math.Max(0, (double)(k - 1) / n), a, 0, 0);
        }

        return new RayResult(1, b, 0, 0);
    }

    public double HeightAt(WorldPoint p, double hintZ)
    {
        var floors = Floors(p);
        if (floors.Length == 0)
            return double.NaN;
        return double.IsNaN(hintZ) ? floors[0] : floors.OrderBy(f => Math.Abs(f - hintZ)).First();
    }

    public TileKind TileKindAt(WorldPoint p) => Tiles(p);

    public IReadOnlyList<MapPortal> PortalsNear(WorldPoint p, double radius) =>
        Portals.Where(x => x.At.FlatDistanceTo(p) <= radius).ToList();

    public PathResult FindPath(WorldPoint a, WorldPoint b, PathOptions options)
    {
        Requests.Add(options);
        if (Planner != null)
            return Planner(a, b, options);
        return Straight(a, b);
    }

    public static PathResult Straight(WorldPoint a, WorldPoint b, params WorldPoint[] through)
    {
        var points = new[] { a }.Concat(through).Append(b).ToList();
        var corners = points.Select((p, i) => new PathCorner(p, i == 0 ? LegKind.Start : LegKind.Mesh, i == 0 ? CornerKind.Start : i == points.Count - 1 ? CornerKind.Goal : CornerKind.Turn)).ToList();
        var length = Geo.Length(points);
        return new PathResult { Status = PathStatus.Ok, Corners = corners, Length2D = length, Length3D = length, StraightDistance = a.FlatDistanceTo(b), Mode = "direct" };
    }

    public static MapPortal Portal(double x, double y, string name = "Portal to Arwic") =>
        new(P(x, y), null, name, null, 0, 999, "base", null);
}
