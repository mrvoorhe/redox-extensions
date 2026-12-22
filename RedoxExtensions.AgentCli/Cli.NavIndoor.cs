#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

using RedoxExtensions.Nav;
using RedoxExtensions.Nav.Indoor;

namespace RedoxExtensions.AgentCli;

/// <summary>rectl nav dats|cells|townnet-check|locate|index: indoor pathing from the AC client dats (offline).</summary>
public partial class Cli
{
    private DatLocation DatsResolve(Arguments parsed) =>
        DatSource.Resolve(new DatSourceOptions { Explicit = parsed.Get("ac"), Server = parsed.Get("server") }, name => this._getEnv(name));

    private DatSource DatsOpen(Arguments parsed) => DatSource.Open(this.DatsResolve(parsed));

    private int NavDats(Arguments parsed)
    {
        var location = this.DatsResolve(parsed);
        var json = new JsonObject
        {
            ["dir"] = location.Dir,
            ["source"] = location.Source,
            ["tried"] = new JsonArray(location.Tried.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
            ["notes"] = new JsonArray(location.Notes.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
        };
        if (!location.Found)
        {
            this.WriteJson(json);
            return ExitNoData;
        }

        using var dats = DatSource.Open(location);
        json["stamp"] = dats.Stamp;
        json["files"] = new JsonArray(new[] { DatSource.CellDatName, DatSource.PortalDatName }.Select(n =>
        {
            var fi = new FileInfo(Path.Combine(location.Dir!, n));
            return (JsonNode)new JsonObject { ["name"] = n, ["bytes"] = fi.Length, ["mtime"] = fi.LastWriteTimeUtc.ToString("yyyy-MM-ddTHH:mm:ssZ") };
        }).ToArray());
        var halls = dats.LandblockCellCount(0x012F);
        json["smoke"] = new JsonObject { ["landblockInfo"] = "012FFFFE", ["numCells"] = halls };
        this.WriteJson(json);
        return halls is > 0 ? ExitOk : ExitFailed;
    }

    private int NavCells(Arguments parsed, System.Collections.Generic.List<string> rest)
    {
        if (rest.Count != 1 || !TryHex(rest[0], out var lb) || lb > 0xFFFF)
        {
            this._err.WriteLine("Usage: rectl nav cells <landblock hex> [--cell <hex>] [--stabs] [--ac <dir>]");
            return ExitUsage;
        }

        using var dats = this.DatsOpen(parsed);
        var world = IndoorWorld.Load(dats, (ushort)lb);
        uint? only = parsed.Get("cell") is { } c && TryHex(c, out var cv) ? (cv <= 0xFFFF ? (lb << 16) | cv : cv) : null;
        var cells = new JsonArray();
        foreach (var cell in world.Cells.Values.OrderBy(x => x.Id))
        {
            if (only != null && cell.Id != only)
                continue;
            var o = new JsonObject
            {
                ["cell"] = cell.Id.ToString("X8"),
                ["kind"] = world.DungeonCells.Contains(cell.Id) ? "dungeon" : "building",
                ["env"] = cell.EnvironmentId.ToString("X8"),
                ["struct"] = (int)cell.CellStructure,
                ["origin"] = new JsonArray(J(cell.Origin.X, 2), J(cell.Origin.Y, 2), J(cell.Origin.Z, 2)),
                ["floors"] = cell.Floors.Count,
                ["walls"] = cell.Walls.Count,
                ["geometry"] = cell.GeometryOk,
            };
            if (world.Bounds.TryGetValue(cell.Id, out var b))
            {
                o["floorZ"] = new JsonArray(J(b.ZMin, 2), J(b.ZMax, 2));
                o["xy"] = new JsonArray(J(b.Min.X, 1), J(b.Min.Y, 1), J(b.Max.X, 1), J(b.Max.Y, 1));
            }

            var doors = new JsonArray();
            foreach (var p in cell.Portals)
            {
                if (p.OtherCell == 0xFFFF)
                {
                    doors.Add(new JsonObject { ["to"] = "outdoors" });
                    continue;
                }

                var other = world.Full(cell, p.OtherCell);
                var d = world.DoorwayBetween(cell.Id, other);
                doors.Add(new JsonObject
                {
                    ["to"] = other.ToString("X8"),
                    ["width"] = d == null ? null : J(d.Width, 2),
                    ["at"] = d == null ? null : new JsonArray(J(d.Center.X, 2), J(d.Center.Y, 2), J(d.Center.Z, 2)),
                    ["floors"] = d == null ? null : new JsonArray(J(d.FloorOf(cell.Id) ?? double.NaN, 2), J(d.FloorOf(other) ?? double.NaN, 2)),
                });
            }

            o["doorways"] = doors;
            if (parsed.Has("stabs"))
                o["stabs"] = new JsonArray(cell.Stabs.Select(s => (JsonNode)new JsonObject
                {
                    ["id"] = s.Id.ToString("X8"),
                    ["at"] = new JsonArray(J(s.Origin.X, 2), J(s.Origin.Y, 2), J(s.Origin.Z, 2)),
                }).ToArray());
            cells.Add(o);
        }

        this.WriteJson(new JsonObject
        {
            ["landblock"] = lb.ToString("X4"),
            ["cells"] = world.Cells.Count,
            ["dungeonCells"] = world.DungeonCells.Count,
            ["doorways"] = world.Doorways.Count,
            ["walkerRadius"] = J(world.AgentRadius, 2),
            ["notes"] = new JsonArray(world.Notes.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray()),
            ["list"] = cells,
        });
        return world.Cells.Count > 0 ? ExitOk : ExitFailed;
    }

    private int NavTownNetCheck(Arguments parsed, System.Collections.Generic.List<string> rest)
    {
        var path = parsed.Get("townnet");
        if (path == null)
        {
            var location = this.NavResolve(parsed, out _);
            if (location.Dir != null)
                path = Path.Combine(location.Dir, "townnet.json");
        }

        if (path == null || !File.Exists(path))
        {
            this._err.WriteLine("Usage: rectl nav townnet-check [--townnet <townnet.json>] [--ac <dir>]  (default: the NavData's townnet.json)");
            return ExitUsage;
        }

        using var dats = this.DatsOpen(parsed);
        var result = TownNetOracle.Run(dats, path);
        var failures = result.Results.Where(r => !r.Pass).Select(r => (JsonNode)new JsonObject
        {
            ["from"] = r.From,
            ["exit"] = r.Exit,
            ["found"] = r.Found,
            ["length"] = J(r.Length, 2),
            ["storedLength"] = r.StoredLength,
            ["minClear"] = J(r.MinClear, 2),
            ["storedMinClear"] = r.StoredMinClear,
            ["error"] = r.Error,
        }).ToArray();
        this.WriteJson(new JsonObject
        {
            ["townnet"] = path,
            ["cells"] = result.Cells,
            ["gridNodes"] = result.GridNodes,
            ["walks"] = result.Walks,
            ["found"] = result.Found,
            ["passed"] = result.Passed,
            ["medianLengthRatio"] = J(result.MedianRatio, 3),
            ["elapsedMs"] = result.ElapsedMs,
            ["notes"] = new JsonArray(result.Notes.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray()),
            ["failures"] = new JsonArray(failures),
        });
        return result.Passed == result.Walks ? ExitOk : ExitFailed;
    }

    private IndoorPathfinder? RegisterIndoor(Arguments parsed)
    {
        if (IndoorPlanners.Current is IndoorPathfinder existing && (parsed.Get("ac") == null || existing.DatsDir == parsed.Get("ac")))
            return existing;
        var options = new DatSourceOptions { Explicit = parsed.Get("ac"), Server = parsed.Get("server") };
        return IndoorPathfinder.TryRegister(options, name => this._getEnv(name)) ? IndoorPlanners.Current as IndoorPathfinder : null;
    }

    /// <summary>Is either nav end on a landblock with no walkable outdoor tile (a dungeon or the Halls)?</summary>
    private bool AnyDungeonEnd(Arguments parsed, List<double> nums)
    {
        if (nums.Count is not (4 or 6) || IndoorPlanners.Current == null)
            return false;
        var location = this.NavResolve(parsed, out _);
        if (location.Dir == null || location.State == NavDataState.NotInstalled)
            return true;
        using var data = NavData.Open(location, new NavDataOpenOptions { LoadGraph = false, LoadAtlas = false, LoadOverlays = false });
        var step = nums.Count / 2;
        return new[] { 0, step }.Any(i => data.GetTileKind(WorldPoint.FromNav(nums[i], nums[i + 1]).Landblock) != TileKind.Walkable);
    }

    private CellPos IndoorEnd(IndoorPathfinder? planner, string? cellText, List<double> nums, ref int at, ushort? hint, string what)
    {
        if (cellText != null)
        {
            var parts = cellText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 4 || !TryHex(parts[0], out var landcell) || !NavNumbers(parts.Skip(1).ToList(), out var xyz))
                throw new ArgumentException($"--{what}-cell needs <landcell hex> <x> <y> <z>");
            return new CellPos(landcell, xyz[0], xyz[1], xyz[2]);
        }

        var remaining = nums.Count - at;
        var take = what == "from" && cellText == null ? (remaining is 6 or 3 ? 3 : 2) : remaining;
        if (take is not (2 or 3))
            throw new ArgumentException($"the {what} point needs <ew> <ns> [<navz>]");
        var p = WorldPoint.FromNav(nums[at], nums[at + 1], take == 3 ? nums[at + 2] : double.NaN);
        at += take;
        if (planner != null && planner.LocateAll(p, hint) is { Count: > 0 } hits)
            return hits[0].At;
        return p.ToOutdoorCell();
    }

    private int NavPathIndoor(Arguments parsed, List<string> rest)
    {
        if (!NavNumbers(rest, out var nums))
        {
            this._err.WriteLine("Usage: rectl nav path [--from-cell <landcell> <x> <y> <z> | <ew> <ns> [<z>]] [--to-cell ... | <ew> <ns> [<z>]]");
            return ExitUsage;
        }

        var format = (parsed.Get("format") ?? "json").ToLowerInvariant();
        if (format is not ("json" or "walkto" or "spec"))
            throw new ArgumentException("--format must be json, walkto or spec");
        var clock = Stopwatch.StartNew();
        var planner = this.RegisterIndoor(parsed);
        ushort? hint = parsed.Get("hint") is { } h && TryHex(h, out var hv) ? (ushort)hv : null;
        var at = 0;
        var from = this.IndoorEnd(planner, parsed.Get("from-cell"), nums, ref at, hint, "from");
        hint ??= from.IsIndoor ? from.Landblock : null;
        var to = this.IndoorEnd(planner, parsed.Get("to-cell"), nums, ref at, hint ?? (from.IsIndoor ? from.Landblock : null), "to");
        if (at != nums.Count)
            throw new ArgumentException("too many numbers for the path's ends");

        var keepOuts = new List<KeepOut>();
        foreach (var k in (parsed.Get("keepout") ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!NavNumbers(k.Split(',').ToList(), out var kv) || kv.Count != 4)
                throw new ArgumentException("--keepout needs <ew>,<ns>,<navz>,<radius m>");
            var p = WorldPoint.FromNav(kv[0], kv[1], kv[2]);
            var center = planner?.LocateAll(p, from.Landblock) is { Count: > 0 } hits ? hits[0].At : p.ToOutdoorCell();
            keepOuts.Add(new KeepOut(center with { Z = p.Z }, kv[3], "keepout", null));
        }

        var indoor = new IndoorOptions
        {
            ExtraClear = parsed.Get("extra") is { } e ? double.Parse(e, System.Globalization.CultureInfo.InvariantCulture) : 0.5,
            AllowDrops = parsed.Has("allow-drops"),
            IndoorClimbs = parsed.Has("indoor-climbs"),
            RaisedStructures = !parsed.Has("no-structures"),
            ClimbClearance = parsed.Get("climb-clear") is { } cc ? double.Parse(cc, System.Globalization.CultureInfo.InvariantCulture) : new IndoorOptions().ClimbClearance,
            DensifyForVt = parsed.Has("densify") || format == "spec",
            KeepOuts = keepOuts,
        };

        PathResult result;
        if (planner != null && from.IsIndoor && to.IsIndoor && from.Landblock == to.Landblock
            && (parsed.Has("indoor-only") || (planner.IsDungeonCell(from.Landcell) && planner.IsDungeonCell(to.Landcell))))
        {
            result = planner.FindPath(from, to, indoor);
        }
        else
        {
            using var data = this.NavOpen(parsed, out _);
            result = NavRouter.FindPath(data, data.CreatePlanner(), from, to, new PathOptions(), indoor);
        }

        if (format == "walkto" && result.HasPath)
        {
            this._out.WriteLine(string.Join(" ", result.Corners.Skip(1).Select(c =>
            {
                var nav = c.At.ToNav();
                return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{nav.Ew:F5} {nav.Ns:F5}");
            })));
            return result.Status == PathStatus.Ok ? ExitOk : ExitFailed;
        }

        if (format == "spec" && result.HasPath)
        {
            foreach (var c in result.Corners.Skip(1))
            {
                var j = CornerJson(c);
                if (c.Kind == CornerKind.Door)
                    this._out.WriteLine("door");
                this._out.WriteLine(c.Landcell != 0
                    ? $"pt {j["landcell"]} {j["x"]} {j["y"]} {j["z"]}"
                    : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"navpt {c.At.ToNav().Ew:F6} {c.At.ToNav().Ns:F6} {c.At.ToNav().ZNav:F6}"));
            }

            return result.Status == PathStatus.Ok ? ExitOk : ExitFailed;
        }

        this.WriteJson(new JsonObject
        {
            ["status"] = result.Status.ToString(),
            ["mode"] = result.Mode,
            ["note"] = result.Note,
            ["from"] = from.Format(),
            ["to"] = to.Format(),
            ["dats"] = planner?.DatsDir,
            ["straight"] = J(result.StraightDistance, 1),
            ["length2D"] = J(result.Length2D, 1),
            ["length3D"] = J(result.Length3D, 1),
            ["endDistance"] = J(result.EndDistance, 2),
            ["minClearance"] = J(result.MinClearance, 2),
            ["climbClearance"] = J(result.ClimbClearance, 2),
            ["cells"] = new JsonArray(result.Cells.Select(c => (JsonNode)JsonValue.Create(c.ToString("X8"))!).ToArray()),
            ["planMs"] = result.ElapsedMs,
            ["totalMs"] = clock.ElapsedMilliseconds,
            ["corners"] = new JsonArray(result.Corners.Select(c => (JsonNode)CornerJson(c)).ToArray()),
        });
        return result.Status == PathStatus.Ok ? ExitOk : ExitFailed;
    }

