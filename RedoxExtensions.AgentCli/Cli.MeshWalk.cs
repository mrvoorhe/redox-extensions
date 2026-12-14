using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli;

/// <summary>
/// rectl go to ... --mesh: walks on the RynthNav navmesh.  Plans from the real pose, follows the corners with the same
/// key steering as the plain go to (see <see cref="MeshWalker"/>), and falls back to a straight walk where there's
/// no mesh.  Plan-MeshWalking.md in the mono repo is the spec.
/// </summary>
public partial class Cli
{
    private bool TryParseMeshOptions(Arguments parsed, double radius, int stuckMs, out MeshWalkOptions options, out string error)
    {
        options = null;
        error = null;
        string problem = null;

        double ParseDouble(string name, double min, double max, out bool bad)
        {
            bad = false;
            var text = parsed.Get(name);
            if (text == null)
                return double.NaN;
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
            {
                problem = $"--{name} takes a number from {min} to {max}, not '{text}'";
                bad = true;
            }
            return value;
        }

        var goalZ = ParseDouble("z", -1000, 1000, out var bad);
        var wall = ParseDouble("wall", 0, 10, out var badWall);
        if (bad || badWall)
        {
            error = problem;
            return false;
        }

        var portals = (parsed.Get("portals") ?? "avoid").ToLowerInvariant() switch
        {
            "avoid" => (PortalPolicy?)PortalPolicy.Avoid,
            "off" => PortalPolicy.Off,
            "strict" => PortalPolicy.Strict,
            _ => null,
        };
        if (portals == null)
        {
            error = "--portals takes avoid, off or strict";
            return false;
        }

        var fallback = (parsed.Get("fallback") ?? "straight").ToLowerInvariant();
        if (fallback is not ("straight" or "none"))
        {
            error = "--fallback takes straight or none";
            return false;
        }

        var portalUse = (parsed.Get("portal-use") ?? "auto").ToLowerInvariant() switch
        {
            "auto" => (PortalUse?)PortalUse.Auto,
            "first" => PortalUse.First,
            "never" => PortalUse.Never,
            _ => null,
        };
        if (portalUse == null)
        {
            error = "--portal-use takes auto, first or never";
            return false;
        }

        var obstacles = (parsed.Get("obstacles") ?? "Npc").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(c => c.ToLowerInvariant() switch { "npc" => "Npc", "monster" => "Monster", _ => c }).Distinct().ToList();
        if (obstacles.FirstOrDefault(c => c is not ("Npc" or "Monster")) is { } unknown)
        {
            error = $"--obstacles takes Npc and/or Monster (comma separated; \"\" for none), not '{unknown}'";
            return false;
        }

        var doors = (parsed.Get("doors") ?? "on").ToLowerInvariant();
        if (doors is not ("on" or "off"))
        {
            error = "--doors takes on or off";
            return false;
        }

        if (parsed.GetInt("replans") is < 0)
        {
            error = "--replans takes 0 or more";
            return false;
        }

        uint? goalCell = null;
        if (parsed.Get("goal-cell") is { } cellText)
        {
            if (!uint.TryParse(cellText.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? cellText.Substring(2) : cellText,
                    NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var cell) || (cell & 0xFFFF) < 0x100)
            {
                error = $"--goal-cell takes an indoor landcell in hex (cell 0100 or more), not '{cellText}'";
                return false;
            }

            goalCell = cell;
        }

        var timeoutMs = parsed.GetInt("timeout") ?? 0;
        if (timeoutMs < 0)
        {
            error = "--timeout takes 0 (automatic) or milliseconds per leg";
            return false;
        }

        options = new MeshWalkOptions
        {
            Radius = radius,
            LegTimeoutMs = timeoutMs,
            FallbackStuckMs = stuckMs,
            FallbackStraight = fallback == "straight",
            AllowDetour = parsed.Has("allow-detour"),
            AvoidBuildings = parsed.Has("avoid-buildings"),
            Portals = portals.Value,
            WallClearance = double.IsNaN(wall) ? new PathOptions().WallClearance : wall,
            IntoPortal = parsed.Has("into-portal"),
            PortalUse = portalUse.Value,
            Replans = parsed.GetInt("replans") ?? 4,
            Obstacles = obstacles,
            Doors = doors == "on",
            GoalZ = double.IsNaN(goalZ) ? double.NaN : goalZ * WorldPoint.MetersPerNavUnit,
            GoalCell = goalCell,
        };
        return true;
    }

