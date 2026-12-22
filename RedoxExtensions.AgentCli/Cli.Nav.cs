using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli;

/// <summary>
/// rectl nav ...: offline queries on the RynthNav navmesh.  No game and no bridge instance needed.
/// </summary>
public partial class Cli
{
    private const int NavCheckSample = 50;

    private int Nav(Arguments parsed)
    {
        if (parsed.Positionals.Count == 0)
        {
            this._err.WriteLine("Usage: rectl nav path|plan|find|scout|info|where|check|emit|validate|clearance|dats|cells|locate|index|townnet-check ...  Run 'rectl help'.");
            return ExitUsage;
        }

        var sub = parsed.Positionals[0].ToLowerInvariant();
        var rest = parsed.Positionals.Skip(1).ToList();
        try
        {
            if (sub is "path" or "plan" or "locate" or "groundtruth")
                this.RegisterIndoor(parsed);
            return sub switch
            {
                "path" => this.ExpandPathPlaces(parsed, rest) ? this.NavPath(parsed, rest) : ExitUsage,
                "plan" => this.NavPlan(parsed, rest),
                "find" => this.NavFind(parsed, rest),
                "scout" => this.NavScout(parsed, rest),
                "info" => this.NavInfo(parsed, rest),
                "where" => this.NavWhere(parsed),
                "check" => this.NavCheck(parsed),
                "emit" => this.NavEmitCommand(parsed, rest),
                "validate" => this.NavValidateCommand(parsed),
                "clearance" => this.NavClearance(parsed),
                "dats" => this.NavDats(parsed),
                "cells" => this.NavCells(parsed, rest),
                "townnet-check" => this.NavTownNetCheck(parsed, rest),
                "locate" => this.NavLocate(parsed, rest),
                "index" => this.NavIndex(parsed),
                "groundtruth" => this.NavGroundTruth(parsed),
                _ => this.UnknownCommand("nav " + sub),
            };
        }
        catch (NavDataException e)
        {
            this._err.WriteLine(e.Message);
            return ExitNoData;
        }
        catch (PlaceSearchException e)
        {
            this._err.WriteLine(e.Message);
            return ExitFailed;
        }
    }

    private NavDataLocation NavResolve(Arguments parsed, out string why, bool noLearned = false)
    {
        var options = new NavDataOptions
        {
            NavDataDir = parsed.Get("navdata"),
            OverlayDir = parsed.Get("overlay"),
            Server = parsed.Get("server"),
            UseLearned = !noLearned && !parsed.Has("no-learned"),
            StrictLock = parsed.Has("strict-lock"),
        };
        return NavDataLocator.Resolve(options, name => this._getEnv(name), out why);
    }

    private NavData NavOpen(Arguments parsed, out NavDataLocation location, bool noLearned = false)
    {
        location = this.NavResolve(parsed, out var why, noLearned);
        if (location.State == NavDataState.NotInstalled || location.Dir == null)
            throw new NavDataException($"NavData not found.  Tried: {why}.  Fix: py meta-tools/navdata.py install, or pass --navdata <dir>.");
        return NavData.Open(location);
    }

    private int NavWhere(Arguments parsed)
    {
        var location = this.NavResolve(parsed, out _);
        this.WriteJson(location.ToJson());
        return ExitOk;
    }

    private int NavCheck(Arguments parsed)
    {
        var location = this.NavResolve(parsed, out var why);
        var report = location.ToJson();
        report["why"] = why;
        var problems = new JsonArray();

        if (location.State == NavDataState.NotInstalled || location.Dir == null)
        {
            problems.Add("NavData not installed");
        }
        else
        {
            if (location.State == NavDataState.IdMismatch)
                problems.Add("navdata.id differs from the lock");

            using var data = NavData.Open(location);
            report["setId"] = data.SetId;
            report["graph"] = data.HasGraph;
            if (!data.HasGraph)
                problems.Add("navgraph.bin missing or unreadable");

            var tiles = Directory.EnumerateFiles(location.Dir, "nav_????.tile").OrderBy(f => f, StringComparer.Ordinal).ToList();
            var step = Math.Max(1, tiles.Count / NavCheckSample);
            var checkedTiles = 0;
            var mismatches = new JsonArray();
            for (var i = 0; i < tiles.Count && checkedTiles < NavCheckSample; i += step)
            {
                var landblock = ushort.Parse(Path.GetFileNameWithoutExtension(tiles[i]).Substring(4), NumberStyles.HexNumber);
                checkedTiles++;
                if (!data.GraphMatchesTile(landblock, out var detail))
                    mismatches.Add($"{landblock:X4}: {detail}");
            }

            report["tileSample"] = new JsonObject { ["checked"] = checkedTiles, ["tiles"] = tiles.Count, ["mismatches"] = mismatches };
            foreach (var m in mismatches)
                problems.Add("graph/tile mismatch " + m);
            foreach (var w in data.Warnings)
                problems.Add(w);
        }

        report["problems"] = problems;
        this.WriteJson(report);
        return problems.Count == 0 ? ExitOk : ExitFailed;
    }