    private int NavLocate(Arguments parsed, List<string> rest)
    {
        if (!NavNumbers(rest, out var nums) || nums.Count is not (2 or 3))
        {
            this._err.WriteLine("Usage: rectl nav locate <ew> <ns> [<navz>] [--hint <landblock hex>] [--ac <dir>]");
            return ExitUsage;
        }

        var planner = this.RegisterIndoor(parsed) ?? throw new NavDataException("no AC client dats found: pass --ac <dir>, or see rectl nav dats");
        ushort? hint = parsed.Get("hint") is { } h && TryHex(h, out var hv) ? (ushort)hv : null;
        var p = WorldPoint.FromNav(nums[0], nums[1], nums.Count > 2 ? nums[2] : double.NaN);
        var hits = planner.LocateAll(p, hint);
        var best = hits.Count > 0 ? hits[0].At : p.ToOutdoorCell();
        this.WriteJson(new JsonObject
        {
            ["landcell"] = best.Landcell.ToString("X8"),
            ["x"] = J(best.X, 2),
            ["y"] = J(best.Y, 2),
            ["z"] = J(best.Z, 2),
            ["indoor"] = hits.Count > 0,
            ["dungeon"] = hits.Count > 0 && planner.IsDungeonCell(best.Landcell),
            ["snapped"] = hits.Count > 0 && hits[0].Snapped,
            ["ambiguous"] = hits.Count > 1,
            ["candidates"] = new JsonArray(hits.Select(x => (JsonNode)new JsonObject
            {
                ["landcell"] = x.At.Landcell.ToString("X8"), ["x"] = J(x.At.X, 2), ["y"] = J(x.At.Y, 2), ["z"] = J(x.At.Z, 2),
                ["dz"] = J(x.Dz, 2), ["snapped"] = x.Snapped,
            }).ToArray()),
        });
        return ExitOk;
    }

