#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using RedoxExtensions.Nav;
using RedoxExtensions.Nav.Trips;

namespace RedoxExtensions.AgentCli;

/// <summary>What <see cref="TripRunner"/> asks of the client.  The bridge in rectl, a fake game in the tests.
/// Commands go through <see cref="IGameCommands.Exec"/> (false = the bridge refused, nothing was sent); a lost
/// connection is an <see cref="IOException"/> or a <see cref="System.Net.Sockets.SocketException"/>.</summary>
internal interface ITripGame : IPoseSource, IGameCommands
{
    /// <summary>The bridge's mode: ro, rw or full.</summary>
    string Mode();

    /// <summary>Health at the last pose read; null when the state didn't say.</summary>
    int? Health { get; }

    /// <summary>The sequence number the next journal event will get.</summary>
    long LatestSeq();

    /// <summary>The chat and plugin lines from <paramref name="since"/> on, and where to read from next.</summary>
    IReadOnlyList<string> Lines(long since, out long next);

    /// <summary>What the character can use now.</summary>
    TripProfile Profile();

    /// <summary>Whether the character has vitae now, always asked of the client; null when it can't be told.</summary>
    bool? Vitae();

    /// <summary>The exact name of an inventory item of this name, or null when none is carried.</summary>
    string? CarriedItem(string name);
}

/// <summary>The planner as the trip uses it: the same for <c>nav plan</c> and <c>go trip</c>.</summary>
internal interface ITripPlans
{
    TripAnswer Plan(TripPos? from, IReadOnlyDictionary<string, string> banned, TripProfile profile);

    /// <summary>The position to walk to (a cell-only one gets its spot).</summary>
    TripPos Resolve(TripPos p);

    /// <summary>One step as one line of text.</summary>
    string Line(TripStep step);
}

internal sealed class TripPlans : ITripPlans
{
    private readonly ITripWalker _walker;
    private readonly Func<TripPos, TripPos> _resolve;
    private readonly TravelLinkSet _set;
    private readonly TripGoal _goal;
    private readonly Func<TripProfile, TripRules> _rules;
    private readonly int _ways;
    private readonly bool _driving;

    /// <param name="driving">The plan is to be driven: nothing that <c>go trip</c> can't do (NPC teleports).</param>
    public TripPlans(ITripWalker walker, Func<TripPos, TripPos> resolve, TravelLinkSet set, TripGoal goal,
        Func<TripProfile, TripRules> rules, int ways = 1, bool driving = false)
    {
        this._walker = walker;
        this._resolve = resolve;
        this._set = set;
        this._goal = goal;
        this._rules = rules;
        this._ways = ways;
        this._driving = driving;
    }

    public TripAnswer Plan(TripPos? from, IReadOnlyDictionary<string, string> banned, TripProfile profile)
    {
        var rules = this._rules(profile);
        var planner = new TripPlanner(this._walker, this._set.Links,
            l => banned.TryGetValue(l.Id, out var why) ? "failed on this trip: " + why
                : this._driving && l.Kind == LinkKind.Npc ? "go trip can't talk to an NPC"
                : rules.Refusal(l, this._set.TownNetLandblocks),
            profile.UsesUp, this._set.KnownWalks, new TripPlannerOptions { Ways = this._ways });
        return planner.Plan(from, this._goal);
    }

    public TripPos Resolve(TripPos p) => this._resolve(p);

    public string Line(TripStep step) => Cli.StepLine(this._walker, this._resolve, step);
}

internal sealed class TripStepReport
{
    public int Plan { get; init; }

    public int Number { get; init; }

    public string Kind { get; init; } = "";

    public string? Id { get; init; }

    public string Name { get; init; } = "";

    /// <summary>done, stuck, noTeleport, wrongLanding, castFailed, gemMissing, died, cancelled or bridge.</summary>
    public string Outcome { get; set; } = "done";

    public string? Detail { get; set; }

    public double Seconds { get; set; }

    public JsonObject ToJson() => new()
    {
        ["plan"] = this.Plan,
        ["step"] = this.Number,
        ["kind"] = this.Kind,
        ["id"] = this.Id,
        ["name"] = this.Name,
        ["outcome"] = this.Outcome,
        ["seconds"] = Math.Round(this.Seconds, 1),
        ["detail"] = this.Detail,
    };
}

