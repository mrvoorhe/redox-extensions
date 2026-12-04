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

/// <summary>The tunables of a mesh walk (Plan-MeshWalking 5.1, 6.2).</summary>
internal sealed class MeshWalkOptions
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
}

/// <summary>A spot a stuck event would mark (Phase 3 marks it and plans round it).</summary>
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

    public bool Succeeded => this.Outcome is null or "teleported" && !this.Cancelled && this.BridgeExit == null && this.Refusal == null;
}

/// <summary>
/// Walks a character along RynthNav navmesh paths with <see cref="KeySteerer"/> (Plan-MeshWalking 6.2).  Each leg
/// (one point of <c>go to</c>) has the states Plan, Follow, Fallback and Done: Plan finds a path from the real pose; Follow
/// chases its corners; Fallback walks straight at the goal when there is no mesh path.  Phase 2: a stuck event ends
/// the walk (<c>stuck</c>); stuck handling (blocked spots, doors, replanning) and the portal policy slot in as more
/// follow-loop results and more planning inputs (<see cref="Circles"/>).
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
    private Cli.Pose _pose;
    private long _poseAt;
    private bool _teleported;
    private int? _bridgeExit;
    private JsonObject _refusal;

    public MeshWalker(NavData data, IPathPlanner planner, IPoseSource poses, KeySteerer steerer, IWalkClock clock,
        MeshWalkOptions options, Func<bool> cancelled = null)
    {
        this._data = data;
        this._planner = planner;
        this._poses = poses;
        this._steerer = steerer;
        this._clock = clock;
        this._options = options;
        this._cancelled = cancelled ?? (() => false);
    }

    /// <summary>Circles to plan round: blocked spots, live portals, NPCs.  Phase 2 has none; Phase 3 and 4 fill it.</summary>
    public List<AvoidCircle> Circles { get; } = new();

    private enum WalkState { Plan, Follow, Fallback, Done }

    private enum FollowEnd
    {
        Arrived, Stuck, Timeout, Portaled, Teleported, PortalNoTeleport, Replan, WrongFloor, Cancelled, Bridge, Refused,
        MeshReached, StraightLimit,
    }

    private static WorldPoint AtPose(Cli.Pose pose) => new(pose.WorldX, pose.WorldY, pose.Z);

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
        var from = new CellPos(pose.Landcell, pose.X, pose.Y, pose.Z);
        for (var i = 0; i < points.Count; i++)
        {
            var leg = new MeshLegReport { To = this.GoalFor(points, i) };
            var plan = this.PlanLeg(from, leg.To, i == points.Count - 1);
            leg.Plan = plan;
            leg.Corners = plan.Corners;
            leg.PortalFellBack = plan.FellBack;
            leg.Outcome = this.PlanFailure(plan, leg);
            result.Legs.Add(leg);
            if (leg.Outcome != "planned")
            {
                result.Outcome = leg.Outcome;
                break;
            }

            var end = plan.Corners[^1].At;
            from = end.ToOutdoorCell();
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
        try
        {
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
            Avoid = this.Circles.ToArray(),
        };
        return NavRouter.FindPath(this._data, this._planner, from, goal.ToOutdoorCell(), options);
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

    private MeshLegReport WalkLeg(WorldPoint goal, bool lastLeg)
    {
        var leg = new MeshLegReport { To = goal };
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
                        corners = new[]
                        {
                            new PathCorner(AtPose(this._pose), LegKind.Start, CornerKind.Start),
                            new PathCorner(goal.HasZ ? goal : goal with { Z = this._pose.Z }, LegKind.Gap, CornerKind.Goal),
                        };
                    leg.Corners = corners;

                    var end = this.Follow(leg, corners, goal, lastLeg, straight, watchForMesh, straightLimit,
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
                            outcome = end switch
                            {
                                FollowEnd.Stuck => "stuck",
                                FollowEnd.Timeout => "timeout",
                                FollowEnd.Portaled => "portaled",
                                FollowEnd.Teleported => "teleported",
                                FollowEnd.PortalNoTeleport => "portalNoTeleport",
                                FollowEnd.Cancelled => "cancelled",
                                _ => "bridge",
                            };
                            state = WalkState.Done;
                            break;
                    }

                    break;
                }
            }
        }

        leg.Outcome = outcome ?? "cancelled";
        leg.Distance = AtPose(this._pose).FlatDistanceTo(goal);
        leg.ElapsedMs = this._clock.Now - began;
        return leg;
    }

    /// <summary>
    /// The poll loop of Follow and Fallback: reads the pose, checks for a teleport, advances the corner index, steers,
    /// and watches progress and stuck.  Returns how the follow ended.
    /// </summary>
    private FollowEnd Follow(MeshLegReport leg, IReadOnlyList<PathCorner> corners, WorldPoint goal, bool lastLeg, bool straight,
        bool watchForMesh, double straightLimit, ref int noProgressReplans, out double distanceToGoal)
    {
        var o = this._options;
        var lastIdx = corners.Count - 1;
        var idx = 1;
        var started = AtPose(this._pose);
        var legStart = this._clock.Now;
        var length = PathTools.Remaining(corners, 1, started);
        var timeoutMs = o.LegTimeoutMs > 0 ? o.LegTimeoutMs : (long)Math.Max(60000, 3 * length / 10 * 1000);
        var deadline = legStart + timeoutMs;
        var stuck = straight ? new StuckWatch(o.FallbackStuckMeters, o.FallbackStuckMs) : new StuckWatch(o.MeshStuckMeters, o.MeshStuckMs);
        var gapEnds = new HashSet<WorldPoint>(corners.Where(c => c.LegIn != LegKind.Mesh && c.LegIn != LegKind.Start).Select(c => c.At));
        var best = length;
        var bestAt = legStart;
        var offSince = -1L;
        var lastMeshCheck = legStart;
        distanceToGoal = started.FlatDistanceTo(goal);

        Func<WorldPoint, WorldPoint, bool> clear = straight
            ? null
            : (a, b) => !gapEnds.Contains(b) && this._planner.WalkableStraight(a, b, this.Circles.Where(c => c.Hard).ToArray());

        while (true)
        {
            if (this._cancelled())
                return FollowEnd.Cancelled;

            var at = AtPose(this._pose);
            distanceToGoal = at.FlatDistanceTo(goal);
            idx = PathTools.Advance(corners, idx, at, o.CornerReach, 0, o.Lookahead, clear);
            idx = Math.Min(idx, lastIdx);
            var isLastCorner = idx == lastIdx;
            var target = corners[idx].At;
            var radius = isLastCorner ? o.Radius : o.CornerReach;

            double? maxRunOff = null;
            if (!isLastCorner && this.IsSharp(corners, idx, at))
                maxRunOff = o.SharpRunOffDegrees;

            var step = this._steerer.Step(this._pose, target, isLastCorner && lastLeg, radius, deadline, maxRunOff, isLastCorner);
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
                        idx++;
                        continue;
                    }

                    distanceToGoal = at.FlatDistanceTo(goal);
                    if (lastLeg && !straight && !double.IsNaN(o.GoalZ) && Math.Abs(this._pose.Z - corners[lastIdx].At.Z) > o.ZTolerance)
                        return FollowEnd.WrongFloor;
                    if (lastLeg && o.IntoPortal)
                        return this.WaitForTeleport();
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

            if (stuck.Update(this._pose, step.At, step.WantRun, step.ForwardStarted))
            {
                var spot = at.Offset(this._steerer.LastDriveHeading, 3.5);
                leg.Blocked.Add(new StuckSpot(spot, 2.5, "blocked",
                    $"stuck {stuck.Moved(this._pose):0.0} m in {stuck.WindowMs / 1000.0:0.0#} s"));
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

    private FollowEnd TeleportEnd(bool lastLeg) => lastLeg && this._options.IntoPortal ? FollowEnd.Teleported : FollowEnd.Portaled;

    /// <summary>At the portal: wait a moment for it to take us (Phase 4 adds using it).</summary>
    private FollowEnd WaitForTeleport()
    {
        for (var waited = 0; waited < this._options.PortalWaitMs; waited += 500)
        {
            this._clock.Sleep(500);
            if (!this.Read())
                return FollowEnd.Bridge;
            if (this._teleported)
                return FollowEnd.Teleported;
        }

        return FollowEnd.PortalNoTeleport;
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
