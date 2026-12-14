using System.Text.RegularExpressions;

namespace RedoxExtensions.Nav;

/// <summary>
/// A place inside a dungeon, and the way in: the open portal on the map that leads into its landblock (Entrance.PortalInto).
/// <paramref name="At"/> is the place's own spot when the record has x/y/z (an Observer sighting); the base Atlas gives only the cell.
/// </summary>
public sealed record DungeonInside(uint Landcell, CellPos? At, MapPortal Entrance)
{
    public ushort Landblock => Cells.Landblock(Landcell);
}

/// <summary>One place found by name in the merged Atlas.</summary>
/// <param name="Point">Where it is: the cell position when the record has one (it carries the floor), else its map spot.
/// For a place inside a dungeon, its entrance portal (<see cref="Inside"/>).</param>
/// <param name="Distance">Metres from <c>near</c> on the map, when a near point was given.</param>
/// <param name="Exact">The name equals the query (case, surrounding spaces and repeated spaces ignored).</param>
public sealed record PlaceMatch(MapLocation Location, WorldPoint Point, double? Distance, bool Exact)
{
    public string Name => Location.Name;

    /// <summary>Set when the place is inside a dungeon: <see cref="Point"/> is then the portal in.</summary>
    public DungeonInside? Inside { get; init; }

    /// <summary>The indoor cell position, when the place is inside a building and the record has x/y/z.</summary>
    public CellPos? IndoorCell => Inside == null && Location.Cell is { IsIndoor: true } c ? c : null;
}

public sealed class PlaceSearchException : Exception
{
    public PlaceSearchException(string message, IReadOnlyList<PlaceMatch> matches) : base(message) => Matches = matches;

    public IReadOnlyList<PlaceMatch> Matches { get; }
}

/// <summary>
/// Finds places by name in the merged Atlas (every layer: base, common, server, observed), for <c>rectl nav find</c> and
/// the <c>place:&lt;name&gt;</c> point form (Plan-WorldObserver §7.2).  Names compare on their letters and digits only,
/// case-insensitively: spaces (game names can end in one, <c>"Oi-Tong Ye "</c>), apostrophes and hyphens don't count, so
/// "danbys outpost" finds "Danby's Outpost" and "qalaba'r" finds "Qalabar", as the Town Network meta's commands do.
/// </summary>
public static class PlaceSearch
{
    /// <summary>Two matches with the same name this close together are one place seen through two records.</summary>
    public const double SamePlaceMeters = 5.0;

    public static string Normalize(string name) => Regex.Replace(name ?? "", @"\s+", " ").Trim().ToLowerInvariant();