internal sealed class TripRunResult
{
    /// <summary>arrived, stuck, died, noWay, cancelled, bridge, or refused (it never started).</summary>
    public string Outcome { get; set; } = "";

    public string? Reason { get; set; }

    public int Plans { get; set; }

    public int Replans { get; set; }

    public double Seconds { get; set; }

    public List<TripStepReport> Steps { get; } = new();

    public List<(string Id, string Name, string Why)> Banned { get; } = new();

    public List<string> Warnings { get; } = new();

    public Cli.Pose? Start { get; set; }

    public Cli.Pose? End { get; set; }

    public JsonObject ToJson() => new()
    {
        ["schema"] = "redox-trip-run/1",
        ["outcome"] = this.Outcome,
        ["arrived"] = this.Outcome == "arrived",
        ["reason"] = this.Reason,
        ["plans"] = this.Plans,
        ["replans"] = this.Replans,
        ["seconds"] = Math.Round(this.Seconds, 1),
        ["start"] = this.Start == null ? null : Cli.NavJson(this.Start),
        ["end"] = this.End == null ? null : Cli.NavJson(this.End),
        ["steps"] = new JsonArray(this.Steps.Select(s => (JsonNode)s.ToJson()).ToArray()),
        ["banned"] = new JsonArray(this.Banned.Select(b => (JsonNode)new JsonObject
        {
            ["id"] = b.Id, ["name"] = b.Name, ["reason"] = b.Why,
        }).ToArray()),
        ["warnings"] = new JsonArray(this.Warnings.Distinct().Select(w => (JsonNode)JsonValue.Create(w)!).ToArray()),
    };
}

/// <summary>
/// rectl go trip (Plan-TripPlanner §9): drives a plan once.  Every walk is a <see cref="MeshWalker"/> walk; a recall
/// is cast the way <c>meta-tools/castspell.py</c> casts; a gem is used with <c>/ub usei</c>.  After each teleport the
/// landing is checked; a link that fails is banned for the trip and the rest is planned again from where the character
/// is.  It never starts VT or turns combat on.
/// </summary>
internal sealed class TripRunner
{
    public const int MaxReplans = 4;

    internal const int LandingWaitMs = 20000;
    internal const int GemWaitMs = 10000;
    internal const int CastTries = 12;

    private const int PollMs = 500;
    private const int CastPauseMs = 1500;
    private const int ReplyWaitMs = 6000;
    private const int VtStopWaitMs = 4000;
    private const int WatchMs = 2000;
    private const int PortalSpaceWaitMs = 20000;
    private const int PortalSpacePollMs = 1000;

    /// <summary>A pose this far from where the character stood still to cast or use a gem is a teleport.</summary>
    private const double JumpMeters = 5;

    private const double LandingMeters = 60;

    private static readonly Regex UbResult = new(@"^\[UB\] Result: \[number\] (\d+)");
    private static readonly Regex VtLine = new(@"^\[VTank\] Macro (started|stopped)");

