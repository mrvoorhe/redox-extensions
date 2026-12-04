using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;

namespace RedoxExtensions.Nav.Indoor;

public sealed record TownNetWalkCheck(
    string From, string To, string Exit, bool Found, double Length, double? StoredLength, double MinClear,
    double? StoredMinClear, string? Error, bool Pass);

public sealed record TownNetCheckResult(
    int Cells, int GridNodes, int Walks, int Found, int Passed, double MedianRatio, long ElapsedMs,
    IReadOnlyList<TownNetWalkCheck> Results, IReadOnlyList<string> Notes);

/// <summary>Plan 7.2.1: re-plans every townnet.json walk (arrival to exit portal) with the indoor engine and
/// compares it with the stored one: found, length within ±10%, min clearance ≥ 0.9 × stored, every leg traced.</summary>
public static class TownNetOracle
{
    public static TownNetCheckResult Run(DatSource dats, string townnetPath)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var doc = JsonNode.Parse(File.ReadAllText(townnetPath))!.AsObject();
        var landblock = (ushort)Hex(doc["landblocks"]![0]);
        var w = IndoorWorld.Load(dats, landblock);
        foreach (var extraLb in doc["landblocks"]!.AsArray().Skip(1))
        {
            var more = IndoorWorld.Load(dats, (ushort)Hex(extraLb));
            foreach (var (id, c) in more.Cells)
                w.Cells[id] = c;
        }

        w.Derive();

        var arrivals = doc["arrivals"]!.AsArray()
            .Select(a => (Id: (string)a!["id"]!, Cell: Hex(a["cell"]), P: new Vector3(F(a["x"]), F(a["y"]), F(a["z"])))).ToList();
        var reachable = Reachable(w, arrivals.Select(a => a.Cell));
        w.EnsureSolids(reachable);

        foreach (var n in doc["npcs"]?.AsArray() ?? new JsonArray())
        {
            if (n?["setup"] == null || w.Model(Hex(n["setup"])) is not { } shape)
                continue;
            var pos = new Vector3(F(n["x"]), F(n["y"]), F(n["z"]));
            var name = "npc " + (string?)n["name"];
            if (shape.Cylinders.Count + shape.Spheres.Count > 0)
                w.AddShape(shape, pos, Quaternion.Identity, 1f, name, polygons: false);
            else
                w.AddSolid(Footprint.Disc(pos.X, pos.Y, MathF.Max(shape.Radius, 0.5f), pos.Z, pos.Z + MathF.Max(shape.Height, 1.8f), name));
        }

        foreach (var e in doc["exits"]!.AsArray())
        {
            var scale = e!["scale"] != null ? F(e["scale"]) : 1f;
            float r = 0;
            if (e["setup"] != null && w.Model(Hex(e["setup"])) is { } shape)
            {
                r = shape.Cylinders.Select(c => c.Radius + new Vector2(c.Origin.X, c.Origin.Y).Length())
                    .Concat(shape.Spheres.Select(s => s.Radius + new Vector2(s.Center.X, s.Center.Y).Length()))
                    .DefaultIfEmpty(shape.Radius).Max() * scale;
            }

            if (r <= 0.1f)
                r = 1.0f;
            w.Portals.Add(new PortalZone
            {
                Guid = (string)e["guid"]!, Name = (string)e["name"]!, Cell = Hex(e["cell"]),
                Pos = new Vector3(F(e["x"]), F(e["y"]), F(e["z"])), Radius = r,
            });
        }

        var grid = new NavGrid(w, reachable);
        var planner = new WalkPlanner(w, grid);
        var fallback = new WalkPlanner(w, grid, 0.25f);

        var stored = new Dictionary<(string, string), JsonNode>();
        foreach (var j in doc["walks"]?.AsArray() ?? new JsonArray())
            stored[((string)j!["from"]!, (string)j["to"]!)] = j;

