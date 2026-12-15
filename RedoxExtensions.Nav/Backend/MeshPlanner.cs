using System.Diagnostics;
using System.Runtime.CompilerServices;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using RedoxExtensions.Nav.Compat;
using RynthCore.Plugin.RynthNav;
using RynthNav.Routing;
using NavPathApi = RynthCore.Plugin.Shared.RynthNavPathApiV1;

namespace RedoxExtensions.Nav.Backend;

internal sealed class MeshPlanner : IPathPlanner
{
    private const double AtlasNearMeters = 300.0;
    private const double OwnPortalMeters = 15.0;
    private const double FloorMergeMeters = 0.25;

    private readonly NavData _data;
    private readonly TileMesh _mesh;
    private readonly List<PortalAvoid.Spot> _finderAtlas = new();
    private readonly List<PortalAvoid.Spot> _finderLive = new();
    private readonly DtQueryDefaultFilter _plain = new();
    private List<PortalAvoid.Spot>? _atlasSpots;
    private double _atlasSpotsRadius = double.NaN;
    private TilePathFinder? _finder;
    private readonly ConditionalWeakTable<AvoidArea, KeepOutPolygon> _polygons = new();

    public MeshPlanner(NavData data)
    {
        _data = data;
        _mesh = new TileMesh(data.Location.Dir!);
    }

    public int TilesRead => _mesh.TilesRead + (_finder?.TilesRead ?? 0);

    private sealed class Outcome
    {
        public string Mode = "", Note = "";
        public PathStatus Status;
        public bool Partial, FellBack;
        public List<(double X, double Y, double Z)> Corners = new();
        public int PortalsAvoided, Bent, Pushed, LegBends;
        public double MinClearance = double.NaN;
        public List<string> Through = new();

        public bool Exists => Corners.Count >= 2 && Status is PathStatus.Ok or PathStatus.Partial;
    }

    public PathResult FindPath(WorldPoint from, WorldPoint to, PathOptions options)
    {
        var clock = Stopwatch.StartNew();
        var straight = from.FlatDistanceTo(to);

        PathResult Fail(PathStatus status, string note) => new()
        {
            Status = status, Note = note, StraightDistance = straight, ElapsedMs = clock.ElapsedMilliseconds,
        };

        foreach (var area in _data.Overlay.NoMesh)
        {
            var atStart = from.FlatDistanceTo(area.Center) <= area.Radius;
            if (atStart || to.FlatDistanceTo(area.Center) <= area.Radius)
                return Fail(atStart ? PathStatus.NoMeshAtStart : PathStatus.NoMeshAtGoal,
                    $"nomesh: {area.Id} ({area.Layer}); proven-or-straight");
        }

        var fromKind = _data.Classify(0, from);
        var toKind = _data.Classify(0, to);
        if (fromKind == LocationKind.Dungeon || toKind == LocationKind.Dungeon)
            return Fail(PathStatus.Indoor, "a dungeon or indoor-only landblock: no mesh there");
        if (fromKind == LocationKind.NoData || toKind == LocationKind.NoData)
        {
            var missing = new List<string>();
            foreach (var p in new[] { from, to })
                if (_data.Classify(0, p) == LocationKind.NoData && p.Landblock != 0xFFFF)
                    missing.Add(p.Landblock.ToString("X4"));
            return Fail(PathStatus.NoData, missing.Count > 0
                ? $"missing tiles: {string.Join(",", missing.Distinct())}; py meta-tools/navdata.py fetch --landblocks ..."
                : "off the map");
        }

        if (!ResolveHeight(ref from, options.SnapRadius) )
            return Fail(PathStatus.NoMeshAtStart, "no navmesh at the start");
        if (!ResolveHeight(ref to, options.SnapRadius))
            return Fail(PathStatus.NoMeshAtGoal, "no navmesh at the goal");

        var sameLand = _data.SameLand(from, to);
        var result = Plan(from, to, options, straight, clock);
        var hardStatic = options.UseStaticAvoids ? StaticAvoidsFor(from, to).Where(a => a.Hard).ToList() : new List<AvoidArea>();
        if ((!result.HasPath || result.AvoidAreasCrossed.Count > 0) && hardStatic.Count > 0)
        {
            var relaxed = Plan(from, to, WithoutStatic(options), straight, clock);
            if (relaxed.HasPath && (!result.HasPath || !relaxed.FellBack))
                result = With(relaxed, note: Join(relaxed.Note, "avoid-relaxed: " + string.Join(",", hardStatic.Select(a => a.Id))));
        }

        if (options.UseManualLinks && _data.ManualLinks.Count > 0)
            result = TryLinks(result, from, to, options, straight, clock);
        if (sameLand == false)
        {
            if (result.Status != PathStatus.Ok)
                return Fail(PathStatus.NoLand, "the goal is on another landmass");
            result = With(result, note: Join(result.Note, "landmass check disagreed"));
        }

        if (!options.Guard.Trips(result.Length2D, straight) || !result.HasPath)
            return result;

        if (options.Portals != PortalPolicy.Off)
        {
            var relaxed = Plan(from, to, Copy(options, PortalPolicy.Off), straight, clock);
            if (relaxed.HasPath && !options.Guard.Trips(relaxed.Length2D, straight))
                return With(relaxed, note: Join(relaxed.Note, "portal avoidance off: detour"));
        }

        if (straight <= options.Guard.ShortHopMeters)
        {
            var line = new List<PathCorner>
            {
                new(from, LegKind.Start, CornerKind.Start),
                new(to, LegKind.Gap, CornerKind.Goal),
            };
            return new PathResult
            {
                Status = PathStatus.Partial, Corners = line, Length2D = straight, Length3D = from.DistanceTo(to),
                StraightDistance = straight, EndDistance = 0, Mode = result.Mode, Gaps = 1, DetourGuardTripped = true,
                Note = $"mesh detour {result.Length2D:F0} m for a {straight:F0} m hop; straight line instead",
                ElapsedMs = clock.ElapsedMilliseconds,
            };
        }

        return With(result, guardTripped: true);
    }

