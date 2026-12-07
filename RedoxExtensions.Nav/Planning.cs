namespace RedoxExtensions.Nav;

public interface IPathPlanner
{
    PathResult FindPath(WorldPoint from, WorldPoint to, PathOptions options);

    RayResult Raycast(WorldPoint from, WorldPoint to);

    bool WalkableStraight(WorldPoint from, WorldPoint to, IReadOnlyList<AvoidCircle>? circles = null);

    bool TrySnap(WorldPoint p, double reach, out WorldPoint ground);

    IReadOnlyList<double> FloorsAt(double x, double y);

    double WallDistance(WorldPoint ground, double max);

    int TilesRead { get; }
}

public readonly record struct RayResult(double Fraction, WorldPoint Hit, double NormalX, double NormalY);

public enum PathMode { Auto, Direct, Graph }

public enum PortalPolicy { Off, Avoid, Strict }

public enum AvoidKind { Portal, Blocked, Npc, Monster, Door, Static, Other }

public readonly record struct AvoidCircle(double X, double Y, double Radius, AvoidKind Kind, string Label, bool Hard);

public sealed class PathOptions
{
    public PathMode Mode { get; init; } = PathMode.Auto;
    public PortalPolicy Portals { get; init; } = PortalPolicy.Avoid;
    public WorldPoint? TargetPortal { get; init; }
    public double PortalRadius { get; init; } = 4.0;
    public IReadOnlyList<AvoidCircle> Avoid { get; init; } = Array.Empty<AvoidCircle>();
    public bool UseStaticAvoids { get; init; } = true;
    public bool UseManualLinks { get; init; } = true;
    public double WallClearance { get; init; } = 1.0;
    public bool AllowGaps { get; init; } = true;
    public bool AvoidBuildingFloors { get; init; }
    public double SnapRadius { get; init; } = 8.0;
    public int MaxCorners { get; init; } = 1024;
    public DetourGuard Guard { get; init; } = DetourGuard.Default;
}

public sealed record DetourGuard(double MaxRatio, double MaxExtraMeters, double ShortHopMeters)
{
    public static DetourGuard Default => new(3.0, 150.0, 40.0);

    public static DetourGuard None => new(double.PositiveInfinity, double.PositiveInfinity, 0);

    public bool Trips(double length2D, double straight) =>
        length2D > Math.Max(straight * MaxRatio, straight + MaxExtraMeters) && straight <= ShortHopMeters * 10;
}

public enum PathStatus { Ok, Partial, NoMeshAtStart, NoMeshAtGoal, NoPath, NoLand, Indoor, NoData }

public enum LegKind { Start, Mesh, Gap, ManualLink }

public enum CornerKind { Start, Turn, Bend, Pushed, Goal, Door, Drop, Portal, ExitOutdoors }

public readonly record struct PathCorner(WorldPoint At, LegKind LegIn, CornerKind Kind, uint Landcell = 0, string? Note = null);

public sealed class PathResult
{
    public PathStatus Status { get; init; }
    public IReadOnlyList<PathCorner> Corners { get; init; } = Array.Empty<PathCorner>();
    public double Length2D { get; init; }
    public double Length3D { get; init; }
    public double StraightDistance { get; init; }
    public double EndDistance { get; init; }
    public string Mode { get; init; } = "";
    public string Note { get; init; } = "";
    public int PortalsAvoided { get; init; }
    public int Bent { get; init; }
    public int Pushed { get; init; }
    public bool FellBack { get; init; }
    public int Gaps { get; init; }
    public bool DetourGuardTripped { get; init; }
    public double MinClearance { get; init; } = double.NaN;
    public IReadOnlyList<uint> Cells { get; init; } = Array.Empty<uint>();
    public long ElapsedMs { get; init; }
    public IReadOnlyList<string> ManualLinks { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AvoidAreasCrossed { get; init; } = Array.Empty<string>();

    public bool HasPath => Corners.Count >= 2 && Status is PathStatus.Ok or PathStatus.Partial;
}