        var results = new List<TownNetWalkCheck>();
        foreach (var a in arrivals)
        {
            var walks = PlanFrom(w, grid, planner, a.Cell, a.P);
            List<Walk?>? alt = null;
            for (var i = 0; i < w.Portals.Count; i++)
            {
                var exit = w.Portals[i];
                var walk = walks[i];
                if (walk?.Error != null || walk == null)
                {
                    alt ??= PlanFrom(w, grid, fallback, a.Cell, a.P);
                    if (alt[i] is { Error: null } better)
                        walk = better;
                }

                stored.TryGetValue((a.Id, exit.Guid), out var s);
                double? sLen = s?["length"] is { } sl ? (double)sl : null;
                double? sClear = s?["minClear"] is { } sc ? (double)sc : null;
                var found = walk is { Error: null };
                var pass = found && sLen is { } l && Math.Abs(walk!.Length - l) <= 0.10 * l
                           && (sClear is not { } c || walk.MinClear >= 0.9 * c - 1e-3);
                results.Add(new TownNetWalkCheck(a.Id, exit.Guid, exit.Name, found, found ? walk!.Length : 0, sLen,
                    found ? walk!.MinClear : 0, sClear, walk?.Error ?? (walk == null ? "no walk" : null), pass));
            }
        }

        var ratios = results.Where(r => r.Found && r.StoredLength > 0).Select(r => r.Length / r.StoredLength!.Value).OrderBy(x => x).ToList();
        var notes = new List<string>(w.Notes) { $"walker radius {w.AgentRadius:F2} m, {w.Solids.Count} solids, {w.Portals.Count} exits" };
        return new TownNetCheckResult(reachable.Count, grid.Count, results.Count, results.Count(r => r.Found), results.Count(r => r.Pass),
            ratios.Count == 0 ? double.NaN : ratios[ratios.Count / 2], clock.ElapsedMilliseconds, results, notes);
    }

    /// <summary>TownNet's PlanFrom/PlanTo: one Dijkstra from the arrival, then a walk to each exit portal.</summary>
    private static List<Walk?> PlanFrom(IndoorWorld w, NavGrid g, WalkPlanner p, uint cell, Vector3 at)
    {
        var walks = new List<Walk?>();
        float? fz = w.Cells.TryGetValue(cell, out var c) ? w.FloorZ(c, at.X, at.Y, at.Z, 0.05f) : null;
        if (fz == null)
            return w.Portals.Select(_ => (Walk?)new Walk { Error = "the arrival point is not on a floor" }).ToList();
        var start = new Vector3(at.X, at.Y, fz.Value);
        var first = g.Nearest(cell, at.X, at.Y, n => p.Passable(n) && p.SegmentOk(start, cell, g.Pos(n), null, p.SmoothClear, out _), 4f);
        if (first < 0)
            return w.Portals.Select(_ => (Walk?)new Walk { Error = "no clear floor within 4 m of the arrival point" }).ToList();
        var (cost, prev) = g.Dijkstra(first, p.Passable);
        foreach (var exit in w.Portals)
        {
            var ec = w.Cells[exit.Cell];
            var ez = w.FloorZ(ec, exit.Pos.X, exit.Pos.Y, exit.Pos.Z, 0.05f);
            Vector3 end;
            if (ez != null)
            {
                end = new Vector3(exit.Pos.X, exit.Pos.Y, ez.Value);
            }
            else
            {
                var n = g.Nearest(exit.Cell, exit.Pos.X, exit.Pos.Y, _ => true, exit.Radius);
                if (n < 0)
                {
                    walks.Add(new Walk { Error = "the portal does not stand on a floor" });
                    continue;
                }

                end = g.Pos(n);
            }

            var goal = p.Exit(exit.Cell, end, exit, cost);
            if (goal < 0)
            {
                walks.Add(new Walk { Error = "no clear way to the portal from the walkable floor" });
                continue;
            }

            walks.Add(p.Finish(new Waypoint(cell, start), g.PathTo(goal, prev), new Waypoint(exit.Cell, end), exit));
        }

        return walks;
    }

    internal static List<uint> Reachable(IndoorWorld w, IEnumerable<uint> from)
    {
        var seen = new HashSet<uint>();
        var queue = new Queue<uint>();
        foreach (var c in from)
            if (w.Cells.ContainsKey(c) && seen.Add(c))
                queue.Enqueue(c);
        while (queue.Count > 0)
        {
            var c = w.Cells[queue.Dequeue()];
            foreach (var p in c.Portals)
            {
                if (p.OtherCell == 0xFFFF)
                    continue;
                var o = w.Full(c, p.OtherCell);
                if (w.Cells.ContainsKey(o) && seen.Add(o))
                    queue.Enqueue(o);
            }
        }

        return seen.OrderBy(x => x).ToList();
    }

    private static uint Hex(JsonNode? n) => uint.Parse((string)n!, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    private static float F(JsonNode? n) => (float)(double)n!;
}
