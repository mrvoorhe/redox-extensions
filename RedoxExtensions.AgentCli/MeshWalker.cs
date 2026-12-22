using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli;

/// <summary>Time for the walker: the real clock in rectl, a virtual one in the tests.</summary>
internal interface IWalkClock
{
    long Now { get; }

    void Sleep(int ms);
}

/// <summary>How <c>--into-portal</c> enters the portal (Plan-MeshWalking 7).</summary>
internal enum PortalUse
{
    /// <summary>Walk in; use it when that doesn't teleport (landscape portals), else walk to 2 m and use.</summary>
    Auto,

    /// <summary>Always walk to 2 m and use it.</summary>
    First,

    /// <summary>Only walk in and nudge, like a VT nav.</summary>
    Never,
}

/// <summary>The tunables of a mesh walk (Plan-MeshWalking 5.1, 6.2).</summary>
internal sealed record MeshWalkOptions
{
    /// <summary>Arrival radius at the last point (--radius).</summary>
    public double Radius { get; init; } = 1.5;

    /// <summary>A corner is passed within this many meters (smaller than RynthNav's 1.5: look-ahead does the rest).</summary>
    public double CornerReach { get; init; } = 1.0;

    /// <summary>A corner is passed early, from this far out, once the next one is straight-line walkable.</summary>
    public double Lookahead { get; init; } = 8;

    /// <summary>A corner whose turn is over this many degrees is sharp.</summary>
    public double SharpTurnDegrees { get; init; } = 75;

    /// <summary>Within this many meters of a sharp corner the run limit drops to <see cref="SharpRunOffDegrees"/>.</summary>
    public double SharpCornerMeters { get; init; } = 4;

    public double SharpRunOffDegrees { get; init; } = 15;

    /// <summary>Stuck on the mesh: under this many meters in <see cref="MeshStuckMs"/> while running.</summary>
    public double MeshStuckMeters { get; init; } = 0.6;

    public int MeshStuckMs { get; init; } = 1200;

    /// <summary>Stuck on a straight fallback walk (--stuck).</summary>
    public double FallbackStuckMeters { get; init; } = Cli.StuckMeters;

    public int FallbackStuckMs { get; init; } = 3000;

    /// <summary>--timeout per leg; 0 = auto, max(60 s, 3 * planned length / 10 m/s).</summary>
    public int LegTimeoutMs { get; init; }

    public int PollMs { get; init; } = Cli.MovePollMs;

    public int SettleMs { get; init; } = Cli.MoveSettleMs;

    /// <summary>--fallback straight (default) or none.</summary>
    public bool FallbackStraight { get; init; } = true;

    public bool AllowDetour { get; init; }

    /// <summary>--avoid-buildings: keep the path off building floors where there is another way.</summary>
    public bool AvoidBuildings { get; init; }

    public PortalPolicy Portals { get; init; } = PortalPolicy.Avoid;

    public double WallClearance { get; init; } = 1.0;

    /// <summary>The last point is a portal to walk into; arriving there is a teleport.</summary>
    public bool IntoPortal { get; init; }

    /// <summary>Height of the last point in meters, NaN for the lowest floor.</summary>
    public double GoalZ { get; init; } = double.NaN;

    /// <summary>The arrival height check when the goal has a Z.</summary>
    public double ZTolerance { get; init; } = 2.0;

    /// <summary>Progress: this much better along the path resets the watchdog.</summary>
    public double ProgressMeters { get; init; } = 3;

    public int NoProgressMs { get; init; } = 20000;

    /// <summary>Pushed off the path: over this many meters across for <see cref="CrossTrackMs"/> means a replan.</summary>
    public double CrossTrackMeters { get; init; } = 4;

    public int CrossTrackMs { get; init; } = 1000;

    public int MaxReplans { get; init; } = 6;

    /// <summary>A flat jump over this many meters between two polls is a teleport.</summary>
    public double TeleportMeters { get; init; } = 50;

    /// <summary>After reaching a portal, how long to wait for the teleport.</summary>
    public int PortalWaitMs { get; init; } = 2000;

    /// <summary>--replans: stuck tries per leg (3 m of progress resets them).</summary>
    public int Replans { get; init; } = 4;

    /// <summary>--obstacles: world classes taken as soft obstacles (Npc, Monster); empty = none.</summary>
    public IReadOnlyCollection<string> Obstacles { get; init; } = new[] { "Npc" };

    /// <summary>--doors on: try <c>/ub usel Door</c> when stuck next to a door.</summary>
    public bool Doors { get; init; } = true;

    public PortalUse PortalUse { get; init; } = PortalUse.Auto;

    /// <summary>Pause after <c>/ub usel Door</c>, the one our metas use.</summary>
    public int DoorWaitMs { get; init; } = 800;

    public int MaxDoorTries { get; init; } = 2;

    /// <summary>The unstick drive, at most this long.</summary>
    public int UnstickMs { get; init; } = 1600;

    /// <summary>The world is fetched again this often while following.</summary>
    public int WorldRefreshMs { get; init; } = 5000;

    /// <summary>A blocked spot is 3.5 m ahead of the last drive heading, 2.5 m wide, at most 12 of them.</summary>
    public double BlockedAheadMeters { get; init; } = 3.5;

    public double BlockedRadius { get; init; } = 2.5;

    public int MaxBlocked { get; init; } = 12;

    /// <summary>A monster block lasts this long (they move).</summary>
    public int MonsterBlockMs { get; init; } = 20000;

    /// <summary>The wait after a use of the portal.</summary>
    public int PortalUseWaitMs { get; init; } = 5000;

    /// <summary>The wait for a teleport after the first use when the use came first (retry once after this).</summary>
    public int PortalRetryMs { get; init; } = 3000;

    /// <summary>--goal-cell: the indoor cell of the last point; null = locate it (Plan-IndoorPathing 5.7).</summary>
    public uint? GoalCell { get; init; }

    /// <summary>Indoors a blocked spot is this wide (corridors are narrow), and a live portal a keep-out this wide.</summary>
    public double IndoorBlockedRadius { get; init; } = 1.0;

    public double IndoorPortalRadius { get; init; } = 1.5;

    /// <summary>The portal keep-out when the wide one leaves no way: 1 m kept the lane 1.7 m from a portal, and a
    /// little drift walked into it (Facility Hub, Olthoi Warrior Nest).</summary>
    public double IndoorPortalRadiusTight { get; init; } = 1.0;

    /// <summary>An NPC or monster indoors: about a body (the 1.2 m used outdoors closes a Halls corridor).</summary>
    public double IndoorCreatureRadius { get; init; } = 0.6;

    /// <summary>Indoors a corner counts as reached this near (or once passed): turning a meter early at a doorway
    /// clips the wall's corner (the first turn below the Halls drop, 2026-12-04).</summary>
    public double IndoorCornerReach { get; init; } = 0.5;

    /// <summary>A corner to stop at indoors (a door to open, a sharp turn) is reached within this: the shortest tap of
    /// the forward key moves a fast character 1.7 m (measured), so a closer stop is luck.</summary>
    public double IndoorStopReach { get; init; } = 1.0;

    /// <summary>After <see cref="IndoorStopPatienceMs"/> within 3 m of a door's corner, this is near enough to use it.</summary>
    public double IndoorStopReachLate { get; init; } = 2.0;
    public int IndoorStopPatienceMs { get; init; } = 3000;

    /// <summary>Setting off this often from one spot (0.3 m) is being stuck.  Near a point to stop at the forward taps are
    /// shorter than a poll, so each is a new start, and the stuck watch only sees runs.</summary>
    public int StuckTaps { get; init; } = 15;

    /// <summary>Indoors a turn over this many degrees is stopped at, not run through: at 11 m/s the poll and the key take
    /// him 1-2 m past it, off a stair landing (Facility Hub 8A02015E: onto the next flight, wedged) or into a portal.</summary>
    public double IndoorStopTurnDegrees { get; init; } = 60;

    /// <summary>The turn at an indoor corner is measured between the ways this far before and after it, so that two
    /// close corners count as the one turn they are.</summary>
    public double IndoorTurnSpan { get; init; } = 2;
}

/// <summary>A spot a stuck event marked and plans round.  <c>Kind</c> is blocked, monster, npc or door.</summary>
internal sealed record StuckSpot(WorldPoint At, double Radius, string Kind, string Why);

/// <summary>What one leg (the walk to one point of <c>go to</c>) planned and did.</summary>
internal sealed class MeshLegReport
{
    public WorldPoint To { get; init; }

    public PathResult Plan { get; set; }

    /// <summary>The corners followed last.</summary>
    public IReadOnlyList<PathCorner> Corners { get; set; } = Array.Empty<PathCorner>();

    public int Replans { get; set; }

    public List<StuckSpot> Blocked { get; } = new();

    public int DoorsUsed { get; set; }

    /// <summary>"indoor" or "nomesh" when a straight walk stood in for a mesh path.</summary>
    public string Fallback { get; set; }

    public bool PortalFellBack { get; set; }

