namespace RedoxExtensions.Nav;

public interface IIndoorPlanner
{
    bool IsDungeonLandblock(ushort landblock);

    /// <summary>An indoor cell that is not a building cell (EnvCell without SeenOutside).</summary>
    bool IsDungeonCell(uint landcell);

    bool CanPlan(CellPos start, CellPos goal);

    PathResult FindPath(CellPos start, CellPos goal, IndoorOptions options);

    double? WalkCost(CellPos start, CellPos goal);

    CellPos? Locate(WorldPoint p, ushort? landblockHint, out bool ambiguous);

    /// <summary>Where to stand in <paramref name="landcell"/> when only the cell is known (an Atlas place inside a
    /// dungeon): its most open floor spot that can be walked onto from the cells around it (not the raised floor behind a
    /// bar), the one nearest the middle of those on a tie.  Null when the cell has no floor or no data.</summary>
    CellPos? StandIn(uint landcell);

    /// <summary>The building doorways to outdoors in a landblock: a point just inside and one just outside each.</summary>
    IReadOnlyList<(CellPos Inside, WorldPoint Outside)> OutdoorExits(ushort landblock);

    /// <summary>The doorway whose centre is nearest <paramref name="p"/> (flat, within <paramref name="maxMeters"/>; with a
    /// Z on both, within 2.5 m of height) in the cells of <paramref name="landblock"/>: a door object's position goes in,
    /// the doorway it stands in comes out.  <paramref name="p"/> is in world coordinates, like the nav's ew/ns, so a
    /// dungeon's cell-local coordinates are re-based by the landblock.  Null when none is near or there is no data.</summary>
    DoorwayRef? DoorwayNear(ushort landblock, WorldPoint p, double maxMeters);
}

/// <summary>A doorway between two cells.  <see cref="Key"/> is what <see cref="IndoorOptions.BlockedDoorways"/> and
/// <see cref="IndoorOptions.RememberedDoors"/> use; <see cref="Center"/> is the middle of its opening at floor height.</summary>
public readonly record struct DoorwayRef(ulong Key, uint CellA, uint CellB, WorldPoint Center)
{
    /// <summary>The key of the doorway between two cells, in either order.</summary>
    public static ulong KeyOf(uint a, uint b) => a < b ? ((ulong)a << 32) | b : ((ulong)b << 32) | a;
}

public sealed class IndoorOptions
{
    public double ExtraClear { get; init; } = 0.5;
    public bool AllowDrops { get; init; }

    /// <summary>Where a walk climbs (stairs, ramps, and the landings and turns beside them), the clearance in metres from
    /// walls and drop edges its corners aim for where the strip allows, else the middle of what there is.  0 walks
    /// climbs like flat floor.</summary>
    public double ClimbClearance { get; init; } = 1.0;
    public IReadOnlyList<KeepOut> KeepOuts { get; init; } = Array.Empty<KeepOut>();
    public IReadOnlySet<ulong> BlockedDoorways { get; init; } = new HashSet<ulong>();
    public bool DensifyForVt { get; init; }
    public uint? GoalPortalToEnter { get; init; }

    /// <summary>Doorways (<see cref="DoorwayRef.Key"/>) with a door the walker has seen, to the door's name: the plan puts a
    /// <see cref="CornerKind.Door"/> corner 1.2 m before each it crosses (Plan-IndoorPathing 5.3 step 8, 5.6).</summary>
    public IReadOnlyDictionary<ulong, string> RememberedDoors { get; init; } = new Dictionary<ulong, string>();
}

public readonly record struct KeepOut(CellPos Center, double Radius, string Reason, uint? ObjectId);

public static class IndoorPlanners
{
    private static IIndoorPlanner? _current;

    public static IIndoorPlanner? Current => _current;

    public static void Register(IIndoorPlanner? planner) => _current = planner;
}

public static class NavRouter
{
    private const int ExitsTried = 4;

