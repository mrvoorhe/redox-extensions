#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;

using RedoxExtensions.Nav;
using RedoxExtensions.Nav.Trips;

namespace RedoxExtensions.AgentCli;

/// <summary>rectl go trip: plans the way from where the character stands and drives it once (Plan-TripPlanner §9).</summary>
public partial class Cli
{
    private const string TripUsage =
        "Usage: rectl -c <Char> go trip <to> [--plan-only] [--stop-vt] [--profile <file>] [--avoid <name|id>] [--no-...]";

    private int GoTrip(BridgeInstance instance, Arguments parsed)
    {
        if (parsed.Positionals.Count != 2)
        {
            this._err.WriteLine(TripUsage + "  (quote a name with spaces: \"place:Arwic Mines\")");
            return ExitUsage;
        }

        if (new[] { "z", "goal-cell", "into-portal", "mesh" }.FirstOrDefault(parsed.Has) is { } extra)
        {
            this._err.WriteLine($"--{extra} doesn't go with go trip");
            return ExitUsage;
        }

        var planOnly = parsed.Has("plan-only");
        var format = (parsed.Get("format") ?? "json").ToLowerInvariant();
        if (format is not ("json" or "text"))
            throw new ArgumentException("--format must be json or text");
        if (!this.TryParseGoToTuning(parsed, out var radius, out var stuckMs))
            return ExitUsage;
        if (!this.TryParseMeshOptions(parsed, radius, stuckMs, out var walk, out var error))
        {
            this._err.WriteLine(error);
            return ExitUsage;
        }

        TripProfile? given = ReadProfileOption(parsed);
        string? forward = "", turnLeft = "", turnRight = "";
        if (!planOnly)
        {
            var path = parsed.Get("keymap") ?? DefaultKeymapPath();
            if (!File.Exists(path))
            {
                this._err.WriteLine($"No keymap at {path}.  Use --keymap <path>");
                return ExitFailed;
            }

            var lines = File.ReadAllLines(path);
            forward = Keymap.FindKey(lines, MoveActions["forward"], "MovementCommands");
            turnLeft = Keymap.FindKey(lines, MoveActions["turnleft"], "MovementCommands");
            turnRight = Keymap.FindKey(lines, MoveActions["turnright"], "MovementCommands");
            if (forward == null || turnLeft == null || turnRight == null)
            {
                this._err.WriteLine($"{path} binds no plain keyboard key to forward, turn left or turn right");
                return ExitFailed;
            }
        }

        try
        {
            using var planning = this.OpenTripPlanning(parsed);
            var to = this.TripEndOf(parsed, parsed.Positionals[1], true, planning.Data, planning.Set, planning.Walker, NearOption(parsed));
            var data = planning.Data;
            using var client = Connect(instance, DefaultWaitTimeoutMs);
            TripProfile Profile() => given ?? TripProfile.Parse(ReadTravelProfile(client, data.Atlas).ToJsonString());
            var game = new TripBridge(this, client, data.Atlas, Profile);
            var plans = new TripPlans(planning.Walker, planning.Walker.Resolve, planning.Set, to.Goal!,
                p => TripRulesOf(parsed, p), planOnly ? parsed.GetInt("options") ?? 3 : 1, driving: true);

            if (planOnly)
            {
                if (!game.TryRead(out var pose, out var exit))
                    return exit;
                var profile = Profile();
                var from = new TripEnd(PoseTripPos(pose), null, "where " + instance.Character + " stands");
                var answer = plans.Plan(from.At, new Dictionary<string, string>(), profile);
                return this.WriteTripAnswer(planning, profile, from, to, answer, format);
            }

            var clock = Stopwatch.StartNew();
            var steerer = new KeySteerer(new BridgeKeys(client), forward!, turnLeft!, turnRight!, clock);
            var walkClock = new RealWalkClock(clock);
            var location = planning.Location;
            MeshWalker Walker(IPoseSource poses, MeshWalkOptions options, Func<bool> cancelled) =>
                new(data, data.CreatePlanner(), poses, steerer, walkClock, options, cancelled, new BridgeWorld(client), game,
                    LearnedLogFor(location, data.SetId));

            return this.WithMoveCancel(() =>
            {
                TripRunResult result;
                try
                {
                    result = new TripRunner(game, plans, Walker, walkClock, walk, parsed.Has("stop-vt"), this._err.WriteLine,
                        () => this._moveCancelled).Run();
                }
                finally
                {
                    steerer.ReleaseAll();
                }

                if (!planning.Dats)
                    result.Warnings.Add("no AC client dats (--ac <dir>): dungeon walk lengths are guesses, and dungeon ends may not be walkable");
                var json = result.ToJson();
                json["to"] = TripGoalJson(planning.Walker, to.Goal!);
                this.WriteJson(json);
                return result.Outcome == "arrived" ? ExitOk : ExitFailed;
            });
        }
        catch (NavDataException e)
        {
            this._err.WriteLine(e.Message);
            return ExitNoData;
        }
        catch (Exception e) when (e is PlaceSearchException or TravelProfileException or FormatException)
        {
            this._err.WriteLine(e.Message);
            return ExitFailed;
        }
    }
}