    /// <summary>Stuck tries used on this leg (doors don't count).</summary>
    public int Tries { get; set; }

    /// <summary>--into-portal: walk, use or walk+use; null when not entered by the walker.</summary>
    public string PortalEntry { get; set; }

    /// <summary>--into-portal: how many times <c>/ub usel</c> was sent for the portal.</summary>
    public int PortalUses { get; set; }

    /// <summary>Planned and walked outcome: arrived, passed, stuck, timeout, portaled, teleported, noLand, indoor,
    /// noMesh, detour, wrongFloor, portalNoTeleport, cancelled, bridge; "planned" for a plan-only leg.</summary>
    public string Outcome { get; set; }

    public double Distance { get; set; }

    public string Hint { get; set; }

    public double ElapsedMs { get; set; }
}

internal sealed class MeshWalkResult
{
    public List<MeshLegReport> Legs { get; } = new();

    public Cli.Pose Start { get; set; }

    public Cli.Pose End { get; set; }

    /// <summary>Null when the walk went to the end.</summary>
    public string Outcome { get; set; }

    public bool PlanOnly { get; set; }

    public bool Cancelled { get; set; }

    /// <summary>The exit code to end with when the bridge failed (a pose read), else null.</summary>
    public int? BridgeExit { get; set; }

    /// <summary>The plugin's response when it refused a key.</summary>
    public JsonObject Refusal { get; set; }

    public long Ms { get; set; }

    public double? Speed { get; set; }

    /// <summary>Problems that didn't stop the walk (the learned log could not be written).</summary>
    public List<string> Warnings { get; } = new();

    public bool Succeeded => this.Outcome is null or "teleported" && !this.Cancelled && this.BridgeExit == null && this.Refusal == null;
}

/// <summary>
/// Walks a character along RynthNav navmesh paths with <see cref="KeySteerer"/> (Plan-MeshWalking 6.2).  Each leg
/// (one point of <c>go to</c>) has the states Plan, Follow, Fallback and Done: Plan finds a path from the real pose; Follow
/// chases its corners; Fallback walks straight at the goal when there is no mesh path.  A stuck event (6.3) opens a door,
/// marks a blocked spot, steps aside and plans again, up to <c>--replans</c> times; live portals, NPCs and monsters from the
/// bridge's <c>world</c> are circles to plan round (6.6, <see cref="WorldObstacles"/>); <c>--into-portal</c> enters the portal
/// by the portal policy (7).
/// </summary>
internal sealed class MeshWalker
{
    private readonly NavData _data;
    private readonly IPathPlanner _planner;
    private readonly IPoseSource _poses;
    private readonly KeySteerer _steerer;
    private readonly IWalkClock _clock;
    private readonly MeshWalkOptions _options;
    private readonly Func<bool> _cancelled;
    private readonly IWorldQuery _world;
    private readonly IGameCommands _commands;
    private readonly WorldObstacles _obstacles;
    private readonly ILearnedLog _learned;
    private readonly List<string> _warnings = new();
    private readonly List<Blocked> _blocked = new();
    private readonly List<AvoidCircle> _npcSoft = new();
    private readonly List<long> _monsterBlocks = new();
    private List<AvoidCircle> _worldHard = new();
    private List<AvoidCircle> _worldSoft = new();

    /// <summary>The height of the world's soft circles and of the NPCs marked when stuck, where known.</summary>
    private readonly Dictionary<AvoidCircle, double> _softZ = new();
    private List<WorldObject> _worldPortals = new();
    private WorldPoint? _intoPortalGoal;
    private int _side = 1;
    private Cli.Pose _pose;
    private long _poseAt;
    private bool _teleported;
    private int? _bridgeExit;
    private JsonObject _refusal;

    public MeshWalker(NavData data, IPathPlanner planner, IPoseSource poses, KeySteerer steerer, IWalkClock clock,
        MeshWalkOptions options, Func<bool> cancelled = null, IWorldQuery world = null, IGameCommands commands = null,
        ILearnedLog learned = null)
    {
        this._data = data;
        this._planner = planner;
        this._poses = poses;
        this._steerer = steerer;
        this._clock = clock;
        this._options = options;
        this._cancelled = cancelled ?? (() => false);
        this._world = world;
        this._commands = commands;
        this._learned = learned;
        if (world != null)
            this._obstacles = new WorldObstacles(world, data, options.Obstacles);
    }

    /// <summary>Circles to plan round on top of the walk's own (blocked spots, the world's portals, NPCs and monsters).</summary>
    public List<AvoidCircle> Circles { get; } = new();

    private sealed record Blocked(AvoidCircle Circle, long Expires, double Z);

    /// <summary>What one leg has used up: stuck tries, door tries, and where to pick up again.</summary>
    private sealed class LegState
    {
        public int Tries;
        public int DoorTries;
        public double Anchor = double.NaN;
        public int LastIdx = 1;
        public string StuckWhy = "";
        public bool StuckOnGap;
        public int WorldReplans;
    }

    private enum WalkState { Plan, Follow, Fallback, Done }

    private enum FollowEnd
    {
        Arrived, Stuck, Timeout, Portaled, Teleported, PortalNoTeleport, Replan, WorldReplan, WrongFloor, Cancelled, Bridge, Refused,
        MeshReached, StraightLimit,
    }

    private enum StuckAction { Replan, Resume, GiveUp, End }

    private readonly record struct StuckResult(StuckAction Action, FollowEnd End = FollowEnd.Stuck);

    private enum DriveEnd { Done, Timeout, Teleport, Bridge, Refused, Cancelled }

    private const int MaxWorldReplans = 10;
    private const double WorldReplanMeters = 10;
    private const double ClassifyMeters = 6;
    private const double DoorMeters = 4;
    private const double DoorBearing = 60;
    private const double BlockerMeters = 3;
    private const double BlockerBearing = 90;
    private const double NearMeters = 3;
    private const double PortalStuckMeters = 3;
    private const double PortalMeters = 5;
    private const long MonsterBlockWindowMs = 30000;
    private const int TeleportPollMs = 250;

    private static WorldPoint AtPose(Cli.Pose pose) => new(pose.WorldX, pose.WorldY, pose.Z);

    /// <summary>A keep-out this near the start or goal (beyond its radius) is left out: the body must fit beside it.</summary>
    private const double EndMargin = 0.6;

    /// <summary>Is <paramref name="at"/> beyond <paramref name="corner"/> along the segment from <paramref name="prev"/>,
    /// and within 2 m of it?</summary>
    private static bool Passed(WorldPoint prev, WorldPoint corner, WorldPoint at)
    {
        double sx = corner.X - prev.X, sy = corner.Y - prev.Y;
        double ax = at.X - corner.X, ay = at.Y - corner.Y;
        return sx * ax + sy * ay > 0 && ax * ax + ay * ay < 4;
    }

    private static bool IsIndoorCell(uint landcell) => (landcell & 0xFFFF) >= 0x100;

    private bool Indoors => IsIndoorCell(this._pose.Landcell);

    /// <summary>Where a corner is, as a cell position: its indoor cell when it has one, else the outdoor cell.</summary>
    private static CellPos CornerCell(PathCorner c)
    {
        if (!IsIndoorCell(c.Landcell))
            return c.At.ToOutdoorCell();
        var lb = c.Landcell >> 16;
        return new CellPos(c.Landcell, c.At.X - (lb >> 8) * WorldPoint.LandblockMeters, c.At.Y - (lb & 0xFF) * WorldPoint.LandblockMeters, c.At.Z);
    }

    private static string JoinHint(string a, string b) => string.IsNullOrEmpty(a) ? b : a.Contains(b) ? a : a + "; " + b;

    /// <summary>Every circle to plan round: the caller's, the live blocked spots, the world's, the NPCs that blocked us.</summary>
    private AvoidCircle[] AllCircles()
    {
        var now = this._clock.Now;
        this._blocked.RemoveAll(b => b.Expires <= now);
        return this.Circles.Concat(this._blocked.Select(b => b.Circle)).Concat(this._worldHard).Concat(this._worldSoft).Concat(this._npcSoft).ToArray();
    }

    private AvoidCircle[] HardCircles() => this.AllCircles().Where(c => c.Hard).ToArray();

    /// <summary>One <c>world</c> request; returns the hard circles that weren't there last time.</summary>
    private List<AvoidCircle> RefreshWorld(WorldPoint at)
    {
        var added = new List<AvoidCircle>();
        if (this._obstacles == null)
            return added;
        var snapshot = this._obstacles.Fetch(at, this._intoPortalGoal);
        if (snapshot == null)
            return added;
        var known = new HashSet<string>(this._worldHard.Select(WorldObstacles.Key));
        added.AddRange(snapshot.Hard.Where(c => !known.Contains(WorldObstacles.Key(c))));
        this._worldHard = snapshot.Hard;
        this._worldSoft = snapshot.Soft;
        foreach (var (c, z) in snapshot.Z)
            this._softZ[c] = z;
        this._worldPortals = snapshot.Portals;
        return added;
    }

