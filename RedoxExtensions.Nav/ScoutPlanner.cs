namespace RedoxExtensions.Nav;

/// <summary>
/// The numbers <c>rectl nav scout</c> plans with (Plan-WorldObserver §7.3).  Measured 2026-12-07 from the World Recorder's
/// spool: right after a portal landing the client got every NPC, vendor, door and portal of Shoushi (90 objects, up to
/// 102 m away, NPCs inside buildings and on raised floors included) within a second; in Hebian-To objects up to 162 m
/// away arrived within 12 s.  Indoor cells are sent from outside, so a scout needs no building entrances.  Dungeons
/// are different (26 m in the Jam Factory) and out of scope.
/// </summary>
public static class ScoutRules
{
    /// <summary>A stop "sees" everything within this many metres (conservative: the measured range is 100-160 m).</summary>
    public const double SightRangeMeters = 120;

    /// <summary>The area a town name covers when no --radius is given.</summary>
    public const double TownRadiusMeters = 150;

    /// <summary>Spacing of the points that must be seen, and of the candidate stops.</summary>
    public const double GridMeters = 24;

    /// <summary>How far a candidate stop may be moved to reach the walkable mesh.</summary>
    public const double SnapMeters = 8;

    /// <summary>Without --fresh, nav scout skips what clients saw from squares they stood in within this many days.</summary>
    public const double FreshDays = 7;

    /// <summary>A point counts as seen from a visited square when its centre is this close: the sight range less half a
    /// square, since the client may have stood anywhere in it.</summary>
    public const double SeenFromSquareMeters = SightRangeMeters - GridMeters / 2;
}

/// <summary>
/// The Observer's <c>navdata/learned/&lt;server&gt;/coverage.json</c>: outdoor 24 m squares a client stood in, with the
/// last UTC day (<c>[landblock, floor(x/24), floor(y/24), day]</c> rows).
/// </summary>
public static class ScoutCoverage
{
    public const string FileName = "coverage.json";