    public static PathResult FindPath(NavData data, IPathPlanner mesh, CellPos from, CellPos to, PathOptions options,
                                      IndoorOptions? indoor = null)
    {
        var fromKind = data.Classify(from.Landcell, from.ToWorld());
        var toKind = data.Classify(to.Landcell, to.ToWorld());
        var planner = IndoorPlanners.Current;

        if (fromKind == LocationKind.NoData || toKind == LocationKind.NoData)
            return Failure(PathStatus.NoData, "no navmesh tiles there");

        if (fromKind == LocationKind.Dungeon || toKind == LocationKind.Dungeon)
        {
            if (planner == null)
                return Failure(PathStatus.Indoor, "dungeon: no indoor planner registered");
            if (from.Landblock != to.Landblock)
                return Failure(PathStatus.Indoor, "different areas: use the trip planner");
            return planner.FindPath(from, to, indoor ?? new IndoorOptions());
        }

        var result = mesh.FindPath(from.ToWorld(), to.ToWorld(), options);
        if (result.Status is PathStatus.Ok || planner == null)
            return result;

        if (from.IsIndoor && to.IsIndoor && planner.CanPlan(from, to))
        {
            var inside = planner.FindPath(from, to, indoor ?? new IndoorOptions());
            if (inside.Status == PathStatus.Ok || result.Status != PathStatus.Partial)
                return inside;
        }
        else if (from.IsIndoor != to.IsIndoor)
        {
            var stitched = Stitch(mesh, planner, from, to, options, indoor ?? new IndoorOptions());
            if (stitched != null)
                return stitched;
        }

        return result;
    }

    /// <summary>A building cell to outdoors (or back): the indoor path to an exit doorway, then the outdoor mesh from just
    /// outside it, joined at an ExitOutdoors corner.  The exits nearest the indoor end are tried; the shortest wins.</summary>
    private static PathResult? Stitch(IPathPlanner mesh, IIndoorPlanner planner, CellPos from, CellPos to, PathOptions options, IndoorOptions indoor)
    {
        var inEnd = from.IsIndoor ? from : to;
        var outEnd = from.IsIndoor ? to : from;
        var exits = planner.OutdoorExits(inEnd.Landblock)
            .OrderBy(e => e.Inside.ToWorld().FlatDistanceTo(inEnd.ToWorld()) + e.Outside.FlatDistanceTo(outEnd.ToWorld()))
            .Take(ExitsTried);
        PathResult? best = null;
        foreach (var (inside, outside) in exits)
        {
            var a = from.IsIndoor ? planner.FindPath(from, inside, indoor) : null;
            var b = to.IsIndoor ? planner.FindPath(inside, to, indoor) : null;
            var indoorLeg = a ?? b!;
            if (indoorLeg.Status != PathStatus.Ok)
                continue;
            var outdoorLeg = from.IsIndoor ? mesh.FindPath(outside, to.ToWorld(), options) : mesh.FindPath(from.ToWorld(), outside, options);
            if (outdoorLeg.Status != PathStatus.Ok)
                continue;
            var joined = Join(from.IsIndoor ? indoorLeg : outdoorLeg, from.IsIndoor ? outdoorLeg : indoorLeg, outside, from.IsIndoor);
            if (best == null || joined.Length3D < best.Length3D)
                best = joined;
        }

        return best;
    }

    private static PathResult Join(PathResult first, PathResult second, WorldPoint outside, bool exiting)
    {
        var corners = new List<PathCorner>(first.Corners);
        if (exiting)
        {
            corners[^1] = corners[^1] with { Kind = CornerKind.Turn };
            corners.Add(new PathCorner(outside, LegKind.Mesh, CornerKind.ExitOutdoors));
            corners.AddRange(second.Corners.Skip(1));
        }
        else
        {
            corners[^1] = new PathCorner(outside, corners[^1].LegIn, CornerKind.ExitOutdoors);
            corners.AddRange(second.Corners.Select((c, i) => i == 0 ? c with { Kind = CornerKind.Turn } : c));
        }

        double len2 = 0, len3 = 0;
        for (var i = 1; i < corners.Count; i++)
        {
            len2 += corners[i - 1].At.FlatDistanceTo(corners[i].At);
            len3 += corners[i - 1].At.DistanceTo(corners[i].At);
        }

        return new PathResult
        {
            Status = PathStatus.Ok,
            Mode = $"{first.Mode}+{second.Mode}",
            Corners = corners,
            Length2D = len2,
            Length3D = len3,
            StraightDistance = corners[0].At.FlatDistanceTo(corners[^1].At),
            MinClearance = double.IsNaN(first.MinClearance) ? second.MinClearance
                : double.IsNaN(second.MinClearance) ? first.MinClearance : Math.Min(first.MinClearance, second.MinClearance),
            ClimbClearance = double.IsNaN(first.ClimbClearance) ? second.ClimbClearance
                : double.IsNaN(second.ClimbClearance) ? first.ClimbClearance : Math.Min(first.ClimbClearance, second.ClimbClearance),
            LegsBent = first.LegsBent + second.LegsBent,
            Cells = first.Cells.Concat(second.Cells).ToList(),
            Note = "stitched through a building doorway",
            ElapsedMs = first.ElapsedMs + second.ElapsedMs,
            PortalsAvoided = first.PortalsAvoided + second.PortalsAvoided,
        };
    }

    private static PathResult Failure(PathStatus status, string note) => new() { Status = status, Note = note };
}
