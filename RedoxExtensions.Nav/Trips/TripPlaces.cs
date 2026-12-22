namespace RedoxExtensions.Nav.Trips;

/// <summary>A place name as a trip's start or goal.  Unlike <see cref="PlaceSearch"/>, which sends you to the portal
/// into a dungeon, a person in a dungeon is their own cell here, and a dungeon by name is all of it.</summary>
public static class TripPlaces
{
    public sealed record Place(string Name, string Type, TripPos? At, ushort? Dungeon)
    {
        public string Describe() => Dungeon is { } lb
            ? $"\"{Name}\" (dungeon, landblock {lb:X4})"
            : At!.Value.At is { } p && !Cells.IsIndoor(At.Value.Cell)
                ? FormattableString.Invariant($"\"{Name}\" ({Type}, {p.ToNav().Ns:0.00},{p.ToNav().Ew:0.00} ns,ew)")
                : $"\"{Name}\" ({Type}, cell {At.Value.Cell:X8})";
    }

    /// <summary>The one place <paramref name="query"/> names: exact names win over partial ones, then the nearest to
    /// <paramref name="near"/>.</summary>
    /// <exception cref="PlaceSearchException">None, or several and no near point.</exception>
    public static Place Resolve(NavAtlas atlas, string query, string? type = null, WorldPoint? near = null)
    {
        var q = PlaceSearch.Key(query);
        var found = new List<(Place Place, bool Exact, bool Portal)>();
        bool Wanted(string t) => type == null || t.Equals(type, StringComparison.OrdinalIgnoreCase);
        if (q.Length > 0)
        {
            foreach (var d in atlas.Dungeons)
            {
                var key = PlaceSearch.Key(d.Name);
                if (key.Contains(q, StringComparison.Ordinal) && Wanted("Dungeon"))
                    found.Add((new Place(d.Name.Trim(), "Dungeon", null, d.Landblock), key == q, false));
            }

            foreach (var l in atlas.Locations)
            {
                var key = PlaceSearch.Key(l.Name);
                if (!key.Contains(q, StringComparison.Ordinal) || !Wanted(l.Type) || l.Type.Equals("Dungeon", StringComparison.Ordinal))
                    continue;
                if (PositionOf(atlas, l) is { } at)
                    found.Add((new Place(l.Name.Trim(), l.Type, at, null), key == q, l.Type.Equals("Portal", StringComparison.Ordinal)));
            }
        }

        if (found.Count == 0)
            throw new PlaceSearchException($"place '{query.Trim()}' not found in the Atlas (or no record says where it is)", Array.Empty<PlaceMatch>());

        // A portal named like a place is what portal:<name> is for.
        var pool = found.Any(f => !f.Portal) ? found.Where(f => !f.Portal).ToList() : found;
        if (pool.Any(f => f.Exact))
            pool = pool.Where(f => f.Exact).ToList();
        var distinct = new List<Place>();
        foreach (var (p, _, _) in pool)
            if (!distinct.Any(d => SamePlace(d, p)))
                distinct.Add(p);
        if (distinct.Count == 1)
            return distinct[0];
        if (near is { } n)
        {
            var onMap = distinct.Where(p => p.At is { At: not null } a && !Cells.IsIndoor(a.Cell)).ToList();
            if (onMap.Count > 0)
                return onMap.OrderBy(p => p.At!.Value.At!.Value.FlatDistanceTo(n)).First();
        }

        throw new PlaceSearchException(
            $"place '{query.Trim()}' matches {distinct.Count} places: {string.Join("; ", distinct.Take(8).Select(p => p.Describe()))}"
            + (distinct.Count > 8 ? "; ..." : "") + ".  Use the full name, --near <ew>,<ns>, or a cell:", Array.Empty<PlaceMatch>());
    }

    private static TripPos? PositionOf(NavAtlas atlas, MapLocation l)
    {
        if (PlaceSearch.DungeonCell(atlas, l) is { } cell)
            return l.Cell is { } c && c.Landcell == cell ? TripPos.Of(c) : new TripPos(cell, null);
        if (l.Cell is { } exact)
            return TripPos.Of(exact);
        if (l.At is not { } map)
            return null;
        return new TripPos(NavAtlas.CellOfId(null, l.CellId) ?? map.ToOutdoorCell().Landcell, map);
    }

    private static bool SamePlace(Place a, Place b)
    {
        if (PlaceSearch.Key(a.Name) != PlaceSearch.Key(b.Name))
            return false;
        if (a.Dungeon != null || b.Dungeon != null)
            return a.Dungeon == b.Dungeon;
        var (p, q) = (a.At!.Value, b.At!.Value);
        return p.Cell == q.Cell || p.At is { } x && q.At is { } y && x.FlatDistanceTo(y) <= PlaceSearch.SamePlaceMeters;
    }
}