    /// <summary>The server's refusals: "You must complete a quest to interact with that portal.", "You are not powerful
    /// enough to interact with that portal!", ...</summary>
    private static readonly Regex PortalRefusal = new("^(You|Non-PKs|PKs|Only) .*interact with that portal", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The death lines <c>charwatch.py</c> and <c>metachain.py</c> know, and the corpse lines.</summary>
    private static readonly Regex DeathLine = new(
        @"^(You have died|You died|You've been killed|You have been killed|Your corpse is located|You have retained all your items)"
        + @"|^(?!.*(tells you|says, ))[^\[]*\bkilled you\b",
        RegexOptions.IgnoreCase);

    private readonly ITripGame _game;
    private readonly ITripPlans _plans;
    private readonly Func<IPoseSource, MeshWalkOptions, Func<bool>, MeshWalker> _walker;
    private readonly IWalkClock _clock;
    private readonly MeshWalkOptions _walk;
    private readonly Action<string> _progress;
    private readonly Func<bool> _cancelled;
    private readonly bool _stopVt;
    private readonly TripRunResult _result = new();
    private readonly Dictionary<string, string> _banned = new(StringComparer.OrdinalIgnoreCase);
    private readonly WatchedPoses _poses;

    private long _watchSeq;
    private string? _portalRefusal;

    /// <summary>The portal being walked into, and whether he was at it when the chat was last read: a refused portal
    /// says so again as he walks out of it, and those lines are not the next portal's.</summary>
    private WorldPoint? _entering;
    private bool _wasAtPortal;
    private const double AtPortalMeters = 5;
    private long _watchedAt;
    private string? _death;
    private bool _vtStarted;
    private bool? _vitaeBefore;
    private Cli.Pose? _last;

    public TripRunner(ITripGame game, ITripPlans plans, Func<IPoseSource, MeshWalkOptions, Func<bool>, MeshWalker> walker,
        IWalkClock clock, MeshWalkOptions walk, bool stopVt, Action<string>? progress = null, Func<bool>? cancelled = null)
    {
        this._game = game;
        this._plans = plans;
        this._walker = walker;
        this._clock = clock;
        this._walk = walk;
        this._stopVt = stopVt;
        this._progress = progress ?? (_ => { });
        this._cancelled = cancelled ?? (() => false);
        this._poses = new WatchedPoses(this);
    }

    /// <summary>How a step, or the whole trip, ends early.</summary>
    private sealed class TripEnded : Exception
    {
        public TripEnded(string outcome, string reason)
            : base(reason) => this.Outcome = outcome;

        public string Outcome { get; }
    }

    /// <summary>A step that failed: the trip plans again.</summary>
    private sealed class StepFailed : Exception
    {
        public StepFailed(string outcome, string reason)
            : base(reason) => this.Outcome = outcome;

        public string Outcome { get; }
    }

    private sealed class WatchedPoses : IPoseSource
    {
        private readonly TripRunner _trip;

        public WatchedPoses(TripRunner trip) => this._trip = trip;

        public bool TryRead(out Cli.Pose pose, out int exit)
        {
            if (!this._trip._game.TryRead(out pose, out exit))
                return false;
            this._trip._last = pose;
            if (this._trip._game.Health is <= 0)
                this._trip._death ??= "health reads 0";
            return true;
        }
    }

    public TripRunResult Run()
    {
        var began = this._clock.Now;
        try
        {
            this.CheckStart();
            this.Drive();
        }
        catch (TripEnded e)
        {
            this.End(e.Outcome, e.Message);
        }
        catch (TravelProfileException e)
        {
            this.End(this._result.Plans == 0 ? "refused" : "bridge", e.Message);
        }
        catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or System.Text.Json.JsonException)
        {
            this.End("bridge", "the bridge stopped answering: " + e.Message);
        }

        this._result.Seconds = (this._clock.Now - began) / 1000.0;
        this._result.End = this._last;
        this._progress(FormattableString.Invariant(
            $"trip: {this._result.Outcome} after {this._result.Seconds:0} s{(this._result.Reason != null ? ": " + this._result.Reason : "")}"));
        return this._result;
    }

    private void End(string outcome, string? reason)
    {
        this._result.Outcome = outcome;
        this._result.Reason = reason;
    }

    private Cli.Pose ReadPose()
    {
        if (!this._poses.TryRead(out var pose, out _))
            throw new TripEnded("bridge", "the client didn't give its position");
        return pose;
    }

    // ---- Before anything moves ----

    /// <summary>Everything that keeps a trip from starting.  Only the VT stop (--stop-vt) changes anything.</summary>
    private void CheckStart()
    {
        var mode = this._game.Mode();
        if (mode is not ("rw" or "full"))
            throw new TripEnded("refused", $"the agent bridge is read-only (mode {mode}): '/re agent rw' in game");

        this._result.Start = this.ReadPose();
        if (this._game.Health is <= 0)
            throw new TripEnded("refused", "the character is dead (health 0)");

        this._vitaeBefore = this._game.Vitae();
        this._watchSeq = this._game.LatestSeq();
        switch (this.Mexec("isportaling[]"))
        {
            case null:
                throw new TripEnded("refused", "UtilityBelt didn't answer /ub mexec isportaling[], so portal space can't be told (is UB loaded?)");
            case not 0:
                throw new TripEnded("refused", "the character is in portal space");
        }

        var vt = this.VtRunning();
        if (vt == false)
            return;
        if (!this._stopVt)
        {
            throw new TripEnded("refused", vt == true
                ? "VT is running (the journal's last macro line is 'started'): it would steer too.  Stop it, or pass --stop-vt"
                : "can't tell whether VT is running (the journal has no '[VTank] Macro started/stopped' line).  Pass --stop-vt to send /vt stop first");
        }

        if (this.Ask("/vt stop", new Regex(@"^\[VTank\] Macro stopped"), VtStopWaitMs) == null)
        {
            if (vt == true)
                throw new TripEnded("refused", "sent /vt stop, but VT didn't say 'Macro stopped'");
            this._result.Warnings.Add("sent /vt stop; VT printed no confirmation, and whether it was running wasn't known");
        }

        // Lines up to here are the stop's own: a 'started' after this is someone starting VT.
        this._watchSeq = this._game.LatestSeq();
    }