    /// <summary>Plans each leg from the previous point (the first from the current pose) and walks nowhere.</summary>
    public MeshWalkResult PlanOnly(IReadOnlyList<WorldPoint> points)
    {
        var result = new MeshWalkResult { PlanOnly = true };
        var clock = this._clock.Now;
        if (!this._poses.TryRead(out var pose, out var exit))
        {
            result.BridgeExit = exit;
            return result;
        }

        this._pose = pose;
        result.Start = result.End = pose;
        this._intoPortalGoal = this._options.IntoPortal && points.Count > 0 ? this.GoalFor(points, points.Count - 1) : null;
        this.RefreshWorld(AtPose(pose)); // the same portals and NPCs the walk's first plan would see
        var from = new CellPos(pose.Landcell, pose.X, pose.Y, pose.Z);
        for (var i = 0; i < points.Count; i++)
        {
            var leg = new MeshLegReport { To = this.GoalFor(points, i) };
            leg.Distance = AtPose(pose).FlatDistanceTo(leg.To);
            var plan = this.PlanLeg(from, leg.To, i == points.Count - 1);
            leg.Plan = plan;
            leg.Corners = plan.Corners;
            leg.PortalFellBack = plan.FellBack;
            leg.Outcome = this.PlanFailure(plan, leg);
            if (leg.Outcome == "noMesh" && this.StrictRefusal(plan))
                leg.Hint = JoinHint(leg.Hint, plan.Note);
            result.Legs.Add(leg);
            if (leg.Outcome != "planned")
            {
                result.Outcome = leg.Outcome;
                break;
            }

            from = CornerCell(plan.Corners[^1]);
        }

        result.Ms = this._clock.Now - clock;
        return result;
    }

    /// <summary>Walks the points in turn: each is a via point, planned when its leg starts from the real pose.</summary>
    public MeshWalkResult Run(IReadOnlyList<WorldPoint> points)
    {
        var result = new MeshWalkResult();
        var began = this._clock.Now;
        if (!this._poses.TryRead(out var pose, out var exit))
        {
            result.BridgeExit = exit;
            return result;
        }

        this._pose = pose;
        this._poseAt = this._clock.Now;
        result.Start = pose;
        this._intoPortalGoal = this._options.IntoPortal && points.Count > 0 ? this.GoalFor(points, points.Count - 1) : null;
        try
        {
            this.ScanDoors(points);
            for (var i = 0; i < points.Count; i++)
            {
                var leg = this.WalkLeg(this.GoalFor(points, i), i == points.Count - 1);
                result.Legs.Add(leg);
                if (leg.Outcome is "cancelled")
                {
                    result.Cancelled = true;
                    result.Outcome = "cancelled";
                    break;
                }

                if (leg.Outcome is "bridge")
                {
                    result.BridgeExit = this._bridgeExit ?? Cli.ExitFailed;
                    result.Refusal = this._refusal;
                    result.Outcome = "bridge";
                    break;
                }

                if (leg.Outcome is not ("arrived" or "passed"))
                {
                    result.Outcome = leg.Outcome;
                    break;
                }
            }
        }
        finally
        {
            this._steerer.ReleaseAll();
        }

        result.End = this._pose;
        result.Warnings.AddRange(this._warnings);
        result.Ms = this._clock.Now - began;
        result.Speed = this._steerer.Speed;
        return result;
    }

    private WorldPoint GoalFor(IReadOnlyList<WorldPoint> points, int i) =>
        i == points.Count - 1 && !double.IsNaN(this._options.GoalZ) ? points[i] with { Z = this._options.GoalZ } : points[i];

    private PathResult PlanLeg(CellPos from, WorldPoint goal, bool lastLeg)
    {
        var options = new PathOptions
        {
            Mode = PathMode.Auto,
            Portals = this._options.Portals,
            TargetPortal = lastLeg && this._options.IntoPortal ? goal : null,
            WallClearance = this._options.WallClearance,
            Avoid = this.AllCircles(),
            AvoidBuildingFloors = this._options.AvoidBuildings,
        };
        var to = this.GoalCell(from, goal, lastLeg);
        PathResult Plan(double portalRadius) => NavRouter.FindPath(this._data, this._planner, from, to, options,
            this.IndoorOptionsFor(from, to, goal, lastLeg, portalRadius));

        var plan = Plan(this._options.IndoorPortalRadius);
        if (plan.Status == PathStatus.Ok || !from.IsIndoor && !to.IsIndoor || this._worldPortals.Count == 0
            || this._options.IndoorPortalRadiusTight >= this._options.IndoorPortalRadius)
            return plan;
        var tight = Plan(this._options.IndoorPortalRadiusTight);
        return tight.Status == PathStatus.Ok ? tight : plan;
    }

    /// <summary>
    /// The goal as a cell position (Plan-IndoorPathing 5.7): --goal-cell for the last point; else, from indoors, the
    /// cell of the start's landblock under the goal (a dungeon's cells have their own coordinates: the Halls goal is
    /// in 0x012F, not the 0x012E its world position falls in); else a dungeon goal, or a building cell under a goal in
    /// its own landblock; else the outdoor cell.
    /// </summary>
    private CellPos GoalCell(CellPos from, WorldPoint goal, bool lastLeg)
    {
        if (lastLeg && this._options.GoalCell is { } gc)
        {
            var lb = gc >> 16;
            return new CellPos(gc, goal.X - (lb >> 8) * WorldPoint.LandblockMeters, goal.Y - (lb & 0xFF) * WorldPoint.LandblockMeters,
                goal.HasZ ? goal.Z : double.NaN);
        }

        var planner = IndoorPlanners.Current;
        if (planner == null)
            return goal.ToOutdoorCell();
        if (from.IsIndoor)
        {
            var hit = planner.Locate(goal, from.Landblock, out _);
            if (hit is { IsIndoor: true } cell && cell.Landblock == from.Landblock)
                return cell;
            return goal.ToOutdoorCell();
        }

        if (this._data.Classify(0, goal) == LocationKind.Dungeon)
            return planner.Locate(goal, null, out _) ?? goal.ToOutdoorCell();
        var building = planner.Locate(goal, goal.Landblock, out _);
        return building is { IsIndoor: true } b && b.Landblock == goal.Landblock && !planner.IsDungeonCell(b.Landcell)
            ? b
            : goal.ToOutdoorCell();
    }

    /// <summary>The walk's blocked spots, the NPCs (and monsters, when asked) around and the live portals (not the one
    /// we're walking into) as indoor keep-outs, in the landblock of the indoor end; none with the start or the goal
    /// inside (a body's width counted), which would leave no way in or out.  In the Halls an NPC stands in the
    /// corridor 3.5 m before the Daily Portals: without it the walk ran into him (2026-12-04).</summary>
    private IndoorOptions IndoorOptionsFor(CellPos from, CellPos to, WorldPoint goal, bool lastLeg, double portalRadius)
    {
        var inEnd = from.IsIndoor ? from : to;
        if (!inEnd.IsIndoor)
            return null;
        var lb = inEnd.Landblock;
        double bx = (lb >> 8) * WorldPoint.LandblockMeters, by = (lb & 0xFF) * WorldPoint.LandblockMeters;
        var start = from.ToWorld();
        var end = to.ToWorld();
        var keep = new List<KeepOut>();

        void Add(double x, double y, double z, double r, string why)
        {
            var c = new WorldPoint(x, y);
            if (c.FlatDistanceTo(start) < r + EndMargin || c.FlatDistanceTo(end) < r + EndMargin)
                return;
            keep.Add(new KeepOut(new CellPos(inEnd.Landcell, x - bx, y - by, z), r, why, null));
        }

        var now = this._clock.Now;
        foreach (var b in this._blocked.Where(b => b.Expires > now))
            Add(b.Circle.X, b.Circle.Y, b.Z, b.Circle.Radius, b.Circle.Label);
        // At the object's own height (the planner ignores a keep-out 2.5 m above or below the walk); without one, at
        // the character's: the Halls drop is 6 m above the corridor with the NPC in it.
        foreach (var c in this._worldSoft.Concat(this._npcSoft))
            Add(c.X, c.Y, this._softZ.TryGetValue(c, out var cz) ? cz : this._pose?.Z ?? from.Z, Math.Min(c.Radius, this._options.IndoorCreatureRadius), c.Label);
        foreach (var a in this._data.StaticAvoids.Where(a => a.Indoor && a.Cell.Value.Landblock == lb))
            Add(a.Center.X, a.Center.Y, a.Cell.Value.Z, a.Radius, a.Id);
        uint? goalPortal = null;
        var target = lastLeg && this._options.IntoPortal ? WorldObstacles.PortalAt(this._worldPortals, goal, PortalMeters) : null;
        foreach (var p in this._worldPortals)
        {
            if (lastLeg && this._options.IntoPortal && p.At.FlatDistanceTo(goal) <= PortalMeters)
            {
                // The portal we walk into is no keep-out; but with an indoor goal and its id the planner is told which it is,
                // and marks the last corner Portal (Plan-IndoorPathing 5.7).
                if (ReferenceEquals(p, target) && to.IsIndoor && p.Id != 0)
                {
                    goalPortal = p.Id;
                    keep.Add(new KeepOut(new CellPos(inEnd.Landcell, p.At.X - bx, p.At.Y - by, p.At.HasZ ? p.At.Z : to.Z),
                        portalRadius, p.Name, p.Id));
                }

                continue;
            }

            Add(p.At.X, p.At.Y, p.At.HasZ ? p.At.Z : from.Z, portalRadius, p.Name);
        }

        return new IndoorOptions { KeepOuts = keep, RememberedDoors = this._rememberedDoors, GoalPortalToEnter = goalPortal };
    }