    /// <summary>rectl nav groundtruth --legs &lt;file|-&gt;: for proven legs ([{name, points: [[ew, ns, navz], ...]}]) the
    /// on-floor rate of their points, a planned path first to last (found, length ratio, largest deviation) and a trace
    /// of every proven segment (Plan-IndoorPathing §7.2.2).  One JSON object per leg, then a summary.</summary>
    private int NavGroundTruth(Arguments parsed)
    {
        var source = parsed.Get("legs") ?? throw new ArgumentException("--legs <file|-> is required");
        var text = source == "-" ? Console.In.ReadToEnd() : File.ReadAllText(source);
        var planner = this.RegisterIndoor(parsed) ?? throw new NavDataException("no AC client dats found: pass --ac <dir>");
        var results = new JsonArray();
        var options = new IndoorOptions
        {
            ClimbClearance = parsed.Get("climb-clear") is { } cc ? double.Parse(cc, System.Globalization.CultureInfo.InvariantCulture) : new IndoorOptions().ClimbClearance,
        };
        foreach (var leg in JsonNode.Parse(text)!.AsArray())
        {
            var name = (string)leg!["name"]!;
            var pts = leg["points"]!.AsArray().Select(p => WorldPoint.FromNav((double)p![0]!, (double)p[1]!, (double)p[2]!)).ToList();
            results.Add(GroundTruthLeg(planner, name, pts, options));
        }

        this.WriteJson(results);
        return ExitOk;
    }