    private PathResult Plan(WorldPoint from, WorldPoint to, PathOptions options, double straight, Stopwatch clock)
    {
        var hard = new List<PortalAvoid.Spot>();
        var soft = new List<PortalAvoid.Spot>();
        foreach (var c in options.Avoid)
        {
            if (c.Kind == AvoidKind.Portal && options.Portals == PortalPolicy.Off)
                continue;
            var radius = c.Radius > 0 ? c.Radius : options.PortalRadius;
            (c.Hard ? hard : soft).Add(new PortalAvoid.Spot(c.X, c.Y, radius, c.Label));
        }

        var hardAreas = new List<KeepOutPolygon>();
        var softAreas = new List<KeepOutPolygon>();
        var hardCircles = new List<AvoidArea>();
        if (options.UseStaticAvoids)
        {
            foreach (var area in StaticAvoidsFor(from, to))
            {
                if (area.Polygon != null)
                    (area.Hard ? hardAreas : softAreas).Add(_polygons.GetValue(area, KeepOutPolygon.From));
                else
                    (area.Hard ? hard : soft).Add(new PortalAvoid.Spot(area.Center.X, area.Center.Y, area.Radius, area.Id));
                if (area.Hard && area.Polygon == null)
                    hardCircles.Add(area);
            }
        }

        var atlasOn = options.Portals != PortalPolicy.Off;
        var atlas = atlasOn ? WithoutOff(AtlasSpots(options.PortalRadius + 1.0)) : new List<PortalAvoid.Spot>();
        var ownPortal = options.TargetPortal;

        var mode = options.Mode;
        var fits = NavPathQuery.TileBox(from.X, from.Y, to.X, to.Y, NavPathQuery.MaxTilesCap, true, out var x0, out var y0, out var x1, out var y1);

        Outcome outcome;
        if (mode == PathMode.Direct || (mode == PathMode.Auto && fits))
        {
            if (!fits)
            {
                outcome = new Outcome { Mode = "direct", Status = PathStatus.NoPath, Note = $"farther than {NavPathQuery.MaxTilesCap} tiles hold" };
            }
            else
            {
                outcome = Direct(from, to, options, hard, hardAreas, atlas, ownPortal, x0, y0, x1, y1);
                if (mode == PathMode.Auto && outcome.Partial && _data.HasGraph)
                {
                    var graph = Graph(from, to, options, hard, hardAreas, atlas, ownPortal);
                    if (graph.Exists && !graph.Partial)
                    {
                        graph.Mode = "graph(after direct partial)";
                        outcome = graph;
                    }
                }
            }
        }
        else
        {
            outcome = Graph(from, to, options, hard, hardAreas, atlas, ownPortal);
        }

        if (options.AvoidBuildingFloors && _data.Buildings == null)
            outcome.Note = Join(outcome.Note, "no building outlines (worldmap.vec)");
        if (outcome.Exists && (soft.Count > 0 || hardAreas.Count > 0 || softAreas.Count > 0))
            Bend(outcome, soft, hardAreas.Concat(softAreas).ToList());
        if (outcome.Exists && options.WallClearance > 0)
            KeepLegsClear(outcome, options, hard.Concat(soft).Concat(atlas).ToList(), hardAreas.Concat(softAreas).ToList(), ownPortal);
        if (outcome.Exists && (hardAreas.Count > 0 || hardCircles.Count > 0))
        {
            outcome.Through = Through(outcome.Corners, hardAreas, hardCircles);
            if (outcome.Through.Count > 0)
                outcome.Note = Join(outcome.Note, "through avoid area " + string.Join(",", outcome.Through));
        }

        return Build(outcome, from, to, options, straight, clock);
    }


    private List<AvoidArea> StaticAvoidsFor(WorldPoint from, WorldPoint to)
    {
        var list = new List<AvoidArea>();
        foreach (var area in _data.StaticAvoids)
        {
            if (area.Indoor)
                continue;
            if (area.ZRange is { } zr)
            {
                var rel = area.Polygon == null && area.Center.HasZ ? area.Center.Z : 0.0;
                var lo = rel + zr.Min;
                var hi = rel + zr.Max;
                var applies = false;
                foreach (var p in new[] { from, to })
                    if (!p.HasZ || (p.Z >= lo && p.Z <= hi))
                        applies = true;
                if (!applies)
                    continue;
            }

            list.Add(area);
        }

        return list;
    }

    private List<PortalAvoid.Spot> WithoutOff(List<PortalAvoid.Spot> spots)
    {
        var offs = _data.Overlay.PortalAvoidOff;
        if (offs.Count == 0)
            return spots;
        return spots.Where(sp => !offs.Any(o =>
            Math.Sqrt((sp.X - o.Center.X) * (sp.X - o.Center.X) + (sp.Y - o.Center.Y) * (sp.Y - o.Center.Y)) <= o.Radius
            && o.Portals.Any(n => n == "*" || string.Equals(n, sp.Name, StringComparison.OrdinalIgnoreCase)))).ToList();
    }

