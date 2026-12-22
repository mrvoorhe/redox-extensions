using RedoxExtensions.Nav.Indoor;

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

    /// <summary>The ramp, steps or deck standing in outdoor cells that <paramref name="p"/> (an outdoor point with a
    /// height) is on, at least <c>RaisedMinRise</c> above the lowest floor of the objects round it; null when it is on
    /// the ground, or there are no dats.  The outdoor mesh can't be trusted on these.</summary>
    RaisedStructure? RaisedStructureAt(CellPos p) => null;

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

    /// <summary>Walk to and from a point on a raised outdoor structure (see <see cref="IIndoorPlanner.RaisedStructureAt"/>)
    /// over its own floors: the mesh to its foot, the indoor engine up it.  Off, the mesh plans all of it.</summary>
    public bool RaisedStructures { get; init; } = true;

    /// <summary>When the mesh walk to or from a building cell climbs (<see cref="NavRouter.ClimbsAtLeast"/> metres in all),
    /// plan the walk with the indoor engine (through the building's doorway) and take it when it is found: the mesh has the
    /// stairs' floors but walks their inside corners.  Off by default: it changes walks that plan today.</summary>
    public bool IndoorClimbs { get; init; }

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

        var result = OutdoorLeg(mesh, planner, from.ToWorld(), to.ToWorld(), !from.IsIndoor, !to.IsIndoor, options, indoor ?? new IndoorOptions());
        if (result.Status is PathStatus.Ok && planner != null && indoor is { IndoorClimbs: true } && (from.IsIndoor || to.IsIndoor)
            && Climb(result) >= ClimbsAtLeast)
        {
            var inside = from.IsIndoor && to.IsIndoor ? (planner.CanPlan(from, to) ? planner.FindPath(from, to, indoor) : null)
                : from.IsIndoor != to.IsIndoor ? Stitch(mesh, planner, from, to, options, indoor) : null;
            if (inside?.Status == PathStatus.Ok)
                return inside;
        }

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
            var outdoorLeg = from.IsIndoor
                ? OutdoorLeg(mesh, planner, outside, to.ToWorld(), true, true, options, indoor)
                : OutdoorLeg(mesh, planner, from.ToWorld(), outside, true, true, options, indoor);
            if (outdoorLeg.Status != PathStatus.Ok)
                continue;
            var joined = Join(from.IsIndoor ? indoorLeg : outdoorLeg, from.IsIndoor ? outdoorLeg : indoorLeg, outside, from.IsIndoor);
            if (best == null || joined.Length3D < best.Length3D)
                best = joined;
        }

        return best;
    }

    /// <summary>The climb (sum of the rises) of a walk at which <see cref="IndoorOptions.IndoorClimbs"/> plans it again.</summary>
    public const double ClimbsAtLeast = 0.8;

    private static double Climb(PathResult r)
    {
        double up = 0;
        for (var i = 1; i < r.Corners.Count; i++)
            up += Math.Max(0, r.Corners[i].At.Z - r.Corners[i - 1].At.Z);
        return up;
    }

    /// <summary>The mesh walk between two points, except where one of them (not both) is on a raised outdoor structure, a
    /// ramp, steps or a deck: the outdoor mesh has no sound floors there.  Then the mesh walk goes to the structure's foot
    /// and the indoor engine climbs it, the foot nearest the other end that both can reach winning.  The mesh walk stays when
    /// no foot works, and for every point that is on the ground.</summary>
    internal static PathResult OutdoorLeg(IPathPlanner mesh, IIndoorPlanner? planner, WorldPoint from, WorldPoint to, bool fromOutdoor, bool toOutdoor,
                                         PathOptions options, IndoorOptions indoor)
    {
        if (planner == null || !indoor.RaisedStructures || !(from.HasZ && to.HasZ))
            return mesh.FindPath(from, to, options);
        var goalOn = toOutdoor ? planner.RaisedStructureAt(to.ToOutdoorCell()) : null;
        var startOn = goalOn == null && fromOutdoor ? planner.RaisedStructureAt(from.ToOutdoorCell()) : null;
        var structure = goalOn ?? startOn;
        if (structure == null)
            return mesh.FindPath(from, to, options);

        PathResult? best = null;
        foreach (var foot in structure.Feet(goalOn != null ? from : to))
        {
            PathResult? first, second;
            if (goalOn != null)
            {
                first = mesh.FindPath(from, foot, options);
                second = first.Status == PathStatus.Ok ? structure.Walk(foot, to, indoor) : null;
            }
            else
            {
                first = structure.Walk(from, foot, indoor);
                second = first.Status == PathStatus.Ok ? mesh.FindPath(foot, to, options) : null;
            }

            if (first.Status != PathStatus.Ok || second is not { Status: PathStatus.Ok })
                continue;
            var joined = JoinAtFoot(first, second);
            if (best == null || joined.Length3D < best.Length3D)
                best = joined;
        }

        return best ?? mesh.FindPath(from, to, options);
    }

    /// <summary>Two walks that meet at a point (the end of the first is the start of the second), as one.</summary>
    private static PathResult JoinAtFoot(PathResult first, PathResult second)
    {
        var corners = new List<PathCorner>(first.Corners);
        corners[^1] = corners[^1] with { Kind = CornerKind.Turn };
        // The second walk's first step off the foot is a hop of a body's width at most: one point per corner, not two.
        var skip = second.Corners.Count > 2 && second.Corners[1].At.FlatDistanceTo(corners[^1].At) < 0.9
                   && Math.Abs(second.Corners[1].At.Z - corners[^1].At.Z) <= 0.4 ? 2 : 1;
        corners.AddRange(second.Corners.Skip(skip));
        double len2 = 0, len3 = 0;
        for (var i = 1; i < corners.Count; i++)
        {
            len2 += corners[i - 1].At.FlatDistanceTo(corners[i].At);
            len3 += corners[i - 1].At.DistanceTo(corners[i].At);
        }

        static double Least(double a, double b) => double.IsNaN(a) ? b : double.IsNaN(b) ? a : Math.Min(a, b);
        return new PathResult
        {
            Status = PathStatus.Ok,
            Mode = $"{first.Mode}+{second.Mode}",
            Corners = corners,
            Length2D = len2,
            Length3D = len3,
            StraightDistance = corners[0].At.FlatDistanceTo(corners[^1].At),
            MinClearance = Least(first.MinClearance, second.MinClearance),
            ClimbClearance = Least(first.ClimbClearance, second.ClimbClearance),
            LegsBent = first.LegsBent + second.LegsBent,
            Cells = first.Cells.Concat(second.Cells).ToList(),
            Note = "over a raised outdoor structure",
            ElapsedMs = first.ElapsedMs + second.ElapsedMs,
            PortalsAvoided = first.PortalsAvoided + second.PortalsAvoided,
        };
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