    private static JsonObject GroundTruthLeg(IndoorPathfinder planner, string name, List<WorldPoint> pts, IndoorOptions options)
    {
        var o = new JsonObject { ["name"] = name, ["points"] = pts.Count };
        var located = new List<CellPos?>();
        ushort? hint = null;
        int onFloor = 0, indoor = 0;
        foreach (var p in pts)
        {
            var hits = planner.LocateAll(p, hint);
            if (hits.Count == 0)
            {
                located.Add(null);
                continue;
            }

            indoor++;
            hint = hits[0].At.Landblock;
            if (!hits[0].Snapped || hits[0].Dz <= 1.0)
                onFloor++;
            located.Add(hits[0].At);
        }

        o["indoorPoints"] = indoor;
        o["onFloor"] = onFloor;
        if (indoor < pts.Count / 2 || located[0] == null || located[^1] == null)
        {
            o["skipped"] = indoor == 0 ? "outdoor" : "ends not located indoors";
            return o;
        }

        var a = located[0]!.Value;
        var b = located[^1]!.Value;
        o["landblock"] = a.Landblock.ToString("X4");
        o["from"] = a.Format();
        o["to"] = b.Format();
        double proven = 0;
        for (var i = 1; i < pts.Count; i++)
            proven += pts[i - 1].DistanceTo(pts[i]);
        o["provenLength"] = J(proven, 1);
        if (a.Landblock != b.Landblock)
        {
            o["skipped"] = "ends in different landblocks";
            return o;
        }

        if (located.Any(l => l == null))
        {
            o["skipped"] = "passes outdoors";
            return o;
        }

        var traceFails = new JsonArray();
        if (planner.World(a.Landblock) is { } w)
        {
            for (var i = 1; i < located.Count; i++)
            {
                if (located[i - 1] is not { } p0 || located[i] is not { } p1 || p0.Landblock != p1.Landblock)
                    continue;
                if (w.Trace(new System.Numerics.Vector3((float)p0.X, (float)p0.Y, (float)p0.Z), new System.Numerics.Vector3((float)p1.X, (float)p1.Y, (float)p1.Z), p0.Landcell, out var why) == null)
                    traceFails.Add($"{i}: {why}");
            }
        }

        o["traceFails"] = traceFails;
        var r = planner.FindPath(a, b, options);
        o["status"] = r.Status.ToString();
        o["note"] = r.Note;
        o["planMs"] = r.ElapsedMs;
        if (r.HasPath)
        {
            o["length"] = J(r.Length3D, 1);
            o["plannedPoints"] = r.Corners.Count;
            o["climbClearance"] = J(r.ClimbClearance, 2);
            o["ratio"] = proven > 0 ? J(r.Length3D / proven, 3) : null;
            double dev = 0;
            foreach (var c in r.Corners)
            {
                var best = double.MaxValue;
                for (var i = 1; i < pts.Count; i++)
                    best = Math.Min(best, SegmentDistance(c.At, pts[i - 1], pts[i]));
                dev = Math.Max(dev, best);
            }

            o["maxDeviation"] = J(dev, 1);
        }

        return o;
    }

