namespace RedoxExtensions.Nav;

public interface IIndoorPlanner
{
    bool IsDungeonLandblock(ushort landblock);

    bool CanPlan(CellPos start, CellPos goal);

    PathResult FindPath(CellPos start, CellPos goal, IndoorOptions options);

    double? WalkCost(CellPos start, CellPos goal);

    CellPos? Locate(WorldPoint p, ushort? landblockHint, out bool ambiguous);
}

public sealed class IndoorOptions
{
    public double ExtraClear { get; init; } = 0.5;
    public bool AllowDrops { get; init; }
    public IReadOnlyList<KeepOut> KeepOuts { get; init; } = Array.Empty<KeepOut>();
    public IReadOnlySet<ulong> BlockedDoorways { get; init; } = new HashSet<ulong>();
    public bool DensifyForVt { get; init; }
    public uint? GoalPortalToEnter { get; init; }
}

public readonly record struct KeepOut(CellPos Center, double Radius, string Reason, uint? ObjectId);

public static class IndoorPlanners
{
    private static IIndoorPlanner? _current;

    public static IIndoorPlanner? Current => _current;

    public static void Register(IIndoorPlanner planner) => _current = planner;
}

public static class NavRouter
{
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
        if (result.Status is PathStatus.Ok or PathStatus.Partial || planner == null
            || !(from.IsIndoor && to.IsIndoor) || !planner.CanPlan(from, to))
            return result;
        return planner.FindPath(from, to, indoor ?? new IndoorOptions());
    }

    private static PathResult Failure(PathStatus status, string note) => new() { Status = status, Note = note };
}
