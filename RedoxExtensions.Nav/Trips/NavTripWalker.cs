using RedoxExtensions.Nav.Indoor;

namespace RedoxExtensions.Nav.Trips;

/// <summary>
/// <see cref="ITripWalker"/> over the navmesh and the client dats.  A position of which only the cell is known gets its
/// spot from the dats when first planned to; with no dats its walks are guesses.
/// </summary>
public sealed class NavTripWalker : ITripWalker
{
    /// <summary>A cell's origin stands in for a spot in it in a lower bound; cells are about 10 m across.</summary>
    private const double OriginSlack = 10.0;

    /// <summary>A walk of which not even the ends are known: a short dungeon crossing.</summary>
    private const double GuessMeters = 100.0;

    private const double UnknownFactor = 1.5;

    private readonly NavData _data;
    private readonly IPathPlanner _mesh;
    private readonly IIndoorPlanner? _indoor;
    private readonly Dictionary<uint, CellPos?> _standIn = new();
    private readonly Dictionary<uint, WorldPoint?> _origin = new();

    public NavTripWalker(NavData data, IPathPlanner mesh, IIndoorPlanner? indoor)
    {
        _data = data;
        _mesh = mesh;
        _indoor = indoor;
    }

    public ushort Area(TripPos p)
    {
        if (!Cells.IsIndoor(p.Cell))
            return 0;
        var landblock = Cells.Landblock(p.Cell);
        // Without the position, a point in the middle of the landblock: Classify only needs it to fall inside or out.
        var at = p.At ?? new WorldPoint((landblock >> 8) * WorldPoint.LandblockMeters + 96, (landblock & 0xFF) * WorldPoint.LandblockMeters + 96);
        return _data.Classify(p.Cell, at) switch
        {
            LocationKind.Dungeon => landblock,
            LocationKind.BuildingInterior when _indoor != null => 0,
            _ => _data.Atlas.IsDungeonLandblock(landblock) ? landblock : (ushort)0,
        };
    }

    private CellPos? StandIn(uint cell)
    {
        if (!_standIn.TryGetValue(cell, out var at))
            _standIn[cell] = at = _indoor?.StandIn(cell);
        return at;
    }

    /// <summary>The position to plan to: the known point, its height from the dats in a building; else the cell's
    /// stand-in spot.  A dungeon's map coordinates are the entrance's, so only x/y in its own landblock count.</summary>
    public TripPos Resolve(TripPos p)
    {
        if (!Cells.IsIndoor(p.Cell))
            return p;
        if (p.At is { HasZ: true })
            return p;
        var standIn = StandIn(p.Cell);
        if (p.At is { } at && Area(p) == 0)
            return standIn is { } s ? p with { At = at with { Z = s.Z } } : p;
        return standIn is { } spot ? TripPos.Of(spot) : p with { At = null };
    }

    private WorldPoint? Approximate(TripPos p, out bool rough)
    {
        rough = false;
        if (p.At is { } at && (at.HasZ || !Cells.IsIndoor(p.Cell) || Area(p) == 0))
            return at;
        rough = true;
        if (_origin.TryGetValue(p.Cell, out var origin))
            return origin;
        if (_indoor is IndoorPathfinder dats)
            origin = dats.CellOrigin(p.Cell);
        else if (_indoor != null)
            origin = StandIn(p.Cell)?.ToWorld();
        _origin[p.Cell] = origin;
        return origin;
    }

    public double? Bound(TripPos from, TripPos to)
    {
        var a = Approximate(from, out var roughA);
        var b = Approximate(to, out var roughB);
        if (a is not { } p || b is not { } q)
            return 0;
        if (Area(from) == 0 && Area(to) == 0 && _data.SameLand(p, q) == false)
            return null;
        return Math.Max(0, p.FlatDistanceTo(q) - (roughA ? OriginSlack : 0) - (roughB ? OriginSlack : 0));
    }

    private TripWalk Guess(TripPos from, TripPos to, string why)
    {
        var meters = from.At is { } a && to.At is { } b ? a.FlatDistanceTo(b) * UnknownFactor
            : Approximate(from, out _) is { } c && Approximate(to, out _) is { } d ? c.FlatDistanceTo(d) * UnknownFactor
            : GuessMeters;
        return new TripWalk(meters, Unknown: true, Note: $"walk length unknown ({why}): a guess");
    }

    public TripWalk Walk(TripPos from, TripPos to, bool intoPortal)
    {
        var dungeon = Area(from) != 0;
        if (dungeon && _indoor == null)
            return Guess(from, to, "no AC client dats");
        var a = Resolve(from);
        var b = Resolve(to);
        if (a.CellPos is not { } start || b.CellPos is not { } end)
            return Guess(from, to, _indoor == null ? "no AC client dats" : "the dats give no floor in its cell");

        var options = new PathOptions { TargetPortal = intoPortal ? end.ToWorld() : null };
        var path = NavRouter.FindPath(_data, _mesh, start, end, options);
        if (path.Status != PathStatus.Ok)
            return new TripWalk(null, Why: path.Note.Length > 0 ? $"{path.Status}: {path.Note}" : path.Status.ToString());

        var through = path.Note.Contains("no way round the portals", StringComparison.Ordinal)
                      || path.Note.Contains("portal avoidance off", StringComparison.Ordinal);
        var nav = end.ToNav();
        return new TripWalk(path.Length3D, Warning: through
            ? FormattableString.Invariant($"the walk to {nav.Ns:0.00},{nav.Ew:0.00} (ns,ew) passes a portal it couldn't go round")
            : null);
    }
}