    // ---- Doors on the way (Plan-IndoorPathing 5.6, 5.7) ----

    /// <summary>A door this walk used: by id, doorway or place, so a path that passes it again soon doesn't close it.</summary>
    private sealed record DoorUse(uint Id, ulong? Key, WorldPoint At, long T);

    private const int DoorResetMs = 25000;
    private const double DoorSameMeters = 3.5;
    private const double DoorScanMeters = 40;
    private const double DoorwayMeters = 2.0;
    private const double DoorCornerMeters = 5;

    private readonly List<DoorUse> _doorUses = new();
    private Dictionary<ulong, string> _rememberedDoors = new();

    /// <summary>
    /// At the start of a walk with an indoor end (and the learned layer on): the doors around, within 40 m, are matched to
    /// their doorways and written as <c>seen</c>, unless the log already has their id; the doors remembered from earlier
    /// walks go to the planner as door corners.  With no learned log nothing is read or written.
    /// </summary>
    private void ScanDoors(IReadOnlyList<WorldPoint> points)
    {
        this._rememberedDoors = new Dictionary<ulong, string>();
        var planner = IndoorPlanners.Current;
        if (this._learned == null || planner == null)
            return;
        var from = new CellPos(this._pose.Landcell, this._pose.X, this._pose.Y, this._pose.Z);
        var to = points.Count > 0 ? this.GoalCell(from, this.GoalFor(points, points.Count - 1), true) : from;
        var inEnd = from.IsIndoor ? from : to;
        if (!inEnd.IsIndoor)
            return;

        var remembered = new List<RememberedDoor>();
        try
        {
            var warnings = new List<string>();
            remembered.AddRange(this._learned.LoadDoors(warnings));
            foreach (var w in warnings)
                if (!this._warnings.Contains(w))
                    this._warnings.Add(w);
        }
        catch (Exception e)
        {
            this._warnings.Add("learned doors not read: " + e.Message);
        }

        var known = new HashSet<uint>(remembered.Select(d => d.Id));
        var seen = this._world?.Query(new[] { "Door" }, DoorScanMeters) ?? (IReadOnlyList<WorldObject>)Array.Empty<WorldObject>();
        foreach (var d in seen)
        {
            if (d.Id == 0 || known.Contains(d.Id) || planner.DoorwayNear(inEnd.Landblock, d.At, DoorwayMeters) is not { } doorway)
                continue;
            known.Add(d.Id);
            remembered.Add(new RememberedDoor(d.Id, d.Name, doorway.Key, doorway.CellA, doorway.CellB));
            var at = planner.Locate(d.At, inEnd.Landblock, out _) ?? this.CellAt(d.At);
            this.Learn(l => l.Door(new LearnedDoor(at, d.Name, "seen", d.Id, (doorway.CellA, doorway.CellB))));
        }

        this._rememberedDoors = LearnedLayer.DoorwayNames(remembered);
    }

    /// <summary>The doorway a door object stands in, or null (no planner, no id, none within 2 m).</summary>
    private DoorwayRef? DoorwayOf(WorldObject door)
    {
        if (door == null || door.Id == 0 || IndoorPlanners.Current is not { } planner)
            return null;
        return planner.DoorwayNear((ushort)(this._pose.Landcell >> 16), door.At, DoorwayMeters);
    }

    /// <summary>A door used by this walk: remembered for 25 s (it resets at about 30 s; using an open door closes it), and its
    /// doorway becomes a door corner of the next plan.</summary>
    private void NoteDoorUse(WorldObject door, DoorwayRef? doorway, WorldPoint at)
    {
        this._doorUses.Add(new DoorUse(door?.Id ?? 0, doorway?.Key, at, this._clock.Now));
        if (doorway is { } d && !this._rememberedDoors.ContainsKey(d.Key))
            this._rememberedDoors[d.Key] = door?.Name ?? "Door";
    }

    private static LearnedDoor DoorRecord(CellPos at, WorldObject door, string outcome, DoorwayRef? doorway) =>
        new(at, door.Name, outcome, door.Id != 0 ? door.Id : null, doorway is { } d ? (d.CellA, d.CellB) : null);

    /// <summary>The first Door or Portal corner among those <c>Passed</c> or <c>Advance</c> moved over (from
    /// <paramref name="from"/> up to <paramref name="idx"/>): they are stops, not corners to skip.</summary>
    private static int HoldSpecialCorner(IReadOnlyList<PathCorner> corners, int from, int idx, int lastIdx)
    {
        for (var i = Math.Max(from, 1); i < idx && i < lastIdx; i++)
        {
            if (corners[i].Kind is CornerKind.Door or CornerKind.Portal)
                return i;
        }

        return idx;
    }

    /// <summary>
    /// Stopped at a Door corner: <c>/ub usel &lt;name&gt;</c> and wait, unless <c>--doors off</c> or this walk used that door
    /// within the last 25 s.  Not a stuck try; a door that stays shut is the stuck ladder's.  Null to go on, else how the walk
    /// ends (a pose read failed).  A teleport is left in <c>_teleported</c>.
    /// </summary>
    private FollowEnd? UseDoorCorner(MeshLegReport leg, PathCorner corner)
    {
        var o = this._options;
        if (!o.Doors || this._commands == null)
            return null;
        var name = string.IsNullOrEmpty(corner.Note) ? "Door" : corner.Note;
        var now = this._clock.Now;
        this._doorUses.RemoveAll(u => now - u.T > DoorResetMs);
        var door = this._world?.Query(new[] { "Door" }, DoorCornerMeters)
            .Where(w => string.Equals(w.Name, name, StringComparison.OrdinalIgnoreCase))
            .OrderBy(w => w.At.FlatDistanceTo(corner.At)).FirstOrDefault();
        var doorway = this.DoorwayOf(door);
        var at = door?.At ?? corner.At;
        if (this._doorUses.Any(u => (door != null && door.Id != 0 && u.Id == door.Id) || (doorway != null && u.Key == doorway.Value.Key)
                || u.At.FlatDistanceTo(at) <= DoorSameMeters))
            return null;

        this._commands.Exec($"/ub usel {name}");
        leg.DoorsUsed++;
        this.NoteDoorUse(door, doorway, at);
        if (door != null)
            this.Learn(l => l.Door(DoorRecord(this.CellAt(door.At), door, "used", doorway)));
        this._clock.Sleep(o.DoorWaitMs);
        return this.Read() ? null : FollowEnd.Bridge;
    }

    /// <summary>The outcome name for a plan that can't be walked as it is, or null when it can.</summary>
    private string PlanFailure(PathResult plan, MeshLegReport leg)
    {
        if (plan.DetourGuardTripped && !this._options.AllowDetour && plan.HasPath)
        {
            leg.Hint = $"the mesh path is {plan.Length2D:F0} m for a {plan.StraightDistance:F0} m hop: the detour guard tripped; --allow-detour walks it";
            return "detour";
        }

        return plan.Status switch
        {
            PathStatus.Ok or PathStatus.Partial => plan.HasPath ? "planned" : "noMesh",
            PathStatus.NoLand => "noLand",
            PathStatus.Indoor => "indoor",
            _ => "noMesh",
        };
    }

    /// <summary>--portals strict found no way round a portal: refuse rather than walk a straight line through it.</summary>
    private bool StrictRefusal(PathResult plan) =>
        this._options.Portals == PortalPolicy.Strict && plan.Status == PathStatus.NoPath
        && (plan.Note ?? "").IndexOf("portal", StringComparison.OrdinalIgnoreCase) >= 0;

    private static string OutcomeOf(FollowEnd end) => end switch
    {
        FollowEnd.Stuck => "stuck",
        FollowEnd.Timeout => "timeout",
        FollowEnd.Portaled => "portaled",
        FollowEnd.Teleported => "teleported",
        FollowEnd.PortalNoTeleport => "portalNoTeleport",
        FollowEnd.Cancelled => "cancelled",
        _ => "bridge",
    };