    /// <summary>What names are compared on: lower-case letters and digits, nothing else.</summary>
    public static string Key(string name) => new((name ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>
    /// Every place whose name contains <paramref name="query"/>, exact names first, then nearest to <paramref name="near"/>,
    /// then by name.  <paramref name="type"/> filters on the Atlas type (NPC, Vendor, Portal, Town, ...), case-insensitive.
    /// A place inside a dungeon is found at its portal in (<see cref="PlaceMatch.Inside"/>).  Records with no position,
    /// and dungeon places no open portal on the map leads to, are skipped.
    /// </summary>
    public static IReadOnlyList<PlaceMatch> Find(NavAtlas atlas, string query, string? type = null, WorldPoint? near = null) =>
        Find(atlas, query, type, near, null);

    private static IReadOnlyList<PlaceMatch> Find(NavAtlas atlas, string query, string? type, WorldPoint? near, List<MapLocation>? shut)
    {
        var q = Key(query);
        if (q.Length == 0)
            return Array.Empty<PlaceMatch>();
        var list = new List<PlaceMatch>();
        foreach (var l in atlas.Locations)
        {
            if (type != null && !l.Type.Equals(type, StringComparison.OrdinalIgnoreCase))
                continue;
            var name = Key(l.Name);
            if (!name.Contains(q, StringComparison.Ordinal))
                continue;
            if (DungeonCell(atlas, l) is { } cell)
            {
                if (PortalInto(atlas, Cells.Landblock(cell), near) is not { } portal)
                {
                    shut?.Add(l);
                    continue;
                }

                var inside = new DungeonInside(cell, l.Cell is { } at && at.Landcell == cell ? at : null, portal);
                list.Add(new PlaceMatch(l, portal.At, near is { } n0 ? portal.At.FlatDistanceTo(n0) : null, name == q) { Inside = inside });
                continue;
            }

            if (PointOf(l) is not { } p)
                continue;
            list.Add(new PlaceMatch(l, p, near is { } n ? p.FlatDistanceTo(n) : null, name == q));
        }

        return list.OrderByDescending(m => m.Exact)
            .ThenBy(m => m.Distance ?? 0)
            .ThenBy(m => Normalize(m.Name), StringComparer.Ordinal)
            .ThenByDescending(m => m.Location.Cell != null)
            .ToList();
    }

    /// <summary>
    /// The one place <paramref name="query"/> names, for <c>place:&lt;name&gt;</c>: exact names win over partial ones, and
    /// records of the same name within <see cref="SamePlaceMeters"/> count as one (the one with a cell position wins).
    /// With several left, the nearest to <paramref name="near"/> wins; without a near point it throws and lists them.
    /// </summary>
    public static PlaceMatch Resolve(NavAtlas atlas, string query, string? type = null, WorldPoint? near = null)
    {
        var shut = new List<MapLocation>();
        var all = Find(atlas, query, type, near, shut);
        if (all.Count == 0)
            throw new PlaceSearchException(shut.Count > 0
                ? $"place '{query.Trim()}' is inside a dungeon ({string.Join(", ", shut.Take(4).Select(l => $"\"{l.Name.Trim()}\" in cell {l.CellId ?? l.Cell?.Landcell.ToString("X8")}"))}), and no open portal on the map leads there"
                : $"place '{query.Trim()}' not found in the Atlas", all);
        var pool = all.Any(m => m.Exact) ? all.Where(m => m.Exact).ToList() : all.ToList();
        var distinct = new List<PlaceMatch>();
        foreach (var m in pool.OrderByDescending(m => m.Location.Cell != null))
            if (!distinct.Any(d => Key(d.Name) == Key(m.Name) && d.Point.FlatDistanceTo(m.Point) <= SamePlaceMeters))
                distinct.Add(m);
        if (distinct.Count == 1)
            return distinct[0];
        if (near != null)
            return distinct.OrderBy(m => m.Distance).First();
        var shown = string.Join("; ", distinct.Take(8).Select(Describe));
        throw new PlaceSearchException(
            $"place '{query.Trim()}' matches {distinct.Count} places: {shown}{(distinct.Count > 8 ? "; ..." : "")}.  Use the full name, --near, or a cell",
            distinct);
    }

    public static WorldPoint? PointOf(MapLocation l) => l.Cell?.ToWorld() ?? l.At;

    /// <summary>The cell of a person or place inside a dungeon (Atlas.FindInside): not a portal or the dungeon itself
    /// (those are ways in), with no map position, in an indoor cell of a dungeon landblock.  Null for anything else.</summary>
    public static uint? DungeonCell(NavAtlas atlas, MapLocation l)
    {
        if (l.At != null && !l.CellOnly || l.Type.Equals("Portal", StringComparison.Ordinal) || l.Type.Equals("Dungeon", StringComparison.Ordinal))
            return null;
        if (NavAtlas.CellOfId(l.Cell?.Landcell, l.CellId) is not { } cell || !Cells.IsIndoor(cell))
            return null;
        return atlas.IsDungeonLandblock(Cells.Landblock(cell)) ? cell : null;
    }

    /// <summary>
    /// The portal on the map that leads into <paramref name="landblock"/> (Entrance.PortalInto): open, not destroyed, one
    /// that needs no quest first when there is a choice, then the nearest to <paramref name="near"/>.  Null when none does.
    /// </summary>
    public static MapPortal? PortalInto(NavAtlas atlas, ushort landblock, WorldPoint? near)
    {
        MapPortal? best = null;
        var bestD = double.MaxValue;
        foreach (var p in atlas.Portals)
        {
            if (p.Closed || p.Destination != null || RynthCore.Plugin.RynthNav.Entrance.IsDestroyed(p.Name))
                continue;
            if (NavAtlas.CellOfId(null, p.DestCellId) is not { } dest || Cells.Landblock(dest) != landblock)
                continue;
            var d = near is { } n ? p.At.FlatDistanceTo(n) : 0;
            if (best != null && (p.Quest && !best.Quest || p.Quest == best.Quest && d >= bestD))
                continue;
            best = p;
            bestD = d;
        }

        return best;
    }

    public static string Describe(PlaceMatch m)
    {
        var nav = m.Point.ToNav();
        if (m.Inside is { } inside)
            return FormattableString.Invariant(
                $"\"{m.Name.Trim()}\" ({m.Location.Type}, inside dungeon {inside.Landblock:X4} cell {inside.Landcell:X8}, through \"{inside.Entrance.Name.Trim()}\" at {Math.Abs(nav.Ns):0.00}{(nav.Ns >= 0 ? "N" : "S")} {Math.Abs(nav.Ew):0.00}{(nav.Ew >= 0 ? "E" : "W")}, {m.Location.Layer})");
        return FormattableString.Invariant(
            $"\"{m.Name.Trim()}\" ({m.Location.Type}, {Math.Abs(nav.Ns):0.00}{(nav.Ns >= 0 ? "N" : "S")} {Math.Abs(nav.Ew):0.00}{(nav.Ew >= 0 ? "E" : "W")}, {m.Location.Layer})");
    }
}