    private static PathOptions WithoutStatic(PathOptions o) => new()
    {
        Mode = o.Mode, Portals = o.Portals, TargetPortal = o.TargetPortal, PortalRadius = o.PortalRadius, Avoid = o.Avoid,
        UseStaticAvoids = false, UseManualLinks = o.UseManualLinks, WallClearance = o.WallClearance,
        AllowGaps = o.AllowGaps, AvoidBuildingFloors = o.AvoidBuildingFloors, SnapRadius = o.SnapRadius,
        MaxCorners = o.MaxCorners, Guard = o.Guard,
    };

    private const double LinkNearMeters = 6.0;
    private const int MaxLinkCandidates = 3;

    private static double DistToPolyline(double x, double y, IReadOnlyList<PathCorner> corners)
    {
        var best = double.MaxValue;
        for (var i = 1; i < corners.Count; i++)
            best = Math.Min(best, PortalAvoid.SegmentDistance(x, y, corners[i - 1].At.X, corners[i - 1].At.Y, corners[i].At.X, corners[i].At.Y));
        return best;
    }

    private PathResult TryLinks(PathResult baseResult, WorldPoint from, WorldPoint to, PathOptions options, double straight, Stopwatch clock)
    {
        var baseLen = baseResult.HasPath && baseResult.Status == PathStatus.Ok && baseResult.EndDistance < 2.0
            ? baseResult.Length2D : double.PositiveInfinity;
        var candidates = new List<(ManualLink Link, bool Reverse, double Bound)>();
        foreach (var link in _data.ManualLinks)
        {
            foreach (var reverse in link.TwoWay ? new[] { false, true } : new[] { false })
            {
                var a = reverse ? link.Points[^1] : link.Points[0];
                var b = reverse ? link.Points[0] : link.Points[^1];
                var bound = from.FlatDistanceTo(a) + link.Length * link.CostFactor + b.FlatDistanceTo(to);
                if (bound >= baseLen)
                    continue;
                var nearA = PortalAvoid.SegmentDistance(a.X, a.Y, from.X, from.Y, to.X, to.Y) <= LinkNearMeters
                            || (baseResult.HasPath && DistToPolyline(a.X, a.Y, baseResult.Corners) <= LinkNearMeters);
                var nearB = PortalAvoid.SegmentDistance(b.X, b.Y, from.X, from.Y, to.X, to.Y) <= LinkNearMeters
                            || (baseResult.HasPath && DistToPolyline(b.X, b.Y, baseResult.Corners) <= LinkNearMeters);
                if (nearA && nearB)
                    candidates.Add((link, reverse, bound));
            }
        }

        PathResult? best = null;
        var bestLen = baseLen;
        foreach (var (link, reverse, _) in candidates.OrderBy(c => c.Bound).Take(MaxLinkCandidates))
        {
            var pts = reverse ? link.Points.Reverse().ToList() : link.Points.ToList();
            var first = Splice(from, to, pts, options, link, straight, clock);
            if (first != null && first.Length2D < bestLen)
            {
                best = first;
                bestLen = first.Length2D;
            }
        }

        return best ?? baseResult;
    }

    private PathResult? Splice(WorldPoint from, WorldPoint to, List<WorldPoint> pts, PathOptions options, ManualLink link,
                               double straight, Stopwatch clock)
    {
        var a = pts[0];
        var b = pts[^1];
        var inner = WithoutStatic(options);
        List<PathCorner>? head = null, tail = null;
        if (from.FlatDistanceTo(a) < 0.5)
        {
            head = new List<PathCorner> { new(from, LegKind.Start, CornerKind.Start) };
        }
        else
        {
            var r = Plan(from, a, inner, from.FlatDistanceTo(a), clock);
            if (r.Status != PathStatus.Ok || r.EndDistance > 2.0)
                return null;
            head = r.Corners.ToList();
        }

        if (b.FlatDistanceTo(to) < 0.5)
        {
            tail = new List<PathCorner>();
        }
        else
        {
            var r = Plan(b, to, inner, b.FlatDistanceTo(to), clock);
            if (r.Status != PathStatus.Ok || r.EndDistance > 2.0)
                return null;
            tail = r.Corners.Skip(1).ToList();
        }

        var corners = new List<PathCorner>(head);
        if (corners.Count > 1 && corners[^1].At.FlatDistanceTo(a) < 0.5)
            corners.RemoveAt(corners.Count - 1);
        if (corners[^1].At.FlatDistanceTo(a) >= 0.05)
            corners.Add(new PathCorner(a, LegKind.Mesh, CornerKind.Turn));
        for (var i = 1; i < pts.Count; i++)
            corners.Add(new PathCorner(pts[i], LegKind.ManualLink, CornerKind.Turn, 0, link.Id));
        corners.AddRange(tail);
        corners[^1] = corners[^1] with { Kind = CornerKind.Goal };

        double l2 = 0, l3 = 0;
        var gaps = 0;
        for (var i = 1; i < corners.Count; i++)
        {
            var p = corners[i - 1].At;
            var c = corners[i].At;
            var d = p.FlatDistanceTo(c);
            var dz = p.HasZ && c.HasZ ? c.Z - p.Z : 0;
            var factor = corners[i].LegIn == LegKind.ManualLink ? link.CostFactor : 1.0;
            l2 += d * factor;
            l3 += Math.Sqrt(d * d + dz * dz) * factor;
            if (corners[i].LegIn == LegKind.Gap)
                gaps++;
        }

        var end = corners[^1].At.FlatDistanceTo(to);
        return new PathResult
        {
            Status = PathStatus.Ok, Corners = corners, Length2D = l2, Length3D = l3, StraightDistance = straight,
            EndDistance = end, Mode = "direct+link", Gaps = gaps, ManualLinks = new[] { link.Id },
            Note = $"manual link {link.Id} ({link.Layer})", ElapsedMs = clock.ElapsedMilliseconds,
        };
    }