    private int GoToMesh(BridgeInstance instance, Arguments parsed, List<(double Ew, double Ns)> points, double radius, int stuckMs,
        string forward, string turnLeft, string turnRight)
    {
        if (!this.TryParseMeshOptions(parsed, radius, stuckMs, out var options, out var error))
        {
            this._err.WriteLine(error);
            return ExitUsage;
        }

        var planOnly = parsed.Has("plan-only");
        NavDataLocation location;
        NavData data;
        try
        {
            data = this.NavOpen(parsed, out location);
        }
        catch (NavDataException e)
        {
            this._err.WriteLine(e.Message);
            return ExitNoData;
        }

        // Buildings and dungeons are planned from the AC client dats when they can be found (Plan-IndoorPathing 5.7);
        // without them those legs fall back as before.
        this.RegisterIndoor(parsed);
        using (data)
        {
            using var client = Connect(instance, DefaultWaitTimeoutMs);
            var clock = Stopwatch.StartNew();
            var steerer = new KeySteerer(new BridgeKeys(client), forward, turnLeft, turnRight, clock);
            MeshWalkResult Walk(MeshWalkOptions o, List<(double Ew, double Ns)> pts)
            {
                var walker = new MeshWalker(data, data.CreatePlanner(), new BridgePoses(this, client), steerer, new RealWalkClock(clock),
                    o, () => this._moveCancelled,
                    new BridgeWorld(client), new BridgeCommands(client), planOnly ? null : LearnedLogFor(location, data.SetId));
                var goals = pts.Select(p => WorldPoint.FromNav(p.Ew, p.Ns)).ToList();
                return planOnly ? walker.PlanOnly(goals) : walker.Run(goals);
            }

            JsonObject entrance = null;
            var inside = this._goToInside;
            if (inside != null)
            {
                if (!this.TryReadPose(client, out var here, out var poseExit))
                    return poseExit;
                if (Cells.Landblock(here.Landcell) != inside.Inside.Landblock)
                {
                    var into = Walk(options, points);
                    if (into.Start == null)
                        return into.BridgeExit ?? ExitFailed;
                    entrance = MeshResultJson(into, data, location, points);
                    if (planOnly || into.Outcome != "teleported" || into.Cancelled)
                    {
                        entrance["inside"] = InsideJson(inside, planOnly ? "after the portal" : "not reached: the portal walk didn't end in a teleport");
                        this.WriteJson(entrance);
                        foreach (var warning in into.Warnings)
                            this._err.WriteLine(warning);
                        if (into.Refusal != null)
                            return this.Report(into.Refusal);
                        this.ReportMeshOutcome(into, points.Count);
                        return planOnly && into.Legs.All(l => l.Outcome == "planned" && l.Plan.Status == PathStatus.Ok) ? ExitOk : ExitFailed;
                    }

                    if (!this.WaitForLandblock(client, inside.Inside.Landblock, out var landed))
                    {
                        entrance["inside"] = InsideJson(inside, landed == null ? "the bridge stopped answering after the teleport"
                            : $"the portal took you to cell {landed.Landcell:X8}, not into landblock {inside.Inside.Landblock:X4}");
                        this.WriteJson(entrance);
                        this._err.WriteLine($"{inside.Inside.Entrance.Name.Trim()} didn't take you into {inside.Name.Trim()}'s dungeon");
                        return ExitFailed;
                    }
                }

                CellPos spot;
                try
                {
                    spot = InsideSpot(inside);
                }
                catch (Exception e) when (e is PlaceSearchException or NavDataException)
                {
                    this._err.WriteLine(e.Message);
                    return e is NavDataException ? ExitNoData : ExitFailed;
                }

                var nav = spot.ToNav();
                points = new List<(double Ew, double Ns)> { (nav.Ew, nav.Ns) };
                parsed.Remove("into-portal");
                parsed.Set("goal-cell", spot.Landcell.ToString("X8"));
                parsed.Set("z", nav.ZNav.ToString("R", CultureInfo.InvariantCulture));
                if (!this.TryParseMeshOptions(parsed, radius, stuckMs, out options, out error))
                {
                    this._err.WriteLine(error);
                    return ExitUsage;
                }
            }

            var result = Walk(options, points);
            if (result.Start == null)
                return result.BridgeExit ?? ExitFailed;

            var resultJson = MeshResultJson(result, data, location, points);
            if (inside != null)
            {
                resultJson["inside"] = InsideJson(inside, null);
                resultJson["entrance"] = entrance;
            }

            this.WriteJson(resultJson);
            foreach (var warning in result.Warnings)
                this._err.WriteLine(warning);
            if (result.Refusal != null)
                return this.Report(result.Refusal);
            if (result.BridgeExit != null)
                return result.BridgeExit.Value;
            this.ReportMeshOutcome(result, points.Count);
            if (planOnly)
                return result.Legs.Count == points.Count && result.Legs.All(l => l.Outcome == "planned" && l.Plan.Status == PathStatus.Ok)
                    ? ExitOk
                    : ExitFailed;
            return result.Succeeded ? ExitOk : ExitFailed;
        }
    }