    /// <summary>From the newest macro line the journal still has; null when it has none.</summary>
    private bool? VtRunning()
    {
        var line = this._game.Lines(0, out _).LastOrDefault(l => VtLine.IsMatch(l));
        return line == null ? null : VtLine.Match(line).Groups[1].Value == "started";
    }

    // ---- Commands ----

    private void Send(string command)
    {
        for (var tries = 0; ; tries++)
        {
            if (this._game.Exec(command))
                return;
            if (tries >= 3)
                throw new TripEnded("bridge", $"the bridge refused '{command}' {tries + 1} times");
            this._clock.Sleep(CastPauseMs);
        }
    }

    /// <summary>Sends a command once and waits for a line matching <paramref name="reply"/>; null when none came.</summary>
    private Match? Ask(string command, Regex reply, int waitMs)
    {
        var seq = this._game.LatestSeq();
        this.Send(command);
        var until = this._clock.Now + waitMs;
        while (true)
        {
            foreach (var line in this._game.Lines(seq, out seq))
            {
                if (reply.Match(line) is { Success: true } m)
                    return m;
            }

            if (this._clock.Now >= until)
                return null;
            this._clock.Sleep(PollMs / 2);
        }
    }

    private long? Mexec(string expression) =>
        this.Ask("/ub mexec " + expression, UbResult, ReplyWaitMs) is { } m
            ? long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)
            : null;

    // ---- Watching ----

    private void Watch()
    {
        this._watchedAt = this._clock.Now;
        foreach (var line in this._game.Lines(this._watchSeq, out this._watchSeq))
        {
            if (DeathLine.IsMatch(line))
                this._death ??= "the chat said: " + line.Trim();
            else if (line.StartsWith("[VTank] Macro started", StringComparison.Ordinal))
                this._vtStarted = true;
            else if (this._wasAtPortal && PortalRefusal.IsMatch(line))
                this._portalRefusal = line.Trim();
        }

        this._wasAtPortal = this._entering is { } portal && this._last is { } last && portal.FlatDistanceTo(new WorldPoint(last.WorldX, last.WorldY)) <= AtPortalMeters;
    }

    /// <summary>The walker's cancel test: Ctrl+C, a death, or VT started under us.</summary>
    private bool Interrupted()
    {
        if (this._cancelled() || this._death != null || this._vtStarted)
            return true;
        if (this._clock.Now - this._watchedAt >= WatchMs)
            this.Watch();
        return this._death != null || this._vtStarted;
    }

    private void ThrowIfInterrupted()
    {
        if (this._death != null)
            throw new TripEnded("died", this._death);
        if (this._cancelled())
            throw new TripEnded("cancelled", "cancelled");
        if (this._vtStarted)
            throw new TripEnded("cancelled", "VT was started during the trip");
    }

    private void Wait(int ms)
    {
        this._clock.Sleep(ms);
        this.Interrupted();
        this.ThrowIfInterrupted();
    }

    /// <summary>After a teleport nobody asked for: was it a death?  Health, the chat, and vitae that wasn't there.</summary>
    private void CheckDeath()
    {
        this._clock.Sleep(WatchMs);
        this.ReadPose();
        this.Watch();
        if (this._death == null && this._vitaeBefore == false && this._game.Vitae() == true)
            this._death = "a teleport nobody asked for, and vitae that wasn't there before";
        this.ThrowIfInterrupted();
    }

    // ---- The trip ----

    private void Drive()
    {
        var finalWalkFailed = false;
        var takenTo = new HashSet<uint>();
        string? failure = null;
        var failedOnFoot = false;
        while (true)
        {
            this.Watch();
            this.ThrowIfInterrupted();
            var pose = this.ReadPose();
            var profile = this._game.Profile();
            var answer = this._plans.Plan(Cli.PoseTripPos(pose), this._banned, profile);
            this.Watch();
            this.ThrowIfInterrupted();

            if (answer.Best is not { } route || finalWalkFailed && route.Steps.All(s => s.Link == null))
            {
                throw new TripEnded(failedOnFoot ? "stuck" : "noWay",
                    failure == null ? answer.Reason ?? "no way" : $"{failure}; and there is no other way: {answer.Reason ?? "only the same walk"}");
            }

            this._result.Plans++;
            this._result.Warnings.AddRange(answer.Warnings);
            var plan = this._result.Plans;
            this._progress(FormattableString.Invariant(
                $"trip: plan {plan}, {route.Steps.Count} step(s), about {route.Seconds:0} s{(route.Estimated ? " (estimated)" : "")}"));
            for (var i = 0; i < route.Steps.Count; i++)
                this._progress($"  {i + 1}. {this._plans.Line(route.Steps[i])}");

            var replan = false;
            for (var i = 0; i < route.Steps.Count && !replan; i++)
            {
                var step = route.Steps[i];
                var report = new TripStepReport
                {
                    Plan = plan, Number = i + 1, Kind = step.Link?.Kind.ToString().ToLowerInvariant() ?? "walk", Id = step.Link?.Id,
                    Name = step.Link?.Name ?? "",
                };
                this._result.Steps.Add(report);
                var began = this._clock.Now;
                var label = $"[{i + 1}/{route.Steps.Count}] {report.Kind}{(step.Link != null ? $" \"{report.Name}\"" : "")}";
                try
                {
                    this.RunStep(step);
                    report.Seconds = (this._clock.Now - began) / 1000.0;
                    this._progress(FormattableString.Invariant($"{label}: done ({report.Seconds:0.0} s)"));
                }
                catch (TripEnded e)
                {
                    report.Outcome = e.Outcome;
                    report.Detail = e.Message;
                    report.Seconds = (this._clock.Now - began) / 1000.0;
                    throw;
                }
                catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or System.Text.Json.JsonException
                                              or TravelProfileException)
                {
                    report.Outcome = "bridge";
                    report.Detail = e.Message;
                    report.Seconds = (this._clock.Now - began) / 1000.0;
                    throw;
                }
                catch (StepFailed e)
                {
                    report.Outcome = e.Outcome;
                    report.Detail = e.Message;
                    report.Seconds = (this._clock.Now - began) / 1000.0;
                    this._progress(FormattableString.Invariant($"{label}: {e.Outcome} ({report.Seconds:0.0} s): {e.Message}"));
                    failedOnFoot = e.Outcome == "stuck";
                    failure = $"{report.Kind}{(step.Link != null ? $" \"{report.Name}\"" : "")}: {e.Message}";
                    if (step.Link is { } link)
                    {
                        this._banned[link.Id] = e.Message;
                        this._result.Banned.Add((link.Id, link.Name, e.Message));
                    }
                    else if (e.Outcome == "wrongLanding" && answer.GoalPortal is { } inside
                             && this.LandedAt(this._last!, this._plans.Resolve(inside.Land)))
                    {
                        throw new TripEnded("stuck", $"the destination stands in the portal \"{inside.Name}\", which took us through; pick a point beside it");
                    }
                    else if (e.Outcome == "stuck")
                    {
                        // The same walk would be stuck again.
                        finalWalkFailed = true;
                    }
                    else if (e.Outcome == "wrongLanding" && !takenTo.Add(this._last!.Landcell >> 16))
                    {
                        // Taken once is an accident; to the same place again, the walk runs into a portal.
                        throw new TripEnded("stuck", $"the walk to the goal was taken to the same place twice: {e.Message}");
                    }

                    if (this._result.Replans >= MaxReplans)
                        throw new TripEnded(failedOnFoot ? "stuck" : "noWay", $"gave up after {MaxReplans} new plans; last: {failure}");
                    this._result.Replans++;
                    this._progress($"trip: planning again ({this._result.Replans} of {MaxReplans}) from here"
                                   + (step.Link != null ? $", without \"{step.Link.Name}\"" : ""));
                    replan = true;
                }
            }

            if (!replan)
            {
                this.ReadPose();
                this.End("arrived", null);
                return;
            }
        }
    }

    private void RunStep(TripStep step)
    {
        this.ThrowIfInterrupted();
        var link = step.Link;
        if (link == null)
        {
            this.WalkTo(step.To, false);
            return;
        }

        if (link.From is { } source)
        {
            if (link.Kind != LinkKind.Portal)
                throw new StepFailed("noTeleport", $"go trip can't take a {link.Kind} link");
            this.WalkTo(source, true);
            this.CheckLanding(this._last!, link, true);
            return;
        }

        if (link.Kind == LinkKind.Recall)
            this.Recall(link);
        else if (link.Kind == LinkKind.Gem)
            this.Gem(link);
        else
            throw new StepFailed("noTeleport", $"go trip can't take a {link.Kind} link");
    }

    private void WalkTo(TripPos to, bool intoPortal)
    {
        var p = this._plans.Resolve(to);
        if (p.At is not { } at)
            throw new StepFailed("stuck", $"where cell {p.Cell:X8} is isn't known (no AC client dats)");

        var indoor = Cells.IsIndoor(p.Cell);
        var options = this._walk with
        {
            IntoPortal = intoPortal,
            GoalCell = indoor ? p.Cell : null,
            GoalZ = (indoor || !intoPortal) && at.HasZ ? at.Z : double.NaN,
        };
        this._portalRefusal = null;
        this._wasAtPortal = false;
        this._entering = intoPortal ? at : null;
        var result = this._walker(this._poses, options, () => this.Interrupted() || intoPortal && this._portalRefusal != null).Run(new[] { at });
        this._result.Warnings.AddRange(result.Warnings);
        this.ThrowIfInterrupted();
        if (intoPortal && result.Outcome != "teleported" && this._portalRefusal != null)
            throw new StepFailed("noTeleport", "the portal refused us: " + this._portalRefusal);

        if (result.BridgeExit != null || result.Outcome == "bridge" || result.Start == null)
        {
            throw new TripEnded("bridge", result.Refusal?["error"]?.GetValue<string>() is { } refused
                ? "the plugin refused a key: " + refused
                : "the client stopped answering during the walk (hung or crashed?)");
        }

        if (result.Cancelled)
            throw new TripEnded("cancelled", "cancelled");

        var leg = result.Legs[^1];
        var detail = string.Create(CultureInfo.InvariantCulture, $"{leg.Outcome} {leg.Distance:0} m short")
                     + (leg.Hint != null ? "; " + leg.Hint : "");
        switch (result.Outcome)
        {
            case null when !intoPortal:
            case "teleported" when intoPortal:
                return;
            case null:
            case "portalNoTeleport":
                throw new StepFailed("noTeleport", "the portal didn't take us" + (leg.Hint != null ? ": " + leg.Hint : ""));
            case "portaled":
            case "teleported":
                this.CheckDeath();
                this.LeavePortalSpace();
                throw new StepFailed("wrongLanding", $"teleported on the way, to {Describe(this._last!)}");
            default:
                throw new StepFailed("stuck", detail);
        }
    }

    private static string Describe(Cli.Pose pose)
    {
        var ns = Cli.WorldToNav(pose.WorldY);
        var ew = Cli.WorldToNav(pose.WorldX);
        return (pose.Landcell & 0xFFFF) >= 0x100
            ? $"cell {pose.Landcell:X8}"
            : string.Create(CultureInfo.InvariantCulture,
                $"cell {pose.Landcell:X8} ({Math.Abs(ns):0.00}{(ns >= 0 ? "N" : "S")} {Math.Abs(ew):0.00}{(ew >= 0 ? "E" : "W")})");
    }

    private static bool Jumped(Cli.Pose before, Cli.Pose after) =>
        before.DistanceTo(after) > JumpMeters || before.Landcell >> 16 != after.Landcell >> 16;

    private bool LandedAt(Cli.Pose pose, TripPos land)
    {
        if (Cells.Landblock(pose.Landcell) != Cells.Landblock(land.Cell))
            return false;
        if (Cells.IsIndoor(land.Cell) || land.At is not { } at)
            return true;
        return at.FlatDistanceTo(new WorldPoint(pose.WorldX, pose.WorldY)) <= LandingMeters;
    }

    /// <summary>The landing's landblock (outdoors also within 60 m), two reads in a row, within 20 s; then out of
    /// portal space.</summary>
    /// <param name="teleported">The walk already saw the jump; else one must be seen from <paramref name="before"/>.</param>
    private void CheckLanding(Cli.Pose before, TravelLink link, bool teleported)
    {
        var land = this._plans.Resolve(link.Land);
        var until = this._clock.Now + LandingWaitMs;
        var matches = 0;
        while (true)
        {
            var pose = this.ReadPose();
            this.ThrowIfInterrupted();
            teleported = teleported || Jumped(before, pose);
            matches = teleported && this.LandedAt(pose, land) ? matches + 1 : 0;
            if (matches >= 2)
                break;
            if (this._clock.Now >= until)
            {
                if (!teleported)
                    throw new StepFailed("noTeleport", "no teleport came");
                this.CheckDeath();
                throw new StepFailed("wrongLanding", $"landed at {Describe(this._last!)}, not in landblock {Cells.Landblock(land.Cell):X4}");
            }

            this.Wait(PollMs);
        }

        this.LeavePortalSpace();
    }

    private void LeavePortalSpace()
    {
        var until = this._clock.Now + PortalSpaceWaitMs;
        while (true)
        {
            var portaling = this.Mexec("isportaling[]");
            if (portaling == 0)
                return;
            if (portaling == null || this._clock.Now >= until)
            {
                this._result.Warnings.Add("couldn't tell that portal space had ended");
                return;
            }

            this.Wait(PortalSpacePollMs);
        }
    }

    /// <summary>What castspell.py does: known (getisspellknown), then actiontrycastbyid until 1; 2 = impossible.</summary>
    private void Recall(TravelLink link)
    {
        var spell = link.SpellId ?? 0;
        var known = this.Mexec($"getisspellknown[{spell}]");
        if (known != 1)
            throw new StepFailed("castFailed", known == null ? "UtilityBelt didn't answer getisspellknown" : $"spell {spell} isn't known");

        var before = this.ReadPose();
        for (var i = 0; ; i++)
        {
            this.ReadPose();
            this.ThrowIfInterrupted();
            var r = this.Mexec($"actiontrycastbyid[{spell}]");
            if (r == 1)
                break;
            if (r == 2)
                throw new StepFailed("castFailed", "the cast is impossible here (UB answered 2)");
            if (i + 1 >= CastTries)
                throw new StepFailed("castFailed", $"the cast never began after {CastTries} tries (a wand? getcombatstate[])");
            this.Wait(CastPauseMs);
        }

        try
        {
            this.CheckLanding(before, link, false);
        }
        catch (StepFailed e) when (e.Outcome == "noTeleport")
        {
            throw new StepFailed("castFailed", "the cast began but no teleport came (fizzled or interrupted?)");
        }
    }

    private void Gem(TravelLink link)
    {
        var item = this._game.CarriedItem(link.Item!)
                   ?? throw new StepFailed("gemMissing", $"\"{link.Item}\" isn't in the pack");
        var before = this.ReadPose();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            this.ThrowIfInterrupted();
            // A slow teleport (or no answer): using it again could waste a second one, so wait for the landing.
            if (attempt > 0 && this.Mexec("isportaling[]") != 0)
            {
                this.CheckLanding(before, link, false);
                return;
            }

            // Gone after the first use: it was taken, so wait for its teleport rather than use another.
            if (attempt == 0 || this._game.CarriedItem(item) != null)
                this.Send($"/ub usei {item}");
            var until = this._clock.Now + GemWaitMs;
            while (this._clock.Now < until)
            {
                this.Wait(PollMs);
                if (Jumped(before, this.ReadPose()))
                {
                    this.CheckLanding(before, link, true);
                    return;
                }
            }
        }

        throw new StepFailed("noTeleport", $"used \"{item}\" twice and no teleport came");
    }
}