    private Outcome Direct(WorldPoint s, WorldPoint g, PathOptions options, List<PortalAvoid.Spot> hard, List<KeepOutPolygon> areas,
                           List<PortalAvoid.Spot> atlas, WorldPoint? ownPortal, int x0, int y0, int x1, int y1)
    {
        _mesh.LoadBox(x0, y0, x1, y1);
        var flags = NavPathApi.PathAllowPartial;
        AvoidFilter? portals = null;
        PortalAvoid? circles = null;
        var near = new List<PortalAvoid.Spot>();
        var minX = Math.Min(s.X, g.X) - AtlasNearMeters;
        var maxX = Math.Max(s.X, g.X) + AtlasNearMeters;
        var minY = Math.Min(s.Y, g.Y) - AtlasNearMeters;
        var maxY = Math.Max(s.Y, g.Y) + AtlasNearMeters;
        foreach (var sp in atlas)
            if (sp.X >= minX && sp.X <= maxX && sp.Y >= minY && sp.Y <= maxY)
                near.Add(sp);

        if (near.Count > 0 || hard.Count > 0)
        {
            var avoid = new PortalAvoid();
            if (ownPortal is { } own)
                avoid.Set(hard, near, own.X, own.Y, OwnPortalMeters);
            else
                avoid.Set(hard, near);
            portals = new AvoidFilter(avoid);
            circles = avoid;
            flags |= NavPathApi.PathAvoidPortals;
        }

        if (options.WallClearance > 0)
            flags |= NavPathApi.PathWallClearance;

        var r = new PathExResult();
        var buildings = options.AvoidBuildingFloors ? _data.Buildings : null;
        var code = NavPathApi.ResultNoPath;
        var buildingsAvoided = false;
        if (buildings != null)
        {
            // First pass: round the building floors (and the portals and areas).  It counts only when it reaches the goal
            // without giving up the portal filter; else today's pass runs, and its FellBack is the one that counts.
            var first = new PathExResult();
            var filter = new KeepOutFilter(circles, areas) { Building = (x, y) => buildings.Inside(x, y) >= 0 };
            var c1 = DirectPath.FindPathEx(_mesh.Query, s.X, s.Y, s.Z, g.X, g.Y, g.Z, flags, options.MaxCorners, filter,
                circles, options.WallClearance, first);
            if (c1 == NavPathApi.ResultOk && !first.FellBack)
            {
                r = first;
                code = c1;
                buildingsAvoided = true;
            }
        }

        if (!buildingsAvoided)
            code = areas.Count > 0
                ? DirectPath.FindPathEx(_mesh.Query, s.X, s.Y, s.Z, g.X, g.Y, g.Z, flags, options.MaxCorners,
                    new KeepOutFilter(circles, areas), circles, options.WallClearance, r)
                : NavPathQuery.FindPathEx(_mesh.Query, s.X, s.Y, s.Z, g.X, g.Y, g.Z, flags, options.MaxCorners, portals,
                    options.WallClearance, r);
        var o = new Outcome
        {
            Mode = "direct",
            Status = code switch
            {
                NavPathApi.ResultOk => PathStatus.Ok,
                NavPathApi.ResultPartial => PathStatus.Partial,
                NavPathApi.ResultNoMesh => r.Note.Contains("goal") ? PathStatus.NoMeshAtGoal : PathStatus.NoMeshAtStart,
                _ => PathStatus.NoPath,
            },
            Note = r.Note,
            Partial = r.Partial || code != NavPathApi.ResultOk,
            PortalsAvoided = r.Portals, Bent = r.Bent, Pushed = r.Pushed, FellBack = r.FellBack,
        };
        o.Corners.AddRange(r.Corners);
        if (r.Truncated)
            o.Note = (o.Note + " truncated").Trim();
        if (buildings != null && !buildingsAvoided && o.Exists)
            o.Note = Join(o.Note, "no way round the building floors");
        if (r.FellBack && options.Portals == PortalPolicy.Strict && o.Exists)
        {
            o.Status = PathStatus.NoPath;
            o.Note = Join(o.Note, areas.Count > 0 ? "no way round the portals or avoid areas" : "no way round the portals");
            o.Corners.Clear();
        }

        return o;
    }