    private static double SegmentDistance(WorldPoint p, WorldPoint a, WorldPoint b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        var len2 = dx * dx + dy * dy;
        var t = len2 < 1e-9 ? 0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2, 0, 1);
        double ex = a.X + t * dx - p.X, ey = a.Y + t * dy - p.Y;
        return Math.Sqrt(ex * ex + ey * ey);
    }

    private int NavIndex(Arguments parsed)
    {
        var clock = Stopwatch.StartNew();
        using var planner = new IndoorPathfinder(this.DatsResolve(parsed), name => this._getEnv(name));
        if (planner.Dats == null)
            throw new NavDataException("no AC client dats found: pass --ac <dir>, or see rectl nav dats");
        var index = planner.Index(parsed.Has("rebuild"))!;
        this.WriteJson(new JsonObject
        {
            ["cacheDir"] = DungeonIndex.CacheDir(name => this._getEnv(name), planner.Dats.Stamp),
            ["stamp"] = index.Stamp,
            ["dungeons"] = index.Entries.Count,
            ["dungeonCells"] = index.Entries.Sum(e => e.DungeonCells),
            ["buildMs"] = index.BuildMs,
            ["elapsedMs"] = clock.ElapsedMilliseconds,
        });
        return ExitOk;
    }

    private static bool TryHex(string text, out uint value) =>
        uint.TryParse(text.Replace("0x", "", StringComparison.OrdinalIgnoreCase), System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture, out value);
}