    private static JsonObject InsideJson(PlaceMatch m, string note) => new()
    {
        ["name"] = m.Name.Trim(),
        ["landblock"] = m.Inside.Landblock.ToString("X4"),
        ["cell"] = m.Inside.Landcell.ToString("X8"),
        ["entrance"] = m.Inside.Entrance.Name.Trim(),
        ["note"] = note,
    };

    /// <summary>After a teleport: polls the pose until two reads in a row are in <paramref name="landblock"/>, for up to
    /// <see cref="LandingWaitMs"/>.  False with the last pose (null when the bridge stopped answering) when it never is.</summary>
    private bool WaitForLandblock(BridgeClient client, ushort landblock, out Pose last)
    {
        last = null;
        var inside = 0;
        for (var waited = 0; waited <= LandingWaitMs; waited += LandingPollMs)
        {
            if (!this.TryReadPose(client, out var pose, out _))
                return false;
            last = pose;
            inside = Cells.Landblock(pose.Landcell) == landblock ? inside + 1 : 0;
            if (inside >= 2)
                return true;
            System.Threading.Thread.Sleep(LandingPollMs);
        }

        return false;
    }

    private const int LandingWaitMs = 15000;
    private const int LandingPollMs = 500;

    /// <summary>The learned layer's log, or null with --no-learned, useLearned false, or no mono root.</summary>
    internal static LearnedLog LearnedLogFor(NavDataLocation location, string setId = null)
    {
        var layer = location.Layers.FirstOrDefault(l => l.Name == "learned");
        return string.IsNullOrEmpty(layer?.Dir) ? null : new LearnedLog(layer.Dir, location.NavDataId ?? (string.IsNullOrEmpty(setId) ? null : setId));
    }

    private void ReportMeshOutcome(MeshWalkResult result, int pointCount)
    {
        if (result.Outcome == null || result.Outcome == "teleported" || result.PlanOnly)
            return;
        var leg = result.Legs[^1];
        var detail = leg.Outcome switch
        {
            "timeout" => " (--timeout is per leg)",
            _ => "",
        };
        this._err.WriteLine($"{leg.Outcome} {leg.Distance:0.0} m from point {result.Legs.Count} of {pointCount}{detail}"
            + (leg.Hint != null ? $"; {leg.Hint}" : ""));
    }

    private static string LowerFirst(string text) => text.Length == 0 ? text : char.ToLowerInvariant(text[0]) + text.Substring(1);