    private MeshLegReport WalkLeg(WorldPoint goal, bool lastLeg)
    {
        var leg = new MeshLegReport { To = goal };
        var st = new LegState();
        var began = this._clock.Now;
        var state = WalkState.Plan;
        var partialRounds = 0;
        var straightRounds = 0;
        var meshReachedRounds = 0;
        var offPathReplans = 0;
        var zReplanned = false;
        var fallbackReason = (string)null;
        double straightLimit = 0;
        var bestPartial = double.MaxValue;
        string outcome = null;
        IReadOnlyList<PathCorner> corners = Array.Empty<PathCorner>();
        var noProgressReplans = 0;
        var watchForMesh = false;
        var resume = 1;

        while (state != WalkState.Done)
        {
            if (this._cancelled())
            {
                outcome = "cancelled";
                break;
            }

            switch (state)
            {
                case WalkState.Plan:
                {
                    this.RefreshWorld(AtPose(this._pose));
                    resume = 1;
                    var from = new CellPos(this._pose.Landcell, this._pose.X, this._pose.Y, this._pose.Z);
                    var plan = this.PlanLeg(from, goal, lastLeg);
                    if (leg.Plan != null)
                        leg.Replans++;
                    leg.Plan = plan;
                    leg.PortalFellBack |= plan.FellBack;
                    fallbackReason = null;
                    straightLimit = 0;
                    watchForMesh = false;

                    var failure = this.PlanFailure(plan, leg);
                    if (failure == "detour")
                    {
                        outcome = failure;
                        state = WalkState.Done;
                    }
                    else if (failure == "planned")
                    {
                        corners = plan.Corners;
                        state = WalkState.Follow;  // a path the guard flagged gets here only with --allow-detour
                    }
                    else if (failure == "noLand")
                    {
                        // Never walk toward another landmass: it would be water.
                        outcome = "noLand";
                        leg.Hint = "the goal is on another landmass; the trip planner (Plan-TripPlanner) is not built yet";
                        state = WalkState.Done;
                    }
                    else if (this.StrictRefusal(plan))
                    {
                        // A straight walk would cross the portal the policy says not to.
                        outcome = "noMesh";
                        leg.Hint = JoinHint(leg.Hint, plan.Note);
                        state = WalkState.Done;
                    }
                    else
                    {
                        var indoor = failure == "indoor";
                        if (!indoor && this._data.SameLand(AtPose(this._pose), goal) == false)
                        {
                            outcome = "noLand";
                            leg.Hint = "the goal is on another landmass; the trip planner (Plan-TripPlanner) is not built yet";
                            state = WalkState.Done;
                        }
                        else if (!this._options.FallbackStraight)
                        {
                            outcome = failure;
                            leg.Hint = plan.Note;
                            state = WalkState.Done;
                        }
                        else
                        {
                            fallbackReason = indoor ? "indoor" : "nomesh";
                            leg.Fallback ??= fallbackReason;
                            watchForMesh = plan.Status == PathStatus.NoMeshAtStart;
                            var buildingStart = !indoor && plan.Status == PathStatus.NoMeshAtStart
                                && this._data.Classify(this._pose.Landcell, AtPose(this._pose)) == LocationKind.BuildingInterior;
                            straightLimit = buildingStart && straightRounds < 2 ? 15 : 0;
                            straightRounds++;
                            state = WalkState.Fallback;
                        }
                    }

                    break;
                }

                case WalkState.Fallback:
                case WalkState.Follow:
                {
                    var straight = state == WalkState.Fallback;
                    if (straight)
                    {
                        corners = new[]
                        {
                            new PathCorner(AtPose(this._pose), LegKind.Start, CornerKind.Start),
                            new PathCorner(goal.HasZ ? goal : goal with { Z = this._pose.Z }, LegKind.Gap, CornerKind.Goal),
                        };
                        resume = 1;
                    }

                    leg.Corners = corners;

                    var end = this.Follow(leg, st, corners, goal, lastLeg, straight, watchForMesh, straightLimit, resume,
                        ref noProgressReplans, out var distanceToGoal);
                    leg.Distance = distanceToGoal;
                    switch (end)
                    {
                        case FollowEnd.Arrived:
                            // A partial path that ends short of the goal: plan again, then push straight, then give up.
                            if (!straight && leg.Plan.Status == PathStatus.Partial && distanceToGoal > this._options.Radius)
                            {
                                partialRounds++;
                                if (distanceToGoal > bestPartial - this._options.ProgressMeters || partialRounds > 3)
                                {
                                    outcome = "stuck";
                                    leg.Hint = "the mesh path stops short of the goal and there is no progress";
                                    state = WalkState.Done;
                                    break;
                                }

                                bestPartial = distanceToGoal;
                                if (partialRounds == 2)
                                {
                                    fallbackReason = null;
                                    straightLimit = 30;
                                    state = WalkState.Fallback;
                                    break;
                                }

                                state = WalkState.Plan;
                                break;
                            }

                            outcome = lastLeg ? "arrived" : "passed";
                            state = WalkState.Done;
                            break;
                        case FollowEnd.Replan:
                            if (++offPathReplans > this._options.MaxReplans)
                            {
                                outcome = "stuck";
                                leg.Hint = "kept leaving the path";
                                state = WalkState.Done;
                            }
                            else
                            {
                                state = WalkState.Plan;
                            }

                            break;
                        case FollowEnd.WorldReplan:
                            state = WalkState.Plan;
                            break;
                        case FollowEnd.Stuck:
                        {
                            var action = this.HandleStuck(leg, st, goal, lastLeg);
                            if (action.Action == StuckAction.GiveUp)
                            {
                                outcome = "stuck";
                                state = WalkState.Done;
                            }
                            else if (action.Action == StuckAction.End)
                            {
                                outcome = OutcomeOf(action.End);
                                state = WalkState.Done;
                            }
                            else if (action.Action == StuckAction.Resume || st.StuckOnGap)
                            {
                                // A door, or a leg with no mesh to plan on: straight again toward the same corner.
                                resume = st.LastIdx;
                                state = straight ? WalkState.Fallback : WalkState.Follow;
                            }
                            else
                            {
                                state = WalkState.Plan;
                            }

                            break;
                        }

                        case FollowEnd.WrongFloor:
                            if (!zReplanned)
                            {
                                zReplanned = true;
                                state = WalkState.Plan;
                            }
                            else
                            {
                                outcome = "wrongFloor";
                                leg.Hint = "arrived under or over the goal floor";
                                state = WalkState.Done;
                            }

                            break;
                        case FollowEnd.MeshReached:
                        case FollowEnd.StraightLimit:
                            if (end == FollowEnd.MeshReached && ++meshReachedRounds > 3)
                            {
                                outcome = "stuck";
                                state = WalkState.Done;
                            }
                            else
                            {
                                state = WalkState.Plan;
                            }

                            break;
                        default:
                            outcome = OutcomeOf(end);
                            state = WalkState.Done;
                            break;
                    }

                    break;
                }
            }
        }

        leg.Tries = st.Tries;
        if (outcome == "teleported" && leg.PortalEntry == null)
            leg.PortalEntry = "walk";  // it went off on the way in, before the walker had to do anything
        leg.Outcome = outcome ?? "cancelled";
        leg.Distance = AtPose(this._pose).FlatDistanceTo(goal);
        leg.ElapsedMs = this._clock.Now - began;
        return leg;
    }