    private Outcome Graph(WorldPoint s, WorldPoint g, PathOptions options, List<PortalAvoid.Spot> hard, List<KeepOutPolygon> areas,
                          List<PortalAvoid.Spot> atlas, WorldPoint? ownPortal)
    {
        var finder = Finder();
        _finderAtlas.Clear();
        _finderAtlas.AddRange(atlas);
        _finderLive.Clear();
        _finderLive.AddRange(hard);
        finder.StrictPortals = options.Portals == PortalPolicy.Strict;
        finder.NoGaps = !options.AllowGaps;
        finder.WallClearance = options.WallClearance;
        var buildings = options.AvoidBuildingFloors ? _data.Buildings : null;
        finder.AvoidArea = areas.Count == 0 && buildings == null ? null
            : (x, y) => areas.Any(a => a.Contains(x, y)) || (buildings != null && buildings.Inside(x, y) >= 0);

        var o = new Outcome { Mode = "graph" };
        var from = new WorldPt(s.X, s.Y, s.Z);
        var to = new WorldPt(g.X, g.Y, g.Z);
        var w = finder.Walk(from, to, ownPortal != null, out var note);
        o.Note = note;
        if (w == null)
        {
            o.Status = note.Contains("at its start") ? PathStatus.NoMeshAtStart
                : note.Contains("at its end") ? PathStatus.NoMeshAtGoal
                : PathStatus.NoPath;
            o.Partial = true;
            return o;
        }

        var lastH = double.IsNaN(s.Z) ? 0 : s.Z;
        foreach (var q in w)
        {
            if (!double.IsNaN(q.H))
                lastH = q.H;
            o.Corners.Add((q.X, q.Y, lastH));
        }

        var last = o.Corners[^1];
        var end = Math.Sqrt((last.X - g.X) * (last.X - g.X) + (last.Y - g.Y) * (last.Y - g.Y));
        o.Partial = note.Contains("gap") || end > NavPathQuery.GoalSlackUnits;
        o.Status = o.Partial ? PathStatus.Partial : PathStatus.Ok;
        return o;
    }

    private void Bend(Outcome o, List<PortalAvoid.Spot> soft, List<KeepOutPolygon> areas)
    {
        var xs = o.Corners.Select(c => c.X).ToArray();
        var ys = o.Corners.Select(c => c.Y).ToArray();
        if (!NavPathQuery.TileBox(xs.Min(), ys.Min(), xs.Max(), ys.Max(), NavPathQuery.MaxTilesCap, true, out var x0, out var y0, out var x1, out var y1))
        {
            o.Note = Join(o.Note, "soft circles and avoid polygons not bent round: path too long");
            return;
        }

        _mesh.LoadBox(x0, y0, x1, y1);
        var avoid = new PortalAvoid();
        avoid.Set(soft, Array.Empty<PortalAvoid.Spot>());
        var corners = o.Corners;
        float ZAt(double x, double y)
        {
            var best = 0;
            var bd = double.MaxValue;
            for (var i = 0; i < corners.Count; i++)
            {
                var d = (corners[i].X - x) * (corners[i].X - x) + (corners[i].Y - y) * (corners[i].Y - y);
                if (d < bd)
                {
                    bd = d;
                    best = i;
                }
            }

            return (float)corners[best].Z;
        }

        bool OnMeshAt(double x, double y) => NavPathQuery.OnMesh(_mesh.Query, _plain, x, y, ZAt(x, y));
        bool LegOnMesh((double X, double Y) a, (double X, double Y) b)
        {
            var len = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
            var n = Math.Max(1, (int)Math.Ceiling(len));
            for (var k = 1; k < n; k++)
                if (!OnMeshAt(a.X + (b.X - a.X) * k / n, a.Y + (b.Y - a.Y) * k / n))
                    return false;
            return true;
        }

        bool Good((double X, double Y) a, List<(double X, double Y)> way, (double X, double Y) b)
        {
            var prev = a;
            foreach (var c in way.Append(b))
            {
                if ((c != b && !OnMeshAt(c.X, c.Y)) || !LegOnMesh(prev, c))
                    return false;
                prev = c;
            }

            return true;
        }

        var wps = corners.Select(c => (c.X, c.Y)).ToList();
        var bent = soft.Count > 0 ? NavPathQuery.BendRoundPortals(_mesh.Query, avoid, wps, _plain, ZAt) : wps;
        if (areas.Count > 0)
            bent = KeepOutPolygon.Bend(bent, areas, Good, (x, y) => ZAt(x, y));
        if (bent.Count == wps.Count && bent.SequenceEqual(wps))
            return;
        o.Bent += Math.Max(0, bent.Count - wps.Count);
        o.Corners = bent.Select(p => (p.X, p.Y, (double)ZAt(p.X, p.Y))).ToList();
    }