    internal static JsonObject MeshResultJson(MeshWalkResult result, NavData data, NavDataLocation location, List<(double Ew, double Ns)> points)
    {
        var json = new JsonObject
        {
            ["arrived"] = !result.PlanOnly && result.Outcome == null,
            ["points"] = new JsonArray(result.Legs.Select((l, i) => (JsonNode)new JsonObject
            {
                ["ew"] = points[i].Ew,
                ["ns"] = points[i].Ns,
                ["distance"] = Math.Round(l.Distance, 2),
                ["outcome"] = l.Outcome,
            }).ToArray()),
            ["start"] = NavJson(result.Start),
            ["end"] = NavJson(result.End),
            ["ms"] = result.Ms,
        };
        if (result.Speed != null)
            json["speed"] = Math.Round(result.Speed.Value * 1000, 2);
        if (result.PlanOnly)
            json["planOnly"] = true;
        if (result.Outcome != null)
            json[result.Outcome] = true;
        if (result.Legs.Any(l => l.PortalFellBack))
            json["portalFellBack"] = true;
        if (result.Legs.Select(l => l.Hint).FirstOrDefault(h => h != null) is { } hint)
            json["hint"] = hint;
        if (result.Warnings.Count > 0)
            json["warnings"] = new JsonArray(result.Warnings.Select(w => (JsonNode)JsonValue.Create(w)).ToArray());
        json["mesh"] = new JsonObject
        {
            ["navdata"] = new JsonObject
            {
                ["dir"] = location.Dir,
                ["setId"] = data.SetId,
                ["navDataId"] = location.NavDataId,
                ["layers"] = new JsonArray(location.Layers.Select(l => (JsonNode)JsonValue.Create(l.Name)!).ToArray()),
            },
            ["legs"] = new JsonArray(result.Legs.Select((l, i) => (JsonNode)MeshLegJson(l, points[i])).ToArray()),
        };
        return json;
    }

    private static JsonObject MeshLegJson(MeshLegReport leg, (double Ew, double Ns) to)
    {
        var plan = leg.Plan;
        var json = new JsonObject
        {
            ["to"] = new JsonArray(to.Ew, to.Ns),
            ["status"] = plan == null ? null : LowerFirst(plan.Status.ToString()),
            ["mode"] = plan?.Mode,
            ["corners"] = new JsonArray(leg.Corners.Select(c => (JsonNode)CornerJson(c)).ToArray()),
            ["length"] = plan == null ? null : J(plan.Length2D, 1),
            ["straight"] = plan == null ? null : J(plan.StraightDistance, 1),
            ["portalsAvoided"] = plan?.PortalsAvoided ?? 0,
            ["gaps"] = plan?.Gaps ?? 0,
            ["cells"] = plan == null || plan.Cells.Count == 0 ? null : new JsonArray(plan.Cells.Select(c => (JsonNode)c.ToString("X8")).ToArray()),
            ["replans"] = leg.Replans,
            ["blocked"] = new JsonArray(leg.Blocked.Select(b =>
            {
                var nav = b.At.ToNav();
                return (JsonNode)new JsonObject { ["ew"] = J(nav.Ew, 5), ["ns"] = J(nav.Ns, 5), ["r"] = b.Radius, ["kind"] = b.Kind, ["why"] = b.Why };
            }).ToArray()),
            ["tries"] = leg.Tries,
            ["doorsUsed"] = leg.DoorsUsed,
            ["fallback"] = leg.Fallback,
            ["detourGuard"] = plan?.DetourGuardTripped ?? false,
            ["portalFellBack"] = leg.PortalFellBack,
            ["outcome"] = leg.Outcome,
        };
        if (leg.PortalEntry != null)
        {
            json["portalEntry"] = leg.PortalEntry;
            json["portalUses"] = leg.PortalUses;
        }

        if (!string.IsNullOrEmpty(plan?.Note))
            json["note"] = plan.Note;
        if (leg.Hint != null)
            json["hint"] = leg.Hint;
        return json;
    }
}