    /// <summary>
    /// The poll loop of Follow and Fallback: reads the pose, checks for a teleport, advances the corner index, steers,
    /// and watches progress and stuck.  Returns how the follow ended.
    /// </summary>
    private FollowEnd Follow(MeshLegReport leg, LegState st, IReadOnlyList<PathCorner> corners, WorldPoint goal, bool lastLeg, bool straight,
        bool watchForMesh, double straightLimit, int startIdx, ref int noProgressReplans, out double distanceToGoal)
    {
        var o = this._options;
        var lastIdx = corners.Count - 1;
        var idx = Math.Clamp(startIdx, 1, lastIdx);
        var started = AtPose(this._pose);
        var legStart = this._clock.Now;
        var length = PathTools.Remaining(corners, idx, started);
        var timeoutMs = o.LegTimeoutMs > 0 ? o.LegTimeoutMs : (long)Math.Max(60000, 3 * length / 10 * 1000);
        var deadline = legStart + timeoutMs;
        var stuck = straight ? new StuckWatch(o.FallbackStuckMeters, o.FallbackStuckMs) : new StuckWatch(o.MeshStuckMeters, o.MeshStuckMs);
        var gapEnds = new HashSet<WorldPoint>(corners.Where(c => c.LegIn != LegKind.Mesh && c.LegIn != LegKind.Start).Select(c => c.At));
        var best = length;
        var bestAt = legStart;
        var offSince = -1L;
        var stopIdx = -1;
        Cli.Pose tappedAt = null;
        var taps = 0;
        var nearStopSince = 0L;
        var lastMeshCheck = legStart;
        var lastWorldAt = legStart;
        var lastRadius = lastLeg && o.IntoPortal ? this.ApproachRadius(goal) : o.Radius;
        distanceToGoal = started.FlatDistanceTo(goal);

        // Indoors the mesh is a one-polygon stub that would call any line clear: no look-ahead there; the indoor
        // planner's corners are already string-pulled.
        var indoorCorners = new HashSet<WorldPoint>(corners.Where(c => IsIndoorCell(c.Landcell)).Select(c => c.At));
        Func<WorldPoint, WorldPoint, bool> clear = straight
            ? null
            : (a, b) => !gapEnds.Contains(b) && !indoorCorners.Contains(b) && !this.Indoors
                        && this._planner.WalkableStraight(a, b, this.HardCircles());

        while (true)
        {
            if (this._cancelled())
                return FollowEnd.Cancelled;

            var at = AtPose(this._pose);
            distanceToGoal = at.FlatDistanceTo(goal);
            var indoors = this.Indoors;
            var heldFrom = idx;
            while (indoors && idx > 0 && idx < lastIdx && Passed(corners[idx - 1].At, corners[idx].At, at))
                idx++;
            idx = PathTools.Advance(corners, idx, at, indoors ? o.IndoorCornerReach : o.CornerReach, 0, o.Lookahead, clear);
            idx = Math.Min(idx, lastIdx);
            idx = HoldSpecialCorner(corners, heldFrom, idx, lastIdx);
            st.LastIdx = idx;
            var isLastCorner = idx == lastIdx;

            // A Door or Portal corner (not the last) is a place to stop and use something, not one to run through.
            var special = !straight && !isLastCorner && corners[idx].Kind is CornerKind.Door or CornerKind.Portal;
            var target = corners[idx].At;
            var radius = isLastCorner ? lastRadius : special ? (corners[idx].Kind == CornerKind.Portal ? 2.0 : o.IndoorCornerReach)
                : indoors ? o.IndoorCornerReach : o.CornerReach;

            var stop = !straight && !isLastCorner && !special && indoors && this.IsIndoorStop(corners, idx);

            if (stop || special && corners[idx].Kind == CornerKind.Door)
            {
                if (stopIdx != idx && at.FlatDistanceTo(target) <= 3)
                {
                    stopIdx = idx;
                    nearStopSince = this._clock.Now;
                }

                radius = special && stopIdx == idx && this._clock.Now - nearStopSince >= o.IndoorStopPatienceMs ? o.IndoorStopReachLate : o.IndoorStopReach;
            }

            double? maxRunOff = null;
            if (!isLastCorner && !special && this.IsSharp(corners, idx, at))
                maxRunOff = o.SharpRunOffDegrees;

            var step = this._steerer.Step(this._pose, target, (isLastCorner && lastLeg) || special || stop, radius, deadline, maxRunOff,
                isLastCorner || special || stop);
            switch (step.Kind)
            {
                case SteerKind.Refused:
                    this._refusal = step.Refusal;
                    return FollowEnd.Refused;
                case SteerKind.Timeout:
                    return FollowEnd.Timeout;
                case SteerKind.Settle:
                    this._clock.Sleep(o.SettleMs);
                    if (!this.Read())
                        return FollowEnd.Bridge;
                    if (this._teleported)
                        return this.TeleportEnd(lastLeg);
                    continue;
                case SteerKind.Arrived:
                    if (!isLastCorner)
                    {
                        if (special && corners[idx].Kind == CornerKind.Portal)
                            return this.EnterPortal(leg, corners[idx].At, false);
                        if (special)
                        {
                            var doorEnd = this.UseDoorCorner(leg, corners[idx]);
                            if (doorEnd != null)
                                return doorEnd.Value;
                            if (this._teleported)
                                return this.TeleportEnd(lastLeg);
                        }

                        idx++;
                        continue;
                    }

                    distanceToGoal = at.FlatDistanceTo(goal);
                    // A straight walk has no floor of its own to compare with: the one asked for.
                    if (lastLeg && !double.IsNaN(o.GoalZ) && Math.Abs(this._pose.Z - (straight ? o.GoalZ : corners[lastIdx].At.Z)) > o.ZTolerance)
                        return FollowEnd.WrongFloor;
                    if (lastLeg && o.IntoPortal)
                        return this.EnterPortal(leg, goal, false);
                    return FollowEnd.Arrived;
            }

            // Progress: 3 m better along the path resets the clock.  Pushed far off the path, or 20 s without
            // progress, plans again (the second no-progress time fails).
            if (!straight)
            {
                var remaining = PathTools.Remaining(corners, idx, at);
                if (remaining <= best - o.ProgressMeters)
                {
                    best = remaining;
                    bestAt = step.At;
                }
                else if (step.At - bestAt > o.NoProgressMs)
                {
                    if (noProgressReplans++ > 0)
                        return FollowEnd.Timeout;
                    return FollowEnd.Replan;
                }

                if (PathTools.Project(corners, at).CrossTrack > o.CrossTrackMeters)
                {
                    if (offSince < 0)
                        offSince = step.At;
                    else if (step.At - offSince >= o.CrossTrackMs)
                        return FollowEnd.Replan;
                }
                else
                {
                    offSince = -1;
                }
            }

            // The world again every few seconds: a new hard circle (a portal) near what's left of the path plans again.
            if (this._obstacles != null && step.At - lastWorldAt >= o.WorldRefreshMs)
            {
                lastWorldAt = step.At;
                var added = this.RefreshWorld(at);
                if (!straight && st.WorldReplans < MaxWorldReplans && added.Any(c => NearPath(c, corners, idx, WorldReplanMeters)))
                {
                    st.WorldReplans++;
                    return FollowEnd.WorldReplan;
                }
            }

            if (step.ForwardStarted)
            {
                if (tappedAt == null || tappedAt.DistanceTo(this._pose) >= 0.3)
                {
                    tappedAt = this._pose;
                    taps = 0;
                }

                if (++taps > o.StuckTaps)
                {
                    st.StuckWhy = $"set off {o.StuckTaps} times without moving, {step.Distance:0.0} m short of a corner";
                    st.StuckOnGap = straight || corners[idx].LegIn is LegKind.Gap or LegKind.ManualLink;
                    return FollowEnd.Stuck;
                }
            }

            if (stuck.Update(this._pose, step.At, step.WantRun, step.ForwardStarted))
            {
                st.StuckWhy = $"moved {stuck.Moved(this._pose):0.0} m in {stuck.WindowMs / 1000.0:0.0#} s";
                st.StuckOnGap = straight || corners[idx].LegIn is LegKind.Gap or LegKind.ManualLink;
                return FollowEnd.Stuck;
            }

            // A straight walk that has come back to the mesh (or has gone as far as it may) plans again.
            if (straight)
            {
                if (straightLimit > 0 && at.FlatDistanceTo(started) >= straightLimit)
                    return FollowEnd.StraightLimit;
                if (watchForMesh && step.At - lastMeshCheck >= 500)
                {
                    lastMeshCheck = step.At;
                    if (at.FlatDistanceTo(started) >= 3 && this._planner.TrySnap(at, 2.5, out _))
                        return FollowEnd.MeshReached;
                }
            }

            this._clock.Sleep(o.PollMs);
            var before = this._pose;
            var beforeAt = this._poseAt;
            if (!this.Read())
                return FollowEnd.Bridge;
            if (this._teleported)
                return this.TeleportEnd(lastLeg);
            this._steerer.Observe(before, beforeAt, this._pose, this._poseAt);
        }
    }

    /// <summary>The circle's center is within <paramref name="meters"/> of the path from corner <paramref name="idx"/> on.</summary>
    private static bool NearPath(AvoidCircle c, IReadOnlyList<PathCorner> corners, int idx, double meters)
    {
        for (var i = Math.Max(1, idx); i < corners.Count; i++)
        {
            var a = corners[i - 1].At;
            var b = corners[i].At;
            var dx = b.X - a.X;
            var dy = b.Y - a.Y;
            var len2 = dx * dx + dy * dy;
            var t = len2 < 1e-9 ? 0 : Math.Clamp(((c.X - a.X) * dx + (c.Y - a.Y) * dy) / len2, 0, 1);
            if (Math.Sqrt(Math.Pow(c.X - (a.X + t * dx), 2) + Math.Pow(c.Y - (a.Y + t * dy), 2)) <= meters)
                return true;
        }

        return false;
    }

    private FollowEnd TeleportEnd(bool lastLeg) => lastLeg && this._options.IntoPortal ? FollowEnd.Teleported : FollowEnd.Portaled;

    // ---- When stuck (6.3) ----

    private static double Bearing(WorldPoint from, WorldPoint to, double heading) =>
        Cli.SignedAngle(Math.Atan2(to.X - from.X, to.Y - from.Y) * 180 / Math.PI - heading);

    private static string KindName(AvoidKind kind) => kind switch
    {
        AvoidKind.Monster => "monster",
        AvoidKind.Npc => "npc",
        AvoidKind.Door => "door",
        _ => "blocked",
    };