    /// <summary>The centres of the squares visited on or after <paramref name="nowUtc"/> less <paramref name="days"/>
    /// (whole days, UTC).  A missing or unreadable file gives none; bad rows are skipped.</summary>
    public static List<WorldPoint> Load(string path, DateTime nowUtc, double days = ScoutRules.FreshDays)
    {
        var list = new List<WorldPoint>();
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return list;
        System.Text.Json.Nodes.JsonNode? root;
        try
        {
            root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return list;
        }

        var oldest = nowUtc.ToUniversalTime().Date.AddDays(-Math.Floor(days)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        if (root?["squares"] is not System.Text.Json.Nodes.JsonArray rows)
            return list;
        foreach (var row in rows)
        {
            try
            {
                if (row is not System.Text.Json.Nodes.JsonArray { Count: 4 } r)
                    continue;
                var day = r[3]!.GetValue<string>();
                if (string.CompareOrdinal(day, oldest) < 0)
                    continue;
                var lb = ushort.Parse(r[0]!.GetValue<string>(), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
                int i = r[1]!.GetValue<int>(), j = r[2]!.GetValue<int>();
                if (i < 0 || j < 0 || i >= 8 || j >= 8)
                    continue;
                list.Add(new WorldPoint((lb >> 8) * WorldPoint.LandblockMeters + (i + 0.5) * ScoutRules.GridMeters,
                                        (lb & 0xFF) * WorldPoint.LandblockMeters + (j + 0.5) * ScoutRules.GridMeters));
            }
            catch (Exception e) when (e is FormatException or InvalidOperationException or OverflowException)
            {
            }
        }

        return list;
    }
}

/// <summary>One stop of a scout walk and how many of the area's points it sees.</summary>
public sealed record ScoutStop(WorldPoint At, int Covers);

public sealed record ScoutPlan(IReadOnlyList<ScoutStop> Stops, int Points, int Uncovered, double SightRange);

/// <summary>
/// Plans stops that bring every point of an area within sight range: a greedy set cover over candidate stops on the
/// walkable mesh, then ordered nearest-first from the start.
/// </summary>
public static class ScoutPlanner
{
    /// <summary>The grid points of a circle (centre and radius in world metres).</summary>
    public static List<WorldPoint> CirclePoints(WorldPoint center, double radius, double grid = ScoutRules.GridMeters)
    {
        var list = new List<WorldPoint>();
        var n = (int)Math.Ceiling(radius / grid);
        for (var i = -n; i <= n; i++)
            for (var j = -n; j <= n; j++)
            {
                var p = new WorldPoint(center.X + i * grid, center.Y + j * grid);
                if (p.FlatDistanceTo(center) <= radius)
                    list.Add(p);
            }

        return list;
    }

    /// <summary>The grid points of whole outdoor landblocks (the centres of their 24 m squares).</summary>
    public static List<WorldPoint> LandblockPoints(IEnumerable<ushort> landblocks, double grid = ScoutRules.GridMeters)
    {
        var list = new List<WorldPoint>();
        foreach (var lb in landblocks.Distinct())
        {
            var x0 = (lb >> 8) * WorldPoint.LandblockMeters;
            var y0 = (lb & 0xFF) * WorldPoint.LandblockMeters;
            for (var x = grid / 2; x < WorldPoint.LandblockMeters; x += grid)
                for (var y = grid / 2; y < WorldPoint.LandblockMeters; y += grid)
                    list.Add(new WorldPoint(x0 + x, y0 + y));
        }

        return list;
    }

    /// <param name="points">What must come within sight range.</param>
    /// <param name="snap">Moves a candidate stop onto the walkable mesh, or null where there is none.</param>
    /// <param name="start">Where the walk starts (the first stop is the nearest to it); null = start at the first chosen stop.</param>
    public static ScoutPlan Plan(IReadOnlyList<WorldPoint> points, Func<WorldPoint, WorldPoint?> snap, WorldPoint? start = null,
                                 double sight = ScoutRules.SightRangeMeters, double grid = ScoutRules.GridMeters)
    {
        // Candidates: the points themselves plus a margin, snapped to the mesh (a stop may stand just outside the area).
        var candidates = new List<WorldPoint>();
        var seen = new HashSet<(long, long)>();
        if (points.Count > 0)
        {
            var minX = points.Min(p => p.X) - grid;
            var maxX = points.Max(p => p.X) + grid;
            var minY = points.Min(p => p.Y) - grid;
            var maxY = points.Max(p => p.Y) + grid;
            for (var x = minX; x <= maxX + 1e-6; x += grid)
                for (var y = minY; y <= maxY + 1e-6; y += grid)
                    if (snap(new WorldPoint(x, y)) is { } s && seen.Add(((long)Math.Round(s.X * 10), (long)Math.Round(s.Y * 10))))
                        candidates.Add(s);
        }

        var cover = candidates.Select(c => Enumerable.Range(0, points.Count).Where(i => points[i].FlatDistanceTo(c) <= sight).ToList()).ToList();
        var left = new HashSet<int>(cover.SelectMany(c => c));
        var unreachable = points.Count - left.Count;
        var chosen = new List<ScoutStop>();
        var last = start;
        while (left.Count > 0)
        {
            var best = -1;
            var bestCount = 0;
            var bestD = double.MaxValue;
            for (var i = 0; i < candidates.Count; i++)
            {
                var count = cover[i].Count(left.Contains);
                var d = last is { } l ? candidates[i].FlatDistanceTo(l) : 0;
                if (count > bestCount || (count == bestCount && count > 0 && d < bestD))
                {
                    best = i;
                    bestCount = count;
                    bestD = d;
                }
            }

            if (best < 0)
                break;
            chosen.Add(new ScoutStop(candidates[best], bestCount));
            left.ExceptWith(cover[best]);
            last ??= candidates[best];
        }

        // Greedy leaves stops whose points later stops also see: drop them, smallest first.
        var kept = chosen.Select(c => (Stop: c, Sees: Enumerable.Range(0, points.Count).Where(i => points[i].FlatDistanceTo(c.At) <= sight).ToHashSet())).ToList();
        foreach (var k in kept.OrderBy(k => k.Sees.Count).ToList())
        {
            var others = kept.Where(o => o.Stop != k.Stop).SelectMany(o => o.Sees).ToHashSet();
            if (k.Sees.All(others.Contains))
                kept.Remove(k);
        }

        var stops = kept.Select(k => k.Stop with { Covers = k.Sees.Count }).ToList();
        return new ScoutPlan(NearestFirst(stops, start), points.Count, unreachable + left.Count, sight);
    }

    /// <summary>The points no visited square centre sees (see <see cref="ScoutRules.SeenFromSquareMeters"/>).</summary>
    public static List<WorldPoint> Unseen(IReadOnlyList<WorldPoint> points, IReadOnlyList<WorldPoint> visited,
                                          double reach = ScoutRules.SeenFromSquareMeters) =>
        visited.Count == 0 ? points.ToList() : points.Where(p => !visited.Any(v => v.FlatDistanceTo(p) <= reach)).ToList();

    private static List<ScoutStop> NearestFirst(List<ScoutStop> stops, WorldPoint? start)
    {
        var rest = stops.ToList();
        var ordered = new List<ScoutStop>();
        var at = start ?? rest.FirstOrDefault()?.At;
        while (rest.Count > 0)
        {
            var next = rest.OrderBy(s => s.At.FlatDistanceTo(at!.Value)).First();
            ordered.Add(next);
            rest.Remove(next);
            at = next.At;
        }

        return ordered;
    }
}