    private int NavInfo(Arguments parsed, List<string> rest)
    {
        WorldPoint point;
        ushort landblock;
        if (rest.Count == 1 && !rest[0].Contains('.') && ushort.TryParse(rest[0].Replace("0x", "", StringComparison.OrdinalIgnoreCase), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out landblock))
        {
            point = new WorldPoint((landblock >> 8) * 192.0 + 96, (landblock & 0xFF) * 192.0 + 96);
        }
        else if (rest.Count is 2 or 3 && NavNumbers(rest, out var nums))
        {
            point = WorldPoint.FromNav(nums[0], nums[1], nums.Count > 2 ? nums[2] : double.NaN);
            landblock = point.Landblock;
        }
        else
        {
            this._err.WriteLine("Usage: rectl nav info <ew> <ns> [<z>] | <landblock hex>");
            return ExitUsage;
        }

        using var data = this.NavOpen(parsed, out var location);
        var planner = data.CreatePlanner();
        var kind = data.GetTileKind(landblock);
        var json = new JsonObject
        {
            ["landblock"] = landblock.ToString("X4"),
            ["tile"] = kind.ToString(),
            ["location"] = data.Classify(0, point).ToString(),
            ["at"] = NavPointJson(point),
            ["setId"] = data.SetId,
            ["navDataDir"] = location.Dir,
        };
        var tilePath = System.IO.Path.Combine(location.Dir, $"nav_{landblock:X4}.tile");
        if (File.Exists(tilePath))
        {
            var header = RedoxExtensions.Nav.Backend.TileMesh.ReadTile(tilePath).header;
            json["header"] = new JsonObject
            {
                ["polys"] = header.polyCount,
                ["walkableRadius"] = J(header.walkableRadius, 2),
                ["walkableHeight"] = J(header.walkableHeight, 2),
                ["walkableClimb"] = J(header.walkableClimb, 2),
                ["cellSize"] = J(header.bvQuantFactor > 0 ? 1.0 / header.bvQuantFactor : double.NaN, 3),
            };
        }

        if (kind == TileKind.Walkable)
        {
            var floors = planner.FloorsAt(point.X, point.Y);
            json["floors"] = new JsonArray(floors.Select(f => (JsonNode)J(f, 2)).ToArray());
            if (planner.TrySnap(point, 8, out var ground))
            {
                json["ground"] = NavPointJson(ground);
                json["wallDistance"] = J(planner.WallDistance(ground, 10), 2);
            }
        }

        var portals = data.PortalsNear(point, 300).OrderBy(p => p.At.FlatDistanceTo(point)).Take(8);
        json["portals"] = new JsonArray(portals.Select(p => (JsonNode)new JsonObject
        {
            ["name"] = p.Name,
            ["ew"] = J(p.At.ToNav().Ew, 5),
            ["ns"] = J(p.At.ToNav().Ns, 5),
            ["distance"] = J(p.At.FlatDistanceTo(point), 1),
            ["layer"] = p.Layer,
        }).ToArray());
        json["overlay"] = new JsonObject
        {
            ["avoid"] = data.StaticAvoids.Count(a => a.Center.FlatDistanceTo(point) <= a.Radius + 100),
            ["avoidByLayer"] = ByLayer(data.StaticAvoids.Where(a => a.Center.FlatDistanceTo(point) <= a.Radius + 100).Select(a => a.Layer)),
            ["links"] = data.ManualLinks.Count,
            ["layers"] = new JsonArray(data.Overlay.Layers.Select(l => (JsonNode)new JsonObject
            {
                ["name"] = l.Name, ["dir"] = l.Dir, ["exists"] = l.Exists,
                ["avoid"] = l.Avoid, ["links"] = l.Links, ["nomesh"] = l.NoMesh, ["portalAvoidOff"] = l.PortalAvoidOff,
                ["atlasOps"] = l.AtlasOps, ["observed"] = l.Observed, ["files"] = new JsonArray(l.Files.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()),
            }).ToArray()),
            ["warnings"] = new JsonArray(data.Warnings.Select(w => (JsonNode)JsonValue.Create(w)!).ToArray()),
        };
        var atlas = data.Atlas;
        var town = atlas.TownNet;
        json["atlas"] = new JsonObject
        {
            ["portals"] = ByLayer(atlas.Portals.Select(p => p.Layer)),
            ["locations"] = ByLayer(atlas.Locations.Select(l => l.Layer)),
            ["recalls"] = ByLayer(atlas.Recalls.Select(r => r.Layer)),
            ["townnet"] = new JsonObject
            {
                ["arrivals"] = ByLayer(town.Arrivals.Select(t => t.Layer)),
                ["entries"] = ByLayer(town.Entries.Select(t => t.Layer)),
                ["exits"] = ByLayer(town.Exits.Select(t => t.Layer)),
                ["walks"] = ByLayer(town.Walks.Select(t => t.Layer)),
                ["staleWalks"] = new JsonArray(town.StaleWalks.Select(w => (JsonNode)new JsonObject
                {
                    ["of"] = w.Of, ["key"] = w.Key, ["name"] = w.Name, ["dropped"] = w.Dropped, ["reason"] = w.Reason,
                    ["layer"] = w.Layer, ["op"] = w.OpId,
                }).ToArray()),
            },
            ["teleports"] = ByLayer(atlas.Teleports.Select(t => t.Layer)),
        };
        this.WriteJson(json);
        return kind is TileKind.Missing or TileKind.NotFetched ? ExitFailed : ExitOk;
    }