    private (WorldPoint Spot, double Radius) Mark(MeshLegReport leg, AvoidKind kind, string why, long expires, string label)
    {
        var o = this._options;
        // Indoors: a small mark just ahead (corridors are a few meters wide), Plan-IndoorPathing 5.7.
        var indoors = this.Indoors;
        var radius = indoors ? o.IndoorBlockedRadius : o.BlockedRadius;
        var spot = AtPose(this._pose).Offset(this._steerer.LastDriveHeading, indoors ? radius + 0.2 : o.BlockedAheadMeters);
        this._blocked.Add(new Blocked(new AvoidCircle(spot.X, spot.Y, radius, kind == AvoidKind.Door ? AvoidKind.Blocked : kind, label, true), expires,
            this._pose.Z));
        while (this._blocked.Count > o.MaxBlocked)
            this._blocked.RemoveAt(0);
        leg.Blocked.Add(new StuckSpot(spot, radius, KindName(kind), why));
        return (spot, radius);
    }

    /// <summary>A world point as a cell position: in the character's indoor cell when indoors, else the outdoor cell.</summary>
    private CellPos CellAt(WorldPoint p)
    {
        if (!this.Indoors)
            return (p with { Z = this._pose.Z }).ToOutdoorCell();
        var lb = this._pose.Landcell >> 16;
        return new CellPos(this._pose.Landcell, p.X - (lb >> 8) * WorldPoint.LandblockMeters, p.Y - (lb & 0xFF) * WorldPoint.LandblockMeters, this._pose.Z);
    }

    /// <summary>Hands a record to the learned log; a failure there is a warning, never the walk's end.</summary>
    private void Learn(Action<ILearnedLog> write)
    {
        if (this._learned == null)
            return;
        try
        {
            write(this._learned);
        }
        catch (Exception e)
        {
            var text = "learned log not written: " + e.Message;
            if (!this._warnings.Contains(text))
                this._warnings.Add(text);
        }
    }

    /// <summary>
    /// A stuck event: give up when the tries are used; else open a door, or mark a blocked spot (by what's in the way),
    /// step aside and plan again.
    /// </summary>
    private StuckResult HandleStuck(MeshLegReport leg, LegState st, WorldPoint goal, bool lastLeg)
    {
        var o = this._options;
        var at = AtPose(this._pose);
        var heading = this._steerer.LastDriveHeading;
        var distance = at.FlatDistanceTo(goal);
        if (!double.IsNaN(st.Anchor) && st.Anchor - distance >= o.ProgressMeters)
            st.Tries = 0;

        // Stuck at the portal we're walking into: use it (auto, landscape).
        if (lastLeg && o.IntoPortal && o.PortalUse == PortalUse.Auto && distance <= PortalStuckMeters && this.LandscapeGoal(goal))
            return new StuckResult(StuckAction.End, this.EnterPortal(leg, goal, true));

        if (st.Tries >= o.Replans)
        {
            var nav = at.ToNav();
            var last = leg.Blocked.TakeLast(3).Select(b => { var n = b.At.ToNav(); return $"{b.Kind} at ew {n.Ew:0.00} ns {n.Ns:0.00}"; });
            var text = $"stuck at ew {nav.Ew:0.00} ns {nav.Ns:0.00}, heading {heading:0}: {st.StuckWhy}; {st.Tries} tries used (--replans {o.Replans})"
                + (leg.Blocked.Count > 0 ? "; last blocked: " + string.Join(", ", last) : "");
            leg.Hint = JoinHint(leg.Hint, text);
            return new StuckResult(StuckAction.GiveUp);
        }

        var objects = this._world?.Query(new[] { "Door", "Npc", "Monster", "Portal" }, ClassifyMeters) ?? (IReadOnlyList<WorldObject>)Array.Empty<WorldObject>();
        WorldObject Nearest(string cls, double meters, double bearing) => objects
            .Where(w => string.Equals(w.Class, cls, StringComparison.OrdinalIgnoreCase)
                && w.At.FlatDistanceTo(at) <= meters && Math.Abs(Bearing(at, w.At, heading)) < bearing)
            .OrderBy(w => w.At.FlatDistanceTo(at)).FirstOrDefault();

        var why = st.StuckWhy;
        var kind = AvoidKind.Blocked;
        var expires = long.MaxValue;
        var label = "stuck";
        var door = o.Doors ? Nearest("Door", DoorMeters, DoorBearing) : null;
        if (door != null && st.DoorTries < o.MaxDoorTries && this._commands != null)
        {
            // Not a try and not marked: open it, wait, and drive on.
            st.DoorTries++;
            leg.DoorsUsed++;
            this._commands.Exec("/ub usel Door");
            var doorway = this.DoorwayOf(door);
            this.NoteDoorUse(door, doorway, door.At);
            this.Learn(l => l.Door(DoorRecord(this.CellAt(door.At), door, "used", doorway)));
            this._clock.Sleep(o.DoorWaitMs);
            if (!this.Read())
                return new StuckResult(StuckAction.End, FollowEnd.Bridge);
            if (this._teleported)
                return new StuckResult(StuckAction.End, this.TeleportEnd(lastLeg));
            return new StuckResult(StuckAction.Resume);
        }

        if (door != null)
        {
            why = "door didn't open";
            label = door.Name;
        }
        else if (Nearest("Monster", BlockerMeters, BlockerBearing) is { } monster)
        {
            kind = AvoidKind.Monster;
            label = monster.Name;
            expires = this._clock.Now + o.MonsterBlockMs;
            this._monsterBlocks.Add(this._clock.Now);
            this._monsterBlocks.RemoveAll(t => this._clock.Now - t > MonsterBlockWindowMs);
            if (this._monsterBlocks.Count >= 2)
                leg.Hint = JoinHint(leg.Hint, "monsters body-blocking; turn combat on");
        }
        else if (Nearest("Npc", BlockerMeters, BlockerBearing) is { } npc)
        {
            kind = AvoidKind.Npc;
            label = npc.Name;
            if (!this._npcSoft.Any(c => Math.Abs(c.X - npc.At.X) < 0.5 && Math.Abs(c.Y - npc.At.Y) < 0.5))
            {
                var circle = new AvoidCircle(npc.At.X, npc.At.Y, WorldObstacles.NpcRadius, AvoidKind.Npc, npc.Name, false);
                this._npcSoft.Add(circle);
                if (npc.At.HasZ)
                    this._softZ[circle] = npc.At.Z;
            }
        }

        var (spot, radius) = this.Mark(leg, kind, why, expires, label);
        if (kind != AvoidKind.Monster)
        {
            // Monsters move: their spots are never written (Plan-MeshWalking 6.3).
            var near = objects.Where(w => !string.Equals(w.Class, "Player", StringComparison.OrdinalIgnoreCase)
                    && (w.At.FlatDistanceTo(spot) <= NearMeters || w.At.FlatDistanceTo(at) <= NearMeters))
                .OrderBy(w => w.At.FlatDistanceTo(spot)).Select(w => w.Name).Where(n => !string.IsNullOrEmpty(n)).Distinct().ToList();
            var learnedKind = door != null ? "door" : KindName(kind);
            this.Learn(l => l.Blocked(new LearnedSpot(this.CellAt(spot), radius, heading, near, learnedKind)));
            if (door != null)
                this.Learn(l => l.Door(DoorRecord(this.CellAt(door.At), door, "notOpened", this.DoorwayOf(door))));
        }

        st.Tries++;
        st.Anchor = distance;

        // Step aside: a heading the mesh says is open, sides alternating, for at most 1.6 s.
        var hard = this.HardCircles();
        var side = this._side;
        this._side = -this._side;
        // Off the mesh (a straight or gap leg) no heading is known to be open: take the first side.
        var aside = PathTools.UnstickHeading(heading, side, st.StuckOnGap || this.Indoors ? null : h => this._planner.WalkableStraight(at, at.Offset(h, 6), hard));
        var drive = this.Drive(at.Offset(aside, 4), 1.0, o.UnstickMs, false);
        this._steerer.ReleaseAll();
        var driveEnd = this.FromDrive(drive, lastLeg);
        if (driveEnd != null)
            return new StuckResult(StuckAction.End, driveEnd.Value);
        return new StuckResult(StuckAction.Replan);
    }

    // ---- Driving to a point outside the corner loop (unstick, portal nudge) ----

    /// <summary>Steers to <paramref name="target"/> for at most <paramref name="maxMs"/>; <paramref name="stop"/> settles within the radius.</summary>
    private DriveEnd Drive(WorldPoint target, double radius, int maxMs, bool stop)
    {
        var until = this._clock.Now + maxMs;
        while (true)
        {
            if (this._cancelled())
                return DriveEnd.Cancelled;
            var step = this._steerer.Step(this._pose, target, stop, radius, until);
            switch (step.Kind)
            {
                case SteerKind.Refused:
                    this._refusal = step.Refusal;
                    return DriveEnd.Refused;
                case SteerKind.Timeout:
                    return DriveEnd.Timeout;
                case SteerKind.Arrived:
                    return DriveEnd.Done;
                case SteerKind.Settle:
                    this._clock.Sleep(this._options.SettleMs);
                    if (!this.Read())
                        return DriveEnd.Bridge;
                    if (this._teleported)
                        return DriveEnd.Teleport;
                    continue;
            }

            this._clock.Sleep(this._options.PollMs);
            var before = this._pose;
            var beforeAt = this._poseAt;
            if (!this.Read())
                return DriveEnd.Bridge;
            if (this._teleported)
                return DriveEnd.Teleport;
            this._steerer.Observe(before, beforeAt, this._pose, this._poseAt);
        }
    }