    /// <summary>
    /// <see cref="LegClearance"/>: the legs (RynthNav pushes only the corners) bent off walls to
    /// <see cref="PathOptions.WallClearance"/> where the mesh allows, without entering a portal or avoid circle, an
    /// avoid polygon or (with <see cref="PathOptions.AvoidBuildingFloors"/>) a building floor the path kept out of.
    /// </summary>
    private void KeepLegsClear(Outcome o, PathOptions options, List<PortalAvoid.Spot> spots, List<KeepOutPolygon> areas, WorldPoint? ownPortal)
    {
        double minX = o.Corners.Min(c => c.X) - 30, maxX = o.Corners.Max(c => c.X) + 30;
        double minY = o.Corners.Min(c => c.Y) - 30, maxY = o.Corners.Max(c => c.Y) + 30;
        var near = spots.Where(s => s.X >= minX && s.X <= maxX && s.Y >= minY && s.Y <= maxY
                                    && (ownPortal is not { } own || Math.Sqrt((s.X - own.X) * (s.X - own.X) + (s.Y - own.Y) * (s.Y - own.Y)) > OwnPortalMeters))
            .ToList();
        var buildings = options.AvoidBuildingFloors ? _data.Buildings : null;

        static double SegMin(PortalAvoid.Spot s, IReadOnlyList<(double X, double Y)> pts)
        {
            var best = double.MaxValue;
            for (var i = 1; i < pts.Count; i++)
                best = Math.Min(best, PortalAvoid.SegmentDistance(s.X, s.Y, pts[i - 1].X, pts[i - 1].Y, pts[i].X, pts[i].Y));
            return best;
        }

        static bool Crosses(KeepOutPolygon a, IReadOnlyList<(double X, double Y)> pts)
        {
            for (var i = 1; i < pts.Count; i++)
                if (a.Crosses(pts[i - 1].X, pts[i - 1].Y, pts[i].X, pts[i].Y))
                    return true;
            return false;
        }

        bool Legal(IReadOnlyList<(double X, double Y)> before, IReadOnlyList<(double X, double Y)> after)
        {
            foreach (var s in near)
            {
                var now = SegMin(s, after);
                if (now < s.R && now < SegMin(s, before) - 0.05)
                    return false;
            }

            foreach (var a in areas)
                if (Crosses(a, after) && !Crosses(a, before))
                    return false;
            if (buildings != null)
                for (var i = 1; i < after.Count - 1; i++)
                    if (buildings.Inside(after[i].X, after[i].Y) >= 0 && !before.Contains(after[i]))
                        return false;
            return true;
        }

        var legs = new LegClearance(() => _mesh.Query,
            (x0, y0, x1, y1) => _mesh.LoadBox((int)Math.Floor(x0 / 192.0) - 1, (int)Math.Floor(y0 / 192.0) - 1,
                (int)Math.Floor(x1 / 192.0) + 1, (int)Math.Floor(y1 / 192.0) + 1),
            _plain, options.WallClearance)
        {
            Legal = Legal,
            MaxCorners = Math.Max(2, options.MaxCorners),
        };
        var report = legs.Apply(o.Corners);
        o.LegBends = report.Bends;
        o.MinClearance = report.MinClearance;
    }