    private static JsonObject ByLayer(IEnumerable<string> layers)
    {
        var counts = layers.GroupBy(l => l).ToList();
        var o = new JsonObject { ["total"] = counts.Sum(g => g.Count()) };
        foreach (var g in counts)
            o[g.Key] = g.Count();
        return o;
    }

    private int NavPath(Arguments parsed, List<string> rest)
    {
        if (parsed.Has("from-cell") || parsed.Has("to-cell") || (NavNumbers(rest, out var probe) && this.AnyDungeonEnd(parsed, probe)))
            return this.NavPathIndoor(parsed, rest);
        if (!NavNumbers(rest, out var nums) || nums.Count is not (4 or 6))
        {
            this._err.WriteLine(rest.Count == 5
                ? "nav path: 5 numbers is ambiguous.  Give <ew> <ns> <ew> <ns>, or a z after each point."
                : "Usage: rectl nav path <ew> <ns> [<z>] <ew> <ns> [<z>]");
            return ExitUsage;
        }

        var from = nums.Count == 4 ? WorldPoint.FromNav(nums[0], nums[1]) : WorldPoint.FromNav(nums[0], nums[1], nums[2]);
        var to = nums.Count == 4 ? WorldPoint.FromNav(nums[2], nums[3]) : WorldPoint.FromNav(nums[3], nums[4], nums[5]);

        var mode = (parsed.Get("mode") ?? "auto").ToLowerInvariant() switch
        {
            "auto" => PathMode.Auto,
            "direct" => PathMode.Direct,
            "graph" => PathMode.Graph,
            _ => throw new ArgumentException("--mode must be auto, direct or graph"),
        };
        var portals = (parsed.Get("portals") ?? "avoid").ToLowerInvariant() switch
        {
            "off" => PortalPolicy.Off,
            "avoid" => PortalPolicy.Avoid,
            "strict" => PortalPolicy.Strict,
            _ => throw new ArgumentException("--portals must be off, avoid or strict"),
        };
        var format = (parsed.Get("format") ?? "json").ToLowerInvariant();
        if (format is not ("json" or "walkto"))
            throw new ArgumentException("--format must be json or walkto (spec needs an indoor end)");

        var options = new PathOptions
        {
            Mode = mode,
            Portals = portals,
            TargetPortal = parsed.Has("into-portal") ? to : null,
            WallClearance = parsed.Get("wall") is { } wall
                ? double.Parse(wall, CultureInfo.InvariantCulture)
                : new PathOptions().WallClearance,
            Guard = parsed.Has("no-guard") ? DetourGuard.None : DetourGuard.Default,
            AvoidBuildingFloors = parsed.Has("avoid-buildings"),
        };

        var clock = Stopwatch.StartNew();
        using var data = this.NavOpen(parsed, out _);
        var openMs = clock.ElapsedMilliseconds;
        var result = data.CreatePlanner().FindPath(from, to, options);
        var totalMs = clock.ElapsedMilliseconds;

        if (format == "walkto" && result.HasPath)
        {
            this._out.WriteLine(string.Join(" ", result.Corners.Skip(1).Select(c =>
            {
                var nav = c.At.ToNav();
                return string.Create(CultureInfo.InvariantCulture, $"{nav.Ew:F5} {nav.Ns:F5}");
            })));
            return result.Status == PathStatus.Ok ? ExitOk : ExitFailed;
        }

        var json = new JsonObject
        {
            ["status"] = result.Status.ToString(),
            ["mode"] = result.Mode,
            ["note"] = result.Note,
            ["from"] = NavPointJson(from),
            ["to"] = NavPointJson(to),
            ["straight"] = J(result.StraightDistance, 1),
            ["length2D"] = J(result.Length2D, 1),
            ["length3D"] = J(result.Length3D, 1),
            ["endDistance"] = J(result.EndDistance, 2),
            ["portalsAvoided"] = result.PortalsAvoided,
            ["bent"] = result.Bent,
            ["pushed"] = result.Pushed,
            ["legsBent"] = result.LegsBent,
            ["minClearance"] = J(result.MinClearance, 2),
            ["fellBack"] = result.FellBack,
            ["gaps"] = result.Gaps,
            ["manualLinks"] = new JsonArray(result.ManualLinks.Select(l => (JsonNode)JsonValue.Create(l)!).ToArray()),
            ["avoidAreasCrossed"] = new JsonArray(result.AvoidAreasCrossed.Select(l => (JsonNode)JsonValue.Create(l)!).ToArray()),
            ["detourGuardTripped"] = result.DetourGuardTripped,
            ["openMs"] = openMs,
            ["planMs"] = result.ElapsedMs,
            ["totalMs"] = totalMs,
            ["corners"] = new JsonArray(result.Corners.Select(c => (JsonNode)CornerJson(c)).ToArray()),
        };
        this.WriteJson(json);
        return result.Status == PathStatus.Ok ? ExitOk : ExitFailed;
    }

