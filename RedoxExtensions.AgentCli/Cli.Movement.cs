using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;

using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli;

/// <summary>
/// rectl go: moves the character with the movement keys the keymap binds, the way a player would.  Keys are held as
/// short leases the plugin lets go of by itself (see KeyInput.Press), renewed while rectl wants them held, so a key
/// never stays down for long after rectl stops.
/// </summary>
public partial class Cli
{
    /// <summary>rectl go moves and the keymap actions they press.</summary>
    public static readonly IReadOnlyDictionary<string, string> MoveActions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["forward"] = "MovementForward",
        ["back"] = "MovementBackup",
        ["turnleft"] = "MovementTurnLeft",
        ["turnright"] = "MovementTurnRight",
        ["strafeleft"] = "MovementStrafeLeft",
        ["straferight"] = "MovementStrafeRight",
        ["jump"] = "MovementJump",
        ["stop"] = "MovementStop",
        ["walk"] = "MovementWalkMode",
        ["runlock"] = "MovementRunLock",
    };

    /// <summary>Moves that toggle something with a tap; the rest default to a longer hold.</summary>
    private static readonly HashSet<string> TapMoves = new(StringComparer.OrdinalIgnoreCase) { "stop", "runlock" };

    private const int DefaultMoveHoldMs = 1000;

    /// <summary>How long each key down lasts unless renewed: what the key keeps doing if rectl dies.</summary>
    public const int MoveLeaseMs = 1000;

    /// <summary>How often a held key's lease is renewed, well inside the lease.</summary>
    private const int MoveRenewMs = 400;

    internal const int MovePollMs = 100;

    /// <summary>Ends a turn this close to the wanted heading.</summary>
    public const double TurnToleranceDegrees = 5;

    /// <summary>Gives up on --meters when the character moves less than this in <see cref="StuckMs"/>.</summary>
    public const double StuckMeters = 0.5;

    public const int StuckMs = 2000;

    private const int DefaultMoveTimeoutMs = 30000;

    /// <summary>Time to let the character come to rest before reading where it ended up.</summary>
    internal const int MoveSettleMs = 400;

    /// <summary>Meters per landblock: landblock coordinates step 192 m.</summary>
    private const double LandblockMeters = 192;

    /// <summary>go to: stuck when running moves the character under <see cref="StuckMeters"/> in this long.</summary>
    private const int DefaultGoToStuckMs = 3000;

    /// <summary>go to: how long each point may take.</summary>
    private const int DefaultGoToTimeoutMs = 60000;

    /// <summary>go to runs while the target is within this many degrees of the heading, and turns in place past it.</summary>
    public const double RunMaxOffDegrees = 30;

    /// <summary>The same within <see cref="CloseMeters"/> of the last point, so it doesn't circle it.</summary>
    internal const double CloseRunMaxOffDegrees = 15;

    internal const double CloseMeters = 8;

    /// <summary>go to steers while running once the target is this far off the heading.</summary>
    internal const double SteerDegrees = 4;

    /// <summary>
    /// Run speed and turn rate go to assumes until it has measured them: Valdor ran 11.5 m in 1 s and turned about 130
    /// degrees a second.  They only size the last key leases, so a wrong guess costs an extra step, not a miss.
    /// </summary>
    internal const double AssumedRunSpeed = 0.0115;   // meters a ms

    internal const double AssumedTurnRate = 0.13;     // degrees a ms

    /// <summary>Shortest key press go to sends: a tap.</summary>
    internal const int MinLeaseMs = 50;

    /// <summary>Speed and turn rate are measured only after the key has been down this long (past the speed-up).</summary>
    internal const int MeasureAfterMs = 300;

    private volatile bool _moveCancelled;

    private int Go(BridgeInstance instance, Arguments parsed)
    {
        if (parsed.Positionals.Count == 0)
        {
            this._err.WriteLine($"go needs a move: {string.Join(", ", MoveActions.Keys)}, turn <degrees>, face <heading> or to <ew> <ns>, or trip <to>");
            return ExitUsage;
        }

        var first = parsed.Positionals[0].ToLowerInvariant();
        if (first == "trip")
            return this.GoTrip(instance, parsed);
        if ((parsed.Has("mesh") || parsed.Has("plan-only")) && (first != "to" || !parsed.Has("mesh")))
        {
            this._err.WriteLine("--mesh and --plan-only go with go to, e.g. rectl go to 42.1 -33.7 --mesh");
            return ExitUsage;
        }

        // A plan-only walk presses no keys, so it needs no keymap.
        var planOnly = first == "to" && parsed.Has("plan-only");
        var path = parsed.Get("keymap") ?? DefaultKeymapPath();
        if (!planOnly && !File.Exists(path))
        {
            this._err.WriteLine($"No keymap at {path}.  Use --keymap <path>");
            return ExitFailed;
        }
        var lines = planOnly ? Array.Empty<string>() : File.ReadAllLines(path);

        string KeyFor(string action)
        {
            var key = Keymap.FindKey(lines, action, "MovementCommands");
            if (key == null)
                this._err.WriteLine($"{path} binds no plain keyboard key to {action}");
            return key;
        }

        if (first == "to")
        {
            try
            {
                // Of several places of that name, or ways into its dungeon, the one nearest the character.
                if (parsed.Positionals.Any(IsPlace) && !parsed.Has("near"))
                {
                    using var client = Connect(instance, DefaultWaitTimeoutMs);
                    if (this.TryReadPose(client, out var here, out _) && (here.Landcell & 0xFFFF) < 0x100)
                    {
                        var nav = new WorldPoint(here.WorldX, here.WorldY).ToNav();
                        parsed.Set("near", string.Create(CultureInfo.InvariantCulture, $"{nav.Ew:F5},{nav.Ns:F5}"));
                    }
                }

                this.ExpandGoToPlace(parsed);
            }
            catch (Exception e) when (e is PlaceSearchException or NavDataException)
            {
                this._err.WriteLine(e.Message);
                return e is NavDataException ? ExitNoData : ExitFailed;
            }

            var coords = parsed.Positionals.Skip(1).ToList();
            var points = new List<(double Ew, double Ns)>();
            for (var i = 0; i + 1 < coords.Count; i += 2)
            {
                if (!double.TryParse(coords[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var ew)
                    || !double.TryParse(coords[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var ns))
                    break;
                points.Add((ew, ns));
            }
            if (coords.Count == 0 || coords.Count % 2 != 0 || points.Count * 2 != coords.Count)
            {
                this._err.WriteLine("go to takes pairs of nav coordinates, east and north positive, e.g. rectl go to 42.1 -33.7 42.15 -33.72");
                return ExitUsage;
            }

            if (!this.TryParseGoToTuning(parsed, out var radius, out var stuckMs))
                return ExitUsage;

            var forward = planOnly ? "" : KeyFor(MoveActions["forward"]);
            var turnLeft = planOnly ? "" : KeyFor(MoveActions["turnleft"]);
            var turnRight = planOnly ? "" : KeyFor(MoveActions["turnright"]);
            if (forward == null || turnLeft == null || turnRight == null)
                return ExitFailed;
            if (parsed.Has("mesh"))
                return this.WithMoveCancel(() => this.GoToMesh(instance, parsed, points, radius, stuckMs, forward, turnLeft, turnRight));
            var pointTimeoutMs = parsed.GetInt("timeout") ?? DefaultGoToTimeoutMs;
            return this.WithMoveCancel(() => this.GoTo(instance, points, radius, stuckMs, pointTimeoutMs, forward, turnLeft, turnRight));
        }

        var timeoutMs = parsed.GetInt("timeout") ?? DefaultMoveTimeoutMs;

        if (first is "turn" or "face")
        {
            if (parsed.Positionals.Count != 2 || !double.TryParse(parsed.Positionals[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var degrees)
                || (first == "turn" && Math.Abs(degrees) > 360) || (first == "face" && (degrees < 0 || degrees >= 360)))
            {
                this._err.WriteLine(first == "turn"
                    ? "go turn takes degrees from -360 to 360, positive to the right, e.g. rectl go turn -45"
                    : "go face takes a heading from 0 to 359 (0 north, 90 east), e.g. rectl go face 90");
                return ExitUsage;
            }

            var left = KeyFor(MoveActions["turnleft"]);
            var right = KeyFor(MoveActions["turnright"]);
            if (left == null || right == null)
                return ExitFailed;
            return this.WithMoveCancel(() => this.Turn(instance, first == "face" ? null : degrees, first == "face" ? degrees : null, left, right, timeoutMs));
        }

        if (parsed.Get("meters") is { } metersText)
        {
            if (parsed.Positionals.Count != 1 || first is not ("forward" or "back" or "strafeleft" or "straferight"))
            {
                this._err.WriteLine("--meters goes with one of forward, back, strafeleft or straferight, e.g. rectl go forward --meters 5");
                return ExitUsage;
            }
            if (!double.TryParse(metersText, NumberStyles.Float, CultureInfo.InvariantCulture, out var meters) || meters <= 0 || meters > 500)
            {
                this._err.WriteLine($"--meters takes a distance from 0 to 500, not '{metersText}'");
                return ExitUsage;
            }

            var action = MoveActions[first];
            var key = KeyFor(action);
            if (key == null)
                return ExitFailed;
            return this.WithMoveCancel(() => this.MoveDistance(instance, first, action, key, meters, timeoutMs));
        }

        var presses = new List<(string Move, string Action, string Key, int HoldMs)>();
        foreach (var positional in parsed.Positionals)
        {
            var parts = positional.Split(':');
            if (parts.Length > 2 || !MoveActions.TryGetValue(parts[0], out var action))
            {
                this._err.WriteLine($"Unknown move '{positional}'.  Moves: {string.Join(", ", MoveActions.Keys)}, each optionally :ms, e.g. forward:2000 turnright:400");
                return ExitUsage;
            }

            int holdMs;
            if (parts.Length == 2)
            {
                if (!int.TryParse(parts[1], out holdMs) || holdMs < 0 || holdMs > timeoutMs)
                {
                    this._err.WriteLine($"Hold time in '{positional}' must be 0 to {timeoutMs} ms (--timeout raises the limit)");
                    return ExitUsage;
                }
            }
            else
            {
                holdMs = parsed.GetInt("hold") ?? (TapMoves.Contains(parts[0]) ? DefaultKeyHoldMs : DefaultMoveHoldMs);
            }

            var key = KeyFor(action);
            if (key == null)
                return ExitFailed;
            if (presses.Any(p => p.Key == key))
            {
                this._err.WriteLine($"{parts[0]} is given twice");
                return ExitUsage;
            }
            presses.Add((parts[0].ToLowerInvariant(), action, key, holdMs));
        }

        return this.WithMoveCancel(() => this.HoldMoves(instance, presses));
    }

    /// <summary>--radius and --stuck of go to and go trip.</summary>
    private bool TryParseGoToTuning(Arguments parsed, out double radius, out int stuckMs)
    {
        radius = 1.5;
        stuckMs = parsed.GetInt("stuck") ?? DefaultGoToStuckMs;
        if (parsed.Get("radius") is { } radiusText
            && (!double.TryParse(radiusText, NumberStyles.Float, CultureInfo.InvariantCulture, out radius) || radius < 0.3 || radius > 50))
        {
            this._err.WriteLine($"--radius takes meters from 0.3 to 50, not '{radiusText}'");
            return false;
        }

        if (stuckMs < 500)
        {
            this._err.WriteLine("--stuck takes at least 500 ms");
            return false;
        }

        return true;
    }

    /// <summary>Runs a move with Ctrl+C turned into a clean stop (keys let go) rather than killing rectl mid-hold.</summary>
    private int WithMoveCancel(Func<int> move)
    {
        this._moveCancelled = false;
        ConsoleCancelEventHandler handler = (_, e) =>
        {
            e.Cancel = true;
            this._moveCancelled = true;
        };
        Console.CancelKeyPress += handler;
        try
        {
            return move();
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }

    /// <summary>
    /// Holds every key for its own time, all starting together, renewing the leases of keys held past
    /// <see cref="MoveLeaseMs"/>.  The last lease of each key ends at its hold time, so the plugin lets go on time.
    /// </summary>
    private int HoldMoves(BridgeInstance instance, List<(string Move, string Action, string Key, int HoldMs)> presses)
    {
        using var client = Connect(instance, DefaultWaitTimeoutMs);
        var held = new List<string>();
        try
        {
            var clock = Stopwatch.StartNew();
            var pending = new List<(string Key, int HoldMs)>();
            foreach (var press in presses)
            {
                var response = this.SendKey(client, press.Key, Math.Min(press.HoldMs, MoveLeaseMs));
                if (response != null)
                    return this.Report(response);
                held.Add(press.Key);
                if (press.HoldMs > MoveLeaseMs)
                    pending.Add((press.Key, press.HoldMs));
            }

            while (pending.Count > 0)
            {
                if (this._moveCancelled)
                    return this.Cancelled();
                Thread.Sleep(MoveRenewMs);
                var now = (int)clock.ElapsedMilliseconds;
                for (var i = pending.Count - 1; i >= 0; i--)
                {
                    var remaining = pending[i].HoldMs - now;
                    if (remaining > 0)
                    {
                        var response = this.SendKey(client, pending[i].Key, Math.Min(remaining, MoveLeaseMs));
                        if (response != null)
                            return this.Report(response);
                    }
                    if (remaining <= MoveLeaseMs)
                        pending.RemoveAt(i);
                }
            }

            var longest = presses.Max(p => p.HoldMs);
            var left = longest - (int)clock.ElapsedMilliseconds;
            if (left > 0)
                Thread.Sleep(left);
            Thread.Sleep(KeyReleaseSettleMs);
            held.Clear();

            this.WriteJson(new JsonObject
            {
                ["presses"] = new JsonArray(presses.Select(p => (JsonNode)new JsonObject
                {
                    ["move"] = p.Move,
                    ["action"] = p.Action,
                    ["key"] = p.Key,
                    ["holdMs"] = p.HoldMs,
                }).ToArray()),
            });
            return ExitOk;
        }
        finally
        {
            ReleaseKeys(client, held);
        }
    }

    /// <summary>
    /// Turns by <paramref name="byDegrees"/> (positive right) or to <paramref name="toHeading"/>, holding a turn key
    /// and watching the heading.  Lets go a little early, by how far the character turns in a poll, then nudges
    /// back and forth with short taps until it's within <see cref="TurnToleranceDegrees"/>.
    /// </summary>
    private int Turn(BridgeInstance instance, double? byDegrees, double? toHeading, string leftKey, string rightKey, int timeoutMs)
    {
        using var client = Connect(instance, DefaultWaitTimeoutMs);
        var held = new List<string>();
        try
        {
            if (!this.TryReadPose(client, out var start, out var failed))
                return failed;

            var wanted = byDegrees ?? SignedAngle(toHeading.Value - start.Heading);
            var turned = 0.0;
            var last = start.Heading;
            var clock = Stopwatch.StartNew();
            var rate = 0.0;  // degrees a millisecond, measured while turning

            void Track(double heading)
            {
                turned += SignedAngle(heading - last);
                last = heading;
            }

            while (Math.Abs(wanted - turned) > TurnToleranceDegrees)
            {
                if (this._moveCancelled)
                    return this.Cancelled();
                if (clock.ElapsedMilliseconds > timeoutMs)
                    return this.MoveFailed("timeout", start, last, turned, wanted);

                var key = wanted - turned > 0 ? rightKey : leftKey;
                var sign = Math.Sign(wanted - turned);
                var response = this.SendKey(client, key, MoveLeaseMs);
                if (response != null)
                    return this.Report(response);
                held.Add(key);

                var heldFor = Stopwatch.StartNew();
                var lastRenew = 0L;
                var lastTurned = turned;
                while (true)
                {
                    if (this._moveCancelled)
                        return this.Cancelled();
                    Thread.Sleep(MovePollMs);
                    if (!this.TryReadPose(client, out var pose, out failed))
                        return failed;
                    Track(pose.Heading);

                    var step = Math.Abs(turned - lastTurned);
                    lastTurned = turned;
                    if (heldFor.ElapsedMilliseconds > MovePollMs * 2)
                        rate = Math.Max(rate, step / MovePollMs);

                    var left = (wanted - turned) * sign;
                    if (left <= rate * MovePollMs + TurnToleranceDegrees / 2 || clock.ElapsedMilliseconds > timeoutMs)
                        break;
                    if (heldFor.ElapsedMilliseconds - lastRenew >= MoveRenewMs)
                    {
                        lastRenew = heldFor.ElapsedMilliseconds;
                        response = this.SendKey(client, key, MoveLeaseMs);
                        if (response != null)
                            return this.Report(response);
                    }
                }

                ReleaseKeys(client, held);
                held.Clear();
                Thread.Sleep(MoveSettleMs);
                if (!this.TryReadPose(client, out var rest, out failed))
                    return failed;
                Track(rest.Heading);
            }

            this.WriteJson(new JsonObject
            {
                ["startHeading"] = Math.Round(start.Heading, 1),
                ["endHeading"] = Math.Round(last, 1),
                ["turned"] = Math.Round(turned, 1),
                ["wanted"] = Math.Round(wanted, 1),
            });
            return ExitOk;
        }
        finally
        {
            ReleaseKeys(client, held);
        }
    }

    /// <summary>
    /// Holds one move key until the character is <paramref name="meters"/> from where it started, letting go early by
    /// how far it goes in a poll.  Gives up (exit 1, stuck) if it moves less than <see cref="StuckMeters"/> in
    /// <see cref="StuckMs"/>.
    /// </summary>
    private int MoveDistance(BridgeInstance instance, string move, string action, string key, double meters, int timeoutMs)
    {
        using var client = Connect(instance, DefaultWaitTimeoutMs);
        var held = new List<string>();
        try
        {
            if (!this.TryReadPose(client, out var start, out var failed))
                return failed;

            var response = this.SendKey(client, key, MoveLeaseMs);
            if (response != null)
                return this.Report(response);
            held.Add(key);

            var clock = Stopwatch.StartNew();
            var lastRenew = 0L;
            var lastDistance = 0.0;
            var speed = 0.0;  // meters a millisecond
            var anchorDistance = 0.0;
            var anchorAt = 0L;
            string outcome = null;
            while (true)
            {
                if (this._moveCancelled)
                    return this.Cancelled();
                Thread.Sleep(MovePollMs);
                if (!this.TryReadPose(client, out var pose, out failed))
                    return failed;

                var distance = start.DistanceTo(pose);
                if (clock.ElapsedMilliseconds > MovePollMs * 3)
                    speed = Math.Max(speed, (distance - lastDistance) / MovePollMs);
                lastDistance = distance;

                if (distance >= meters - speed * MovePollMs)
                    break;
                if (distance - anchorDistance >= StuckMeters)
                {
                    anchorDistance = distance;
                    anchorAt = clock.ElapsedMilliseconds;
                }
                else if (clock.ElapsedMilliseconds - anchorAt > StuckMs)
                {
                    outcome = "stuck";
                    break;
                }
                if (clock.ElapsedMilliseconds > timeoutMs)
                {
                    outcome = "timeout";
                    break;
                }

                if (clock.ElapsedMilliseconds - lastRenew >= MoveRenewMs)
                {
                    lastRenew = clock.ElapsedMilliseconds;
                    response = this.SendKey(client, key, MoveLeaseMs);
                    if (response != null)
                        return this.Report(response);
                }
            }

            ReleaseKeys(client, held);
            held.Clear();
            Thread.Sleep(MoveSettleMs);
            if (!this.TryReadPose(client, out var end, out failed))
                return failed;

            var result = new JsonObject
            {
                ["move"] = move,
                ["action"] = action,
                ["key"] = key,
                ["meters"] = meters,
                ["moved"] = Math.Round(start.DistanceTo(end), 2),
                ["start"] = start.ToJson(),
                ["end"] = end.ToJson(),
            };
            if (outcome != null)
                result[outcome] = true;
            this.WriteJson(result);
            if (outcome != null)
                this._err.WriteLine(outcome == "stuck"
                    ? $"Stuck: moved under {StuckMeters} m in {StuckMs / 1000.0:0.#} s"
                    : $"Timed out after {timeoutMs} ms");
            return outcome == null ? ExitOk : ExitFailed;
        }
        finally
        {
            ReleaseKeys(client, held);
        }
    }

    /// <summary>
    /// Runs to each nav coordinate in turn over one bridge connection, reading the pose every
    /// <see cref="MovePollMs"/>.  Each poll it decides which keys it wants down and presses them for a lease sized to
    /// what's left: a turn for the degrees still off (at the measured turn rate), forward for the meters left to the last
    /// point (at the measured speed).  The plugin lets go when the lease ends, so the stop lands between polls rather
    /// than on the next one.  It steers while running when the target is within <see cref="RunMaxOffDegrees"/> and
    /// turns in place past that; it runs through the points before the last without stopping.
    /// </summary>
    private int GoTo(BridgeInstance instance, List<(double Ew, double Ns)> points, double radius, int stuckMs, int pointTimeoutMs,
        string forward, string turnLeft, string turnRight)
    {
        using var client = Connect(instance, DefaultWaitTimeoutMs);
        var clock = Stopwatch.StartNew();
        var steerer = new KeySteerer(new BridgeKeys(client), forward, turnLeft, turnRight, clock);
        var poses = new BridgePoses(this, client);
        var results = new List<JsonNode>();
        string outcome = null;

        try
        {
            if (!poses.TryRead(out var start, out var failed))
                return failed;
            var pose = start;
            var poseAt = clock.ElapsedMilliseconds;

            for (var i = 0; i < points.Count && outcome == null; i++)
            {
                var last = i == points.Count - 1;
                var target = new WorldPoint(NavToWorld(points[i].Ew), NavToWorld(points[i].Ns));
                var deadline = clock.ElapsedMilliseconds + pointTimeoutMs;
                var stuck = new StuckWatch(StuckMeters, stuckMs);
                double distance;

                while (true)
                {
                    if (this._moveCancelled)
                        return this.Cancelled();

                    var step = steerer.Step(pose, target, last, radius, deadline);
                    distance = step.Distance;
                    if (step.Kind == SteerKind.Arrived)
                        break;
                    if (step.Kind == SteerKind.Settle)
                    {
                        Thread.Sleep(MoveSettleMs);
                        if (!poses.TryRead(out pose, out failed))
                            return failed;
                        poseAt = clock.ElapsedMilliseconds;
                        continue;
                    }
                    if (step.Kind == SteerKind.Timeout)
                    {
                        outcome = "timeout";
                        break;
                    }
                    if (step.Kind == SteerKind.Refused)
                        return this.Report(step.Refusal);

                    // Stuck: running, but under StuckMeters in stuckMs.
                    if (stuck.Update(pose, step.At, step.WantRun, step.ForwardStarted))
                    {
                        outcome = "stuck";
                        break;
                    }

                    Thread.Sleep(MovePollMs);
                    var before = pose;
                    var beforeAt = poseAt;
                    if (!poses.TryRead(out pose, out failed))
                        return failed;
                    poseAt = clock.ElapsedMilliseconds;
                    steerer.Observe(before, beforeAt, pose, poseAt);
                }

                results.Add(new JsonObject
                {
                    ["ew"] = points[i].Ew,
                    ["ns"] = points[i].Ns,
                    ["distance"] = Math.Round(distance, 2),
                    ["outcome"] = outcome ?? (last ? "arrived" : "passed"),
                });
                if (outcome != null)
                    this._err.WriteLine(outcome == "stuck"
                        ? $"Stuck {distance:0.0} m from point {i + 1} of {points.Count}: moved under {StuckMeters} m in {stuckMs / 1000.0:0.#} s"
                        : $"Timed out {distance:0.0} m from point {i + 1} of {points.Count} after {pointTimeoutMs} ms");
            }

            steerer.ReleaseAll();

            var result = new JsonObject
            {
                ["arrived"] = outcome == null,
                ["points"] = new JsonArray(results.ToArray()),
                ["start"] = NavJson(start),
                ["end"] = NavJson(pose),
                ["ms"] = clock.ElapsedMilliseconds,
            };
            if (steerer.Speed != null)
                result["speed"] = Math.Round(steerer.Speed.Value * 1000, 2);
            if (outcome != null)
                result[outcome] = true;
            this.WriteJson(result);
            return outcome == null ? ExitOk : ExitFailed;
        }
        finally
        {
            steerer.ReleaseAll();
        }
    }

    /// <summary>A nav coordinate (ew or ns) as world meters, the way <see cref="Pose.WorldX"/> counts them.</summary>
    public static double NavToWorld(double nav) => nav * 240 + 84 + 127 * LandblockMeters;

    /// <summary>A world meter (<see cref="Pose.WorldX"/> or WorldY) as a nav coordinate.</summary>
    public static double WorldToNav(double world) => (world - 84 - 127 * LandblockMeters) / 240;

    internal static JsonObject NavJson(Pose pose)
    {
        var json = pose.ToJson();
        json["ew"] = Math.Round(WorldToNav(pose.WorldX), 5);
        json["ns"] = Math.Round(WorldToNav(pose.WorldY), 5);
        return json;
    }

    /// <summary>Presses a key for a lease.  Returns the response if the plugin refused, else null.</summary>
    internal JsonObject SendKey(BridgeClient client, string key, int holdMs)
    {
        var response = client.Send("key", new Dictionary<string, JsonNode> { ["key"] = key, ["holdMs"] = holdMs });
        return IsOk(response) ? null : response;
    }

    /// <summary>Lets go of keys now, best effort: the plugin's lease lets go of them anyway.</summary>
    internal static void ReleaseKeys(BridgeClient client, IEnumerable<string> keys)
    {
        foreach (var key in keys.ToList())
        {
            try
            {
                client.Send("key", new Dictionary<string, JsonNode> { ["key"] = key, ["release"] = true });
            }
            catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException)
            {
            }
        }
    }

    private int Cancelled()
    {
        this._err.WriteLine("Cancelled; keys let go");
        return ExitFailed;
    }

    private int MoveFailed(string outcome, Pose start, double heading, double turned, double wanted)
    {
        this.WriteJson(new JsonObject
        {
            ["startHeading"] = Math.Round(start.Heading, 1),
            ["endHeading"] = Math.Round(heading, 1),
            ["turned"] = Math.Round(turned, 1),
            ["wanted"] = Math.Round(wanted, 1),
            [outcome] = true,
        });
        this._err.WriteLine($"Turn {outcome}");
        return ExitFailed;
    }

    internal bool TryReadPose(BridgeClient client, out Pose pose, out int exit) => this.TryReadPose(client, out pose, out exit, out _);

    /// <summary>The same, with the health the state reports (null when it says none).</summary>
    private bool TryReadPose(BridgeClient client, out Pose pose, out int exit, out int? health)
    {
        health = null;
        pose = null;
        exit = ExitOk;
        var response = client.Send("state");
        if (!IsOk(response))
        {
            exit = this.Report(response);
            return false;
        }

        var location = response["result"]?["location"];
        if (location == null)
        {
            this._err.WriteLine("state has no location (not logged in?)");
            exit = ExitFailed;
            return false;
        }

        pose = new Pose(
            (uint)location["landcell"].GetValue<long>(),
            location["x"].GetValue<double>(),
            location["y"].GetValue<double>(),
            location["z"].GetValue<double>(),
            location["heading"].GetValue<double>());
        health = response["result"]["vitals"]?["health"]?.GetValue<int>();
        return true;
    }

    /// <summary>An angle as -180..180.</summary>
    public static double SignedAngle(double degrees)
    {
        var a = degrees % 360;
        if (a > 180)
            a -= 360;
        else if (a <= -180)
            a += 360;
        return a;
    }

    /// <summary>Where the character is: landcell, its local x/y/z (meters), and heading (degrees, 0 north, clockwise).</summary>
    public sealed class Pose
    {
        public Pose(uint landcell, double x, double y, double z, double heading)
        {
            this.Landcell = landcell;
            this.X = x;
            this.Y = y;
            this.Z = z;
            this.Heading = heading;
        }

        public uint Landcell { get; }
        public double X { get; }
        public double Y { get; }
        public double Z { get; }
        public double Heading { get; }

        /// <summary>East-west and north-south meters across landblocks: each landblock is 192 m.</summary>
        public double WorldX => ((this.Landcell >> 24) & 0xFF) * LandblockMeters + this.X;

        public double WorldY => ((this.Landcell >> 16) & 0xFF) * LandblockMeters + this.Y;

        /// <summary>Flat distance, ignoring height.</summary>
        public double DistanceTo(Pose other) => Math.Sqrt(Math.Pow(other.WorldX - this.WorldX, 2) + Math.Pow(other.WorldY - this.WorldY, 2));

        public JsonObject ToJson() => new()
        {
            ["landcell"] = $"{this.Landcell:X8}",
            ["x"] = Math.Round(this.X, 2),
            ["y"] = Math.Round(this.Y, 2),
            ["z"] = Math.Round(this.Z, 2),
            ["heading"] = Math.Round(this.Heading, 1),
        };
    }
}
