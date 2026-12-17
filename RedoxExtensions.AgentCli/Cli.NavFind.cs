#nullable enable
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
/// rectl nav find, and the place:&lt;name&gt; point form for nav path and go to --mesh (Plan-WorldObserver §7.2).
/// </summary>
public partial class Cli
{
    private const string PlacePrefix = "place:";

    /// <summary>go to --mesh place:&lt;name&gt; for a place inside a dungeon: the walk goes into the portal, then on to it.</summary>
    private PlaceMatch? _goToInside;

    private NavAtlas NavLoadAtlas(Arguments parsed)
    {
        var location = this.NavResolve(parsed, out var why);
        if (location.State == NavDataState.NotInstalled || location.Dir == null)
            throw new NavDataException($"NavData not found.  Tried: {why}.  Fix: py meta-tools/navdata.py install, or pass --navdata <dir>.");
        return NavAtlas.Load(location, NavOverlay.Load(location));
    }

    private static WorldPoint? NearOption(Arguments parsed)
    {
        if (parsed.Get("near") is not { } text)
            return null;
        var parts = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count != 2 || !NavNumbers(parts, out var n))
            throw new ArgumentException($"--near takes <ew>,<ns> (nav coordinates), not '{text}'");
        return WorldPoint.FromNav(n[0], n[1]);
    }

    private int NavFind(Arguments parsed, List<string> rest)
    {
        var query = string.Join(" ", rest);
        if (query.Trim().Length == 0)
        {
            this._err.WriteLine("Usage: rectl nav find <name> [--type NPC|Vendor|Portal|Town|...] [--near <ew>,<ns>] [--wait <s>] [--limit <n>]");
            return ExitUsage;
        }

        var near = NearOption(parsed);
        var type = parsed.Get("type");
        var limit = parsed.GetInt("limit") ?? 20;
        var waitText = parsed.Get("wait");
        var wait = 0.0;
        if (waitText != null && (!double.TryParse(waitText, NumberStyles.Float, CultureInfo.InvariantCulture, out wait) || wait < 0 || wait > 3600))
            throw new ArgumentException($"--wait takes seconds from 0 to 3600, not '{waitText}'");

        // The Observer analyses at most every 30 minutes unless asked, so after the first miss --wait asks it for a
        // refresh (which returns once the files are rewritten), then reloads the Atlas until a match shows up.
        var clock = Stopwatch.StartNew();
        IReadOnlyList<PlaceMatch> matches;
        var tries = 0;
        while (true)
        {
            tries++;
            matches = PlaceSearch.Find(this.NavLoadAtlas(parsed), query, type, near);
            if (matches.Count > 0 || clock.Elapsed.TotalSeconds >= wait)
                break;
            if (tries == 1)
            {
                TryRefreshObserver(TimeSpan.FromSeconds(wait) - clock.Elapsed);
                continue;
            }
            Thread.Sleep(TimeSpan.FromSeconds(Math.Min(1.0, Math.Max(0.05, wait - clock.Elapsed.TotalSeconds))));
        }

        this.WriteJson(new JsonObject
        {
            ["query"] = query,
            ["count"] = matches.Count,
            ["waitedMs"] = waitText != null ? clock.ElapsedMilliseconds : null,
            ["tries"] = waitText != null ? tries : null,
            ["matches"] = new JsonArray(matches.Take(limit).Select(m => (JsonNode)PlaceJson(m)).ToArray()),
        });
        return matches.Count > 0 ? ExitOk : ExitFailed;
    }

    private static JsonObject PlaceJson(PlaceMatch m)
    {
        var l = m.Location;
        var nav = m.Point.ToNav();
        var json = new JsonObject
        {
            ["name"] = l.Name,
            ["type"] = l.Type,
            ["exact"] = m.Exact,
            ["layer"] = l.Layer,
            ["confidence"] = l.Confidence,
            ["seen"] = l.Seen,
            ["ew"] = J(nav.Ew, 5),
            ["ns"] = J(nav.Ns, 5),
            ["navZ"] = J(nav.ZNav, 5),
            ["cell"] = l.Cell?.Landcell.ToString("X8") ?? l.CellId,
            ["place"] = m.Inside != null ? "dungeon" : l.Place ?? (l.Cell is { } c ? (c.IsIndoor ? "indoor" : "outdoor") : null),
            ["distance"] = m.Distance is { } d ? J(d, 1) : null,
            ["guid"] = l.Guid,
            ["guidHex"] = l.Guid is { } g ? "0x" + ((uint)g).ToString("X8") : null,
            ["op"] = l.OpId,
            ["goTo"] = GoToArgs(m),
        };
        if (l.Cell is { } cell)
        {
            json["x"] = J(cell.X, 2);
            json["y"] = J(cell.Y, 2);
            json["z"] = J(cell.Z, 2);
        }

        if (m.Inside is { } inside)
        {
            var e = inside.Entrance;
            json["inside"] = new JsonObject
            {
                ["landblock"] = inside.Landblock.ToString("X4"),
                ["cell"] = inside.Landcell.ToString("X8"),
                ["entrance"] = new JsonObject
                {
                    ["name"] = e.Name,
                    ["ew"] = J(nav.Ew, 5),
                    ["ns"] = J(nav.Ns, 5),
                    ["cell"] = e.CellId,
                    ["destCell"] = e.DestCellId,
                    ["quest"] = e.Quest,
                    ["minLevel"] = e.MinLevel > 0 ? e.MinLevel : null,
                    ["maxLevel"] = e.MaxLevel > 0 ? e.MaxLevel : null,
                },
                ["next"] = $"rectl go to --mesh \"place:{l.Name.Trim()}\" walks into the portal and on to it",
            };
        }

        return json;
    }

    /// <summary>The arguments for rectl go to that walk to the place: <c>ew ns --mesh</c>, plus the floor and cell indoors.
    /// For a place inside a dungeon, the walk into its portal.</summary>
    private static string GoToArgs(PlaceMatch m)
    {
        var nav = m.Point.ToNav();
        var text = string.Create(CultureInfo.InvariantCulture, $"{nav.Ew:F5} {nav.Ns:F5} --mesh");
        if (m.Inside != null)
            return text + " --into-portal";
        if (m.IndoorCell is { } c)
            text += string.Create(CultureInfo.InvariantCulture, $" --z {nav.ZNav:F5} --goal-cell {c.Landcell:X8}");
        return text;
    }

    private PlaceMatch ResolvePlace(Arguments parsed, string positional, ref NavAtlas? atlas)
    {
        atlas ??= this.NavLoadAtlas(parsed);
        return PlaceSearch.Resolve(atlas, positional.Substring(PlacePrefix.Length), parsed.Get("place-type"), NearOption(parsed));
    }

    private static bool IsPlace(string positional) => positional.StartsWith(PlacePrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// nav path: each place:&lt;name&gt; end becomes --from-cell/--to-cell when the place is indoors (that carries the floor),
    /// else its &lt;ew&gt; &lt;ns&gt;.  With one place it is the start when it comes first, else the goal.
    /// </summary>
    private bool ExpandPathPlaces(Arguments parsed, List<string> rest)
    {
        var places = rest.Select((p, i) => (p, i)).Where(x => IsPlace(x.p)).ToList();
        if (places.Count == 0)
            return true;
        if (places.Count > 2)
            throw new ArgumentException("nav path takes at most two place: ends");
        NavAtlas? atlas = null;
        var expanded = new List<string>();
        for (var i = 0; i < rest.Count; i++)
        {
            if (!IsPlace(rest[i]))
            {
                expanded.Add(rest[i]);
                continue;
            }

            var m = this.ResolvePlace(parsed, rest[i], ref atlas);
            var end = places.Count == 2 ? (i == places[0].i ? "from" : "to") : (i == 0 ? "from" : "to");
            this._err.WriteLine($"{end}: {PlaceSearch.Describe(m)}");
            if ((m.Inside != null ? InsideSpot(m) : m.IndoorCell) is { } c)
            {
                parsed.Set(end + "-cell", string.Create(CultureInfo.InvariantCulture, $"{c.Landcell:X8} {c.X} {c.Y} {c.Z}"));
                continue;
            }

            var nav = m.Point.ToNav();
            expanded.Add(nav.Ew.ToString("R", CultureInfo.InvariantCulture));
            expanded.Add(nav.Ns.ToString("R", CultureInfo.InvariantCulture));
        }

        rest.Clear();
        rest.AddRange(expanded);
        return true;
    }

    /// <summary>Where to walk to for a place inside a dungeon: its own spot when the record has one, else the most open
    /// spot of its cell (the AC client dats).</summary>
    internal static CellPos InsideSpot(PlaceMatch m)
    {
        var inside = m.Inside!;
        if (inside.At is { } at)
            return at;
        if (IndoorPlanners.Current is not { } planner)
            throw new NavDataException($"{PlaceSearch.Describe(m)}: the Atlas has only its cell, and the AC client dats aren't found to place it in the cell (--ac <dir>)");
        return planner.StandIn(inside.Landcell)
               ?? throw new PlaceSearchException($"{PlaceSearch.Describe(m)}: cell {inside.Landcell:X8} has no floor in the dats", new[] { m });
    }

    /// <summary>go to --mesh place:&lt;name&gt;: the last point may be a place; indoors it also sets --z and --goal-cell.
    /// Inside a dungeon it goes to the portal in with --into-portal, and the walk carries on inside (<see cref="_goToInside"/>).</summary>
    private void ExpandGoToPlace(Arguments parsed)
    {
        var at = parsed.Positionals.FindIndex(IsPlace);
        if (at < 0)
            return;
        if (at != parsed.Positionals.Count - 1 || !parsed.Has("mesh"))
            throw new ArgumentException("place:<name> goes last, and only with go to --mesh");
        NavAtlas? atlas = null;
        var m = this.ResolvePlace(parsed, parsed.Positionals[at], ref atlas);
        this._err.WriteLine($"goal: {PlaceSearch.Describe(m)}");
        var nav = m.Point.ToNav();
        parsed.Positionals[at] = nav.Ew.ToString("R", CultureInfo.InvariantCulture);
        parsed.Positionals.Insert(at + 1, nav.Ns.ToString("R", CultureInfo.InvariantCulture));
        if (m.Inside != null)
        {
            if (at != 1)
                throw new ArgumentException("place:<name> inside a dungeon goes alone: rectl go to --mesh place:<name>");
            parsed.Set("into-portal", "");
            this._goToInside = m;
            return;
        }

        if (m.IndoorCell is { } c)
        {
            if (!parsed.Has("z"))
                parsed.Set("z", nav.ZNav.ToString("R", CultureInfo.InvariantCulture));
            if (!parsed.Has("goal-cell"))
                parsed.Set("goal-cell", c.Landcell.ToString("X8"));
        }
    }
    private int NavScout(Arguments parsed, List<string> rest)
    {
        var area = string.Join(" ", rest).Trim();
        if (area.Length == 0)
        {
            this._err.WriteLine("Usage: rectl nav scout <town>|<landblock>[,<landblock>...]|<ew>,<ns> [--radius <m>] [--from <ew>,<ns>] [--fresh] [--format json|walkto]");
            return ExitUsage;
        }

        var format = (parsed.Get("format") ?? "json").ToLowerInvariant();
        if (format is not ("json" or "walkto"))
            throw new ArgumentException("--format must be json or walkto");
        var radiusText = parsed.Get("radius");
        var radius = ScoutRules.TownRadiusMeters;
        if (radiusText != null && (!double.TryParse(radiusText, NumberStyles.Float, CultureInfo.InvariantCulture, out radius) || radius < 10 || radius > 2000))
            throw new ArgumentException($"--radius takes metres from 10 to 2000, not '{radiusText}'");
        WorldPoint? start = null;
        if (parsed.Get("from") is { } fromText)
        {
            var f = fromText.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
            if (f.Count != 2 || !NavNumbers(f, out var fn))
                throw new ArgumentException($"--from takes <ew>,<ns>, not '{fromText}'");
            start = WorldPoint.FromNav(fn[0], fn[1]);
        }

        using var data = this.NavOpen(parsed, out var location);
        var json = new JsonObject { ["area"] = area };
        List<WorldPoint> points;
        var parts = area.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count == 2 && NavNumbers(parts, out var c))
        {
            var center = WorldPoint.FromNav(c[0], c[1]);
            points = ScoutPlanner.CirclePoints(center, radius);
            json["center"] = NavPointJson(center);
            json["radius"] = radius;
        }
        else if (parts.All(p => p.Length == 4 && ushort.TryParse(p, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _)))
        {
            var lbs = parts.Select(p => ushort.Parse(p, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToList();
            points = ScoutPlanner.LandblockPoints(lbs);
            json["landblocks"] = new JsonArray(lbs.Select(l => (JsonNode)JsonValue.Create(l.ToString("X4"))!).ToArray());
        }
        else
        {
            var atlas = data.Atlas;
            var town = PlaceSearch.Find(atlas, area, "Town").Any() ? PlaceSearch.Resolve(atlas, area, "Town") : PlaceSearch.Resolve(atlas, area);
            points = ScoutPlanner.CirclePoints(town.Point, radius);
            json["place"] = town.Name.Trim();
            json["placeType"] = town.Location.Type;
            json["center"] = NavPointJson(town.Point);
            json["radius"] = radius;
        }

        // Plan §7.3: skip what clients saw lately, from the squares the Observer's visit data says they stood in.
        var areaPoints = points.Count;
        var seen = 0;
        if (!parsed.Has("fresh"))
        {
            var learned = location.Layers.FirstOrDefault(l => l.Name == "learned")?.Dir;
            var visited = string.IsNullOrEmpty(learned) ? new List<WorldPoint>() : ScoutCoverage.Load(Path.Combine(learned, ScoutCoverage.FileName), DateTime.UtcNow);
            points = ScoutPlanner.Unseen(points, visited);
            seen = areaPoints - points.Count;
        }

        json["seenLately"] = seen;
        if (points.Count == 0)
        {
            if (format == "walkto")
                this._out.WriteLine();
            else
            {
                json["points"] = areaPoints;
                json["stops"] = new JsonArray();
                json["next"] = $"clients saw all of it in the last {ScoutRules.FreshDays:0} days: use rectl nav find, or --fresh to scout again";
                this.WriteJson(json);
            }

            return ExitOk;
        }

        var planner = data.CreatePlanner();
        WorldPoint? Snap(WorldPoint p) =>
            data.GetTileKind(p.Landblock) == TileKind.Walkable && planner.TrySnap(p, ScoutRules.SnapMeters, out var g) ? g : null;
        var plan = ScoutPlanner.Plan(points, Snap, start);

        if (format == "walkto")
        {
            this._out.WriteLine(string.Join(" ", plan.Stops.Select(s =>
            {
                var nav = s.At.ToNav();
                return string.Create(CultureInfo.InvariantCulture, $"{nav.Ew:F5} {nav.Ns:F5}");
            })));
            return plan.Stops.Count > 0 ? ExitOk : ExitFailed;
        }

        json["sightRange"] = plan.SightRange;
        json["points"] = areaPoints;
        json["toScout"] = plan.Points;
        json["uncovered"] = plan.Uncovered;
        json["from"] = start is { } s0 ? NavPointJson(s0) : null;
        json["stops"] = new JsonArray(plan.Stops.Select(s =>
        {
            var o = NavPointJson(s.At);
            o["covers"] = s.Covers;
            return (JsonNode)o;
        }).ToArray());
        json["next"] = "walk each stop with rectl go to <ew> <ns> --mesh, then rectl nav find <name> --wait 10";
        this.WriteJson(json);
        return plan.Stops.Count > 0 ? ExitOk : ExitFailed;
    }
}