    private static bool NavNumbers(List<string> texts, out List<double> numbers)
    {
        numbers = new List<double>();
        foreach (var text in texts)
        {
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                return false;
            numbers.Add(value);
        }

        return true;
    }

    private static JsonObject CornerJson(PathCorner corner)
    {
        var nav = corner.At.ToNav();
        var cell = corner.Landcell != 0
            ? new CellPos(corner.Landcell, corner.At.X - (corner.Landcell >> 24) * WorldPoint.LandblockMeters,
                corner.At.Y - ((corner.Landcell >> 16) & 0xFF) * WorldPoint.LandblockMeters, corner.At.Z)
            : corner.At.ToOutdoorCell();
        return new JsonObject
        {
            ["ew"] = J(nav.Ew, 5),
            ["ns"] = J(nav.Ns, 5),
            ["navZ"] = J(nav.ZNav, 5),
            ["landcell"] = cell.Landcell.ToString("X8"),
            ["x"] = J(cell.X, 2),
            ["y"] = J(cell.Y, 2),
            ["z"] = J(corner.At.Z, 2),
            ["leg"] = corner.LegIn.ToString(),
            ["kind"] = corner.Kind.ToString(),
            ["note"] = corner.Note,
        };
    }

    private static JsonObject NavPointJson(WorldPoint point)
    {
        var nav = point.ToNav();
        return new JsonObject { ["ew"] = J(nav.Ew, 5), ["ns"] = J(nav.Ns, 5), ["navZ"] = J(nav.ZNav, 5), ["z"] = J(point.Z, 2) };
    }

    private static double? J(double value, int digits) =>
        double.IsNaN(value) || double.IsInfinity(value) ? null : Math.Round(value, digits);
}