    /// <summary>Null when the drive just ended (done or out of time); else how the walk ends.</summary>
    private FollowEnd? FromDrive(DriveEnd end, bool lastLeg) => end switch
    {
        DriveEnd.Teleport => this.TeleportEnd(lastLeg),
        DriveEnd.Bridge => FollowEnd.Bridge,
        DriveEnd.Refused => FollowEnd.Refused,
        DriveEnd.Cancelled => FollowEnd.Cancelled,
        _ => null,
    };

    // ---- Portals (7) ----

    /// <summary>The goal is a landscape portal: not in a building or dungeon, so walking in works for most.</summary>
    private bool LandscapeGoal(WorldPoint goal)
    {
        if ((this._pose.Landcell & 0xFFFF) >= 0x100)
            return false;
        if (this._data.Classify(0, goal) == LocationKind.Dungeon)
            return false;
        return !this._data.PortalsNear(goal, PortalMeters).Any(p => p.Cell is { IsIndoor: true });
    }

    /// <summary>How close the last point of a portal walk stops: 1 m to walk in, 2 m to use it from where we stand.</summary>
    private double ApproachRadius(WorldPoint goal)
    {
        var use = this._options.PortalUse == PortalUse.First || (this._options.PortalUse == PortalUse.Auto && !this.LandscapeGoal(goal));
        return use ? 2.0 : Math.Min(1.0, this._options.Radius);
    }

    /// <summary>The nearest world object of class Portal within 5 m of the goal.</summary>
    private WorldObject FindPortal(WorldPoint goal)
    {
        var fresh = this._world?.Query(new[] { "Portal" }, 15);
        return WorldObstacles.PortalAt(fresh ?? this._worldPortals, goal, PortalMeters) ?? WorldObstacles.PortalAt(this._worldPortals, goal, PortalMeters);
    }

    /// <summary>At the portal (1 m or 2 m from it): walk-in modes wait and nudge, use modes use it.  Returns how the walk ends.</summary>
    private FollowEnd EnterPortal(MeshLegReport leg, WorldPoint goal, bool useNow)
    {
        var o = this._options;
        var walkIn = o.PortalUse == PortalUse.Never || (o.PortalUse == PortalUse.Auto && this.LandscapeGoal(goal));
        string name = null;
        if (o.PortalUse != PortalUse.Never && this._commands != null)
        {
            name = this.FindPortal(goal)?.Name;
            if (string.IsNullOrEmpty(name))
            {
                name = null;
                leg.Hint = JoinHint(leg.Hint, "no portal object within 5 m of the goal to use");
            }
        }

        var end = this.EnterPortalCore(leg, goal, walkIn, name, useNow);
        leg.PortalEntry = leg.PortalUses == 0 ? "walk" : walkIn ? "walk+use" : "use";
        return end;
    }

    private FollowEnd EnterPortalCore(MeshLegReport leg, WorldPoint goal, bool walkIn, string name, bool useNow)
    {
        var o = this._options;
        FollowEnd? r;
        if (!walkIn)
        {
            if (name == null)
                return this.WaitTeleport(o.PortalWaitMs) ?? FollowEnd.PortalNoTeleport;

            // Stopped within 2 m: use it, and once more after a few seconds.
            r = this.UseAndWait(leg, name, o.PortalRetryMs);
            if (r != null)
                return r.Value;
            return this.UseAndWait(leg, name, o.PortalUseWaitMs) ?? FollowEnd.PortalNoTeleport;
        }

        // Walked in: give it a moment, then use it; then nudge out and in again and use it once more.
        if (!useNow)
        {
            r = this.WaitTeleport(o.PortalWaitMs);
            if (r != null)
                return r.Value;
        }

        if (name != null)
        {
            r = this.UseAndWait(leg, name, o.PortalUseWaitMs);
            if (r != null)
                return r.Value;
        }

        var back = AtPose(this._pose).Offset(this._pose.Heading + 180, 2);
        r = this.FromDrive(this.Drive(back, 0.7, 3000, true), true);
        if (r != null)
            return r.Value;
        r = this.FromDrive(this.Drive(goal, Math.Min(1.0, o.Radius), 5000, true), true);
        if (r != null)
            return r.Value;
        r = this.WaitTeleport(o.PortalWaitMs);
        if (r != null)
            return r.Value;
        if (name != null)
        {
            r = this.UseAndWait(leg, name, o.PortalUseWaitMs);
            if (r != null)
                return r.Value;
        }

        return FollowEnd.PortalNoTeleport;
    }

    /// <summary>Sends <c>/ub usel &lt;portal name&gt;</c> and waits for the teleport; null when none came.</summary>
    private FollowEnd? UseAndWait(MeshLegReport leg, string name, int waitMs)
    {
        leg.PortalUses++;
        if (!this._commands.Exec($"/ub usel {name}"))
            leg.Hint = JoinHint(leg.Hint, "the bridge refused /ub usel; is the agent bridge in rw mode?");
        return this.WaitTeleport(waitMs);
    }

    /// <summary>Waits up to <paramref name="ms"/> for a teleport (a pose jump); null when none came.</summary>
    private FollowEnd? WaitTeleport(int ms)
    {
        for (var waited = 0; waited < ms; waited += TeleportPollMs)
        {
            if (this._cancelled())
                return FollowEnd.Cancelled;
            this._clock.Sleep(TeleportPollMs);
            if (!this.Read())
                return FollowEnd.Bridge;
            if (this._teleported)
                return FollowEnd.Teleported;
        }

        return null;
    }

    /// <summary>The way turns more than <see cref="MeshWalkOptions.IndoorStopTurnDegrees"/> at corner <paramref name="idx"/>.</summary>
    private bool IsIndoorStop(IReadOnlyList<PathCorner> corners, int idx)
    {
        if (idx < 1 || idx >= corners.Count - 1)
            return false;
        var b = corners[idx].At;
        var a = Along(corners, idx, -1, this._options.IndoorTurnSpan);
        var c = Along(corners, idx, 1, this._options.IndoorTurnSpan);
        var turn = Cli.SignedAngle((Math.Atan2(c.X - b.X, c.Y - b.Y) - Math.Atan2(b.X - a.X, b.Y - a.Y)) * 180 / Math.PI);
        return Math.Abs(turn) > this._options.IndoorStopTurnDegrees;
    }

    /// <summary>The point <paramref name="meters"/> along the path from corner <paramref name="idx"/>, onward (1) or back (-1).</summary>
    private static WorldPoint Along(IReadOnlyList<PathCorner> corners, int idx, int way, double meters)
    {
        var at = corners[idx].At;
        for (var i = idx + way; i >= 0 && i < corners.Count; i += way)
        {
            var next = corners[i].At;
            var d = at.FlatDistanceTo(next);
            if (d >= meters)
                return new WorldPoint(at.X + (next.X - at.X) * meters / d, at.Y + (next.Y - at.Y) * meters / d);
            meters -= d;
            at = next;
        }

        return at;
    }

    /// <summary>The turn at corner <paramref name="idx"/> is over the sharp angle and we're within a few meters of it.</summary>
    private bool IsSharp(IReadOnlyList<PathCorner> corners, int idx, WorldPoint at)
    {
        if (idx < 1 || idx >= corners.Count - 1 || at.FlatDistanceTo(corners[idx].At) >= this._options.SharpCornerMeters)
            return false;
        var a = corners[idx - 1].At;
        var b = corners[idx].At;
        var c = corners[idx + 1].At;
        var inHeading = Math.Atan2(b.X - a.X, b.Y - a.Y) * 180 / Math.PI;
        var outHeading = Math.Atan2(c.X - b.X, c.Y - b.Y) * 180 / Math.PI;
        return Math.Abs(Cli.SignedAngle(outHeading - inHeading)) > this._options.SharpTurnDegrees;
    }

    /// <summary>Reads the pose and sets <see cref="_teleported"/> when it jumped.</summary>
    private bool Read()
    {
        var before = this._pose;
        if (!this._poses.TryRead(out var pose, out var exit))
        {
            this._bridgeExit = exit;
            return false;
        }

        this._pose = pose;
        this._poseAt = this._clock.Now;
        this._teleported = IsTeleport(before, pose, this._options.TeleportMeters);
        return true;
    }

    /// <summary>A flat jump over the limit between polls, or a landblock change that isn't to a next-door one.</summary>
    internal static bool IsTeleport(Cli.Pose before, Cli.Pose after, double meters)
    {
        if (before.DistanceTo(after) > meters)
            return true;
        var dx = Math.Abs((int)(before.Landcell >> 24) - (int)(after.Landcell >> 24));
        var dy = Math.Abs((int)((before.Landcell >> 16) & 0xFF) - (int)((after.Landcell >> 16) & 0xFF));
        return dx > 1 || dy > 1;
    }
}
