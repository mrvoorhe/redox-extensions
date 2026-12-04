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

        if ((parsed.Get("portal-use") ?? "auto").ToLowerInvariant() is not ("auto" or "first" or "never"))
        {
            error = "--portal-use takes auto, first or never";
            return false;
        }

        if ((parsed.Get("doors") ?? "on").ToLowerInvariant() is not ("on" or "off"))
        {
            error = "--doors takes on or off";
            return false;
        }

        if (parsed.GetInt("replans") is < 0)
        {
            error = "--replans takes 0 or more";
            return false;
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
            Portals = portals.Value,
            WallClearance = double.IsNaN(wall) ? new PathOptions().WallClearance : wall,
            IntoPortal = parsed.Has("into-portal"),
            GoalZ = double.IsNaN(goalZ) ? double.NaN : goalZ * WorldPoint.MetersPerNavUnit,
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

        using (data)
        {
            using var client = Connect(instance, DefaultWaitTimeoutMs);
            var clock = Stopwatch.StartNew();
            var steerer = new KeySteerer(new BridgeKeys(client), forward, turnLeft, turnRight, clock);
            var walker = new MeshWalker(data, data.CreatePlanner(), new BridgePoses(this, client), steerer, new RealWalkClock(clock),
                options, () => this._moveCancelled);
            var goals = points.Select(p => WorldPoint.FromNav(p.Ew, p.Ns)).ToList();
            var result = planOnly ? walker.PlanOnly(goals) : walker.Run(goals);
            if (result.Start == null)
                return result.BridgeExit ?? ExitFailed;

            this.WriteJson(MeshResultJson(result, data, location, points));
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

    private void ReportMeshOutcome(MeshWalkResult result, int pointCount)
    {
        if (result.Outcome == null || result.Outcome == "teleported" || result.PlanOnly)
            return;
        var leg = result.Legs[^1];
        var detail = leg.Outcome switch
        {
            "stuck" => leg.Blocked.Count > 0 ? $": {leg.Blocked[^1].Why}" : "",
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
            ["replans"] = leg.Replans,
            ["blocked"] = new JsonArray(leg.Blocked.Select(b =>
            {
                var nav = b.At.ToNav();
                return (JsonNode)new JsonObject { ["ew"] = J(nav.Ew, 5), ["ns"] = J(nav.Ns, 5), ["r"] = b.Radius, ["kind"] = b.Kind, ["why"] = b.Why };
            }).ToArray()),
            ["doorsUsed"] = leg.DoorsUsed,
            ["fallback"] = leg.Fallback,
            ["detourGuard"] = plan?.DetourGuardTripped ?? false,
            ["portalFellBack"] = leg.PortalFellBack,
            ["outcome"] = leg.Outcome,
        };
        if (!string.IsNullOrEmpty(plan?.Note))
            json["note"] = plan.Note;
        if (leg.Hint != null)
            json["hint"] = leg.Hint;
        return json;
    }
}