    private static List<string> Through(List<(double X, double Y, double Z)> corners, List<KeepOutPolygon> areas, List<AvoidArea> circles)
    {
        const double slack = 0.1;
        var hit = new List<string>();
        var last = corners.Count - 1;
        foreach (var area in areas)
        {
            for (var i = 1; i <= last; i++)
            {
                var a = corners[i - 1];
                var b = corners[i];
                if ((i == 1 && area.Contains(a.X, a.Y)) || (i == last && area.Contains(b.X, b.Y)))
                    continue;
                if ((area.AtHeight(a.Z) || area.AtHeight(b.Z)) && area.Crosses(a.X, a.Y, b.X, b.Y))
                {
                    hit.Add(area.Id);
                    break;
                }
            }
        }

        foreach (var c in circles)
        {
            double cx = c.Center.X, cy = c.Center.Y, r = c.Radius - slack;
            bool In((double X, double Y, double Z) p) => Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy)) < r;
            for (var i = 1; i <= last; i++)
            {
                var a = corners[i - 1];
                var b = corners[i];
                if ((i == 1 && In(a)) || (i == last && In(b)))
                    continue;
                if (PortalAvoid.SegmentDistance(cx, cy, a.X, a.Y, b.X, b.Y) < r)
                {
                    hit.Add(c.Id);
                    break;
                }
            }
        }

        return hit;
    }

    private PathResult Build(Outcome o, WorldPoint from, WorldPoint to, PathOptions options, double straight, Stopwatch clock)
    {
        if (!o.Exists)
        {
            return new PathResult
            {
                Status = o.Status is PathStatus.Ok or PathStatus.Partial ? PathStatus.NoPath : o.Status,
                Mode = o.Mode, Note = o.Note, StraightDistance = straight, FellBack = o.FellBack,
                PortalsAvoided = o.PortalsAvoided, ElapsedMs = clock.ElapsedMilliseconds,
            };
        }

        var corners = new List<PathCorner>(o.Corners.Count);
        double l2 = 0, l3 = 0;
        var gaps = 0;
        for (var i = 0; i < o.Corners.Count; i++)
        {
            var c = o.Corners[i];
            var at = new WorldPoint(c.X, c.Y, c.Z);
            if (i == 0)
            {
                corners.Add(new PathCorner(at, LegKind.Start, CornerKind.Start));
                continue;
            }

            var prev = o.Corners[i - 1];
            var d2 = Math.Sqrt((c.X - prev.X) * (c.X - prev.X) + (c.Y - prev.Y) * (c.Y - prev.Y));
            l2 += d2;
            l3 += Math.Sqrt(d2 * d2 + (c.Z - prev.Z) * (c.Z - prev.Z));
            var leg = MarkLeg(new WorldPoint(prev.X, prev.Y, prev.Z), at);
            if (leg == LegKind.Gap)
                gaps++;
            corners.Add(new PathCorner(at, leg, i == o.Corners.Count - 1 ? CornerKind.Goal : CornerKind.Turn));
        }

        var last = o.Corners[^1];
        var end = Math.Sqrt((last.X - to.X) * (last.X - to.X) + (last.Y - to.Y) * (last.Y - to.Y));
        return new PathResult
        {
            Status = o.Partial ? PathStatus.Partial : PathStatus.Ok,
            Corners = corners, Length2D = l2, Length3D = l3, StraightDistance = straight, EndDistance = end,
            Mode = o.Mode, Note = o.Note, PortalsAvoided = o.PortalsAvoided, Bent = o.Bent, Pushed = o.Pushed,
            FellBack = o.FellBack, Gaps = gaps, ElapsedMs = clock.ElapsedMilliseconds, AvoidAreasCrossed = o.Through,
            LegsBent = o.LegBends, MinClearance = o.MinClearance,
        };
    }

    private LegKind MarkLeg(WorldPoint a, WorldPoint b)
    {
        var lx0 = (int)Math.Floor(Math.Min(a.X, b.X) / 192.0);
        var lx1 = (int)Math.Floor(Math.Max(a.X, b.X) / 192.0);
        var ly0 = (int)Math.Floor(Math.Min(a.Y, b.Y) / 192.0);
        var ly1 = (int)Math.Floor(Math.Max(a.Y, b.Y) / 192.0);
        if (!_mesh.LoadBox(lx0, ly0, lx1, ly1))
            return LegKind.Mesh;

        var len = a.FlatDistanceTo(b);
        var n = Math.Max(1, (int)Math.Ceiling(len));
        for (var k = 1; k < n; k++)
        {
            var t = (double)k / n;
            var z = a.Z + (b.Z - a.Z) * t;
            if (!NavPathQuery.OnMesh(_mesh.Query, _plain, a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, (float)z))
                return LegKind.Gap;
        }

        return LegKind.Mesh;
    }

    private bool ResolveHeight(ref WorldPoint p, double snapRadius)
    {
        if (p.HasZ)
            return true;
        var floors = FloorsAt(p.X, p.Y);
        if (floors.Count > 0)
        {
            p = p with { Z = floors[0] };
            return true;
        }

        if (TrySnap(p, snapRadius, out var ground))
        {
            p = p with { Z = ground.Z };
            return true;
        }

        return false;
    }

    private TilePathFinder Finder() =>
        _finder ??= new TilePathFinder(_data.Dir, _data.Graph, _finderAtlas, _finderLive);

    private List<PortalAvoid.Spot> AtlasSpots(double radius)
    {
        if (_atlasSpots == null || _atlasSpotsRadius != radius)
        {
            _atlasSpots = _data.Portals.Select(p => new PortalAvoid.Spot(p.At.X, p.At.Y, radius, p.Name)).ToList();
            _atlasSpotsRadius = radius;
        }

        return _atlasSpots;
    }

    public RayResult Raycast(WorldPoint from, WorldPoint to)
    {
        _mesh.LoadBox((int)Math.Floor(Math.Min(from.X, to.X) / 192.0) - 1, (int)Math.Floor(Math.Min(from.Y, to.Y) / 192.0) - 1,
            (int)Math.Floor(Math.Max(from.X, to.X) / 192.0) + 1, (int)Math.Floor(Math.Max(from.Y, to.Y) / 192.0) + 1);
        var q = _mesh.Query;
        var sRef = NavPathQuery.SnapStart(q, new RcVec3f((float)from.X, (float)(from.HasZ ? from.Z : 0), (float)from.Y), _plain, out var sPt);
        if (sRef == 0)
            return new RayResult(0, from, 0, 0);
        var goal = new RcVec3f((float)to.X, (float)(to.HasZ ? to.Z : sPt.Y), (float)to.Y);
        Span<long> visited = stackalloc long[64];
        var st = q.Raycast(sRef, sPt, goal, _plain, out var t, out var normal, visited, out _, visited.Length);
        if (st.Failed())
            return new RayResult(0, from, 0, 0);
        if (t >= 1f)
            return new RayResult(1, to, 0, 0);
        var hit = new WorldPoint(sPt.X + (goal.X - sPt.X) * t, sPt.Z + (goal.Z - sPt.Z) * t, sPt.Y + (goal.Y - sPt.Y) * t);
        return new RayResult(t, hit, normal.X, normal.Z);
    }

    public bool WalkableStraight(WorldPoint from, WorldPoint to, IReadOnlyList<AvoidCircle>? circles = null)
    {
        if (Raycast(from, to).Fraction < 1)
            return false;
        if (circles != null)
            foreach (var c in circles)
                if (PortalAvoid.SegmentDistance(c.X, c.Y, from.X, from.Y, to.X, to.Y) < c.Radius)
                    return false;
        foreach (var area in StaticAvoidsFor(from, to))
        {
            if (area.Polygon == null)
            {
                if (from.FlatDistanceTo(area.Center) >= area.Radius && to.FlatDistanceTo(area.Center) >= area.Radius
                    && PortalAvoid.SegmentDistance(area.Center.X, area.Center.Y, from.X, from.Y, to.X, to.Y) < area.Radius)
                    return false;
                continue;
            }

            var p = _polygons.GetValue(area, KeepOutPolygon.From);
            if (!p.Contains(from.X, from.Y) && !p.Contains(to.X, to.Y) && p.Crosses(from.X, from.Y, to.X, to.Y))
                return false;
        }

        return true;
    }

    public bool TrySnap(WorldPoint p, double reach, out WorldPoint ground)
    {
        ground = p;
        _mesh.LoadAround(p.X, p.Y, 1);
        var at = new RcVec3f((float)p.X, p.HasZ ? (float)p.Z : 0f, (float)p.Y);
        var q = _mesh.Query;
        RcVec3f pt;
        long r;
        if (p.HasZ)
        {
            q.FindNearestPoly(at, NavPathQuery.TightStartExtents, _plain, out r, out pt, out _);
            if (r == 0)
                q.FindNearestPoly(at, new RcVec3f((float)reach, 64f, (float)reach), _plain, out r, out pt, out _);
        }
        else
        {
            q.FindNearestPoly(at, new RcVec3f((float)reach, 1000f, (float)reach), _plain, out r, out pt, out _);
        }

        if (r == 0)
            return false;
        var found = new WorldPoint(pt.X, pt.Z, pt.Y);
        if (found.FlatDistanceTo(p) > reach)
            return false;
        ground = found;
        return true;
    }

    public IReadOnlyList<double> FloorsAt(double x, double y)
    {
        _mesh.LoadAround(x, y, 0);
        var heights = new List<double>();
        var buffer = new long[256];
        var query = new DtCollectPolysQuery(buffer, buffer.Length);
        _mesh.Query.QueryPolygons(new RcVec3f((float)x, 0f, (float)y), new RcVec3f(0.02f, 5000f, 0.02f), _plain, query);
        for (var i = 0; i < query.NumCollected(); i++)
            if (_mesh.Query.GetPolyHeight(buffer[i], new RcVec3f((float)x, 0f, (float)y), out var h).Succeeded())
                heights.Add(h);
        heights.Sort();
        var merged = new List<double>();
        foreach (var h in heights)
            if (merged.Count == 0 || h - merged[^1] > FloorMergeMeters)
                merged.Add(h);
        return merged;
    }

    public double WallDistance(WorldPoint ground, double max)
    {
        var at = new RcVec3f((float)ground.X, (float)(ground.HasZ ? ground.Z : 0), (float)ground.Y);
        _mesh.LoadAround(ground.X, ground.Y, 0);
        var q = _mesh.Query;
        q.FindNearestPoly(at, new RcVec3f(0.5f, ground.HasZ ? 24f : 1000f, 0.5f), _plain, out var r, out var pt, out _);
        if (r == 0)
            return 0;
        var st = q.FindDistanceToWall(r, pt, (float)max, _plain, out var d, out _, out _);
        return st.Failed() ? 0 : Math.Min(d, max);
    }

    public WallProbe ProbeWall(WorldPoint p, double max, bool looseZ = false, double depthMax = 0)
    {
        _mesh.LoadAround(p.X, p.Y, 1);
        var z = p.HasZ ? p.Z : double.NaN;
        var w = LegClearance.Probe(_mesh.Query, _plain, p.X, p.Y, z, max);
        var zFixed = false;
        if (!w.OnMesh && looseZ && p.HasZ && (_data.Buildings?.Inside(p.X, p.Y) ?? -1) < 0)
        {
            // A trace's z over hilly ground: one floor (or none right here) = the ground; take it.
            var floors = FloorsAt(p.X, p.Y);
            if (floors.Count <= 1)
            {
                var gz = floors.Count == 1 ? floors[0] : double.NaN;
                var w2 = LegClearance.Probe(_mesh.Query, _plain, p.X, p.Y, gz, max);
                if (w2.OnMesh)
                {
                    w = w2;
                    zFixed = true;
                }
                else if (floors.Count == 0)
                {
                    z = double.NaN;
                }
            }
        }

        var depth = double.NaN;
        if (!w.OnMesh && depthMax > 0)
        {
            var at = new RcVec3f((float)p.X, (float)(double.IsNaN(z) ? 0 : z), (float)p.Y);
            var ext = new RcVec3f((float)depthMax, double.IsNaN(z) ? 1000f : (looseZ ? 24f : 4f), (float)depthMax);
            _mesh.Query.FindNearestPoly(at, ext, _plain, out var r, out var pt, out _);
            depth = r == 0 ? depthMax : Math.Min(depthMax, Math.Sqrt((pt.X - p.X) * (pt.X - p.X) + (pt.Z - p.Y) * (pt.Z - p.Y)));
        }

        return new WallProbe(w.OnMesh, new WorldPoint(w.X, w.Y, w.Z), w.OnMesh ? Math.Min(w.Distance, max) : double.NaN,
            w.Hit ? new WorldPoint(w.HitX, w.HitY, w.HitZ) : null, w.NormalX, w.NormalY, depth, zFixed);
    }

    private static PathOptions Copy(PathOptions o, PortalPolicy portals) => new()
    {
        Mode = o.Mode, Portals = portals, TargetPortal = o.TargetPortal, PortalRadius = o.PortalRadius, Avoid = o.Avoid,
        UseStaticAvoids = o.UseStaticAvoids, UseManualLinks = o.UseManualLinks, WallClearance = o.WallClearance,
        AllowGaps = o.AllowGaps, AvoidBuildingFloors = o.AvoidBuildingFloors, SnapRadius = o.SnapRadius,
        MaxCorners = o.MaxCorners, Guard = o.Guard,
    };

    private static string Join(string a, string b) => a.Length == 0 ? b : a + "; " + b;

    private static PathResult With(PathResult r, string? note = null, bool? guardTripped = null) => new()
    {
        Status = r.Status, Corners = r.Corners, Length2D = r.Length2D, Length3D = r.Length3D,
        StraightDistance = r.StraightDistance, EndDistance = r.EndDistance, Mode = r.Mode, Note = note ?? r.Note,
        PortalsAvoided = r.PortalsAvoided, Bent = r.Bent, Pushed = r.Pushed, FellBack = r.FellBack, Gaps = r.Gaps,
        DetourGuardTripped = guardTripped ?? r.DetourGuardTripped, MinClearance = r.MinClearance, LegsBent = r.LegsBent, Cells = r.Cells,
        ElapsedMs = r.ElapsedMs, ManualLinks = r.ManualLinks, AvoidAreasCrossed = r.AvoidAreasCrossed,
    };
}
